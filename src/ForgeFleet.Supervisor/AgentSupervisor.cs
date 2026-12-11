using System.Globalization;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// The Supervisor's runtime host: it starts one session per run, translates a platform command into an
/// <see cref="AgentInstruction"/> or a session action, and reports whether the adapter applied it. It never reports
/// <c>Applied</c> for a refusal and never rewrites an agent-sourced event as its own observation. SPEC §16.3,
/// §16.7, §11.4.
/// </summary>
/// <remarks>
/// The Supervisor is a small process inside the agent image, not a coding engine: every semantic decision belongs to
/// the adapter behind <see cref="IAgentRuntime"/>. Mapping a command to a mode is the one place a silent substitution
/// could happen, so the mode is passed through unchanged and the adapter is what refuses an unsupported one.
/// </remarks>
public sealed class AgentSupervisor(
    IAgentRuntime runtime,
    ILogger<AgentSupervisor> logger) : IAgentRunHost, IAgentCommandDispatcher
{
    private readonly Lock _gate = new();
    private readonly Dictionary<long, SessionHandle> _sessions = [];

    /// <summary>The adapter's advertised capabilities, so a caller can inspect what this Supervisor can offer.</summary>
    public RuntimeCapabilities Capabilities => runtime.Capabilities;

    public async Task<RunStartReport> StartAsync(AgentRunAssignment assignment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        var task = new AgentTask
        {
            RunId = assignment.RunId,
            TaskId = assignment.TaskId,
            AttemptId = assignment.AttemptId,
            RequirementsRevision = assignment.RequirementsRevision,
            RepositoryUrl = assignment.RepositoryUrl,
            Branch = assignment.Branch,
            Instruction = assignment.Instruction,
            // The attempt-scoped credential the lease carried, if any. The adapter presents it to the Gateway; it is
            // never the provider key. LLM-01.
            AttemptToken = assignment.AttemptToken,
            SteerKey = assignment.SteerKey,
        };

        RuntimeSession session;
        try
        {
            session = await runtime.StartAsync(task, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The runtime refused to start run {RunId}.", assignment.RunId);
            var errorCode = ex is AgentRuntimeStartException startException
                ? startException.ErrorCode
                : RuntimeErrorCodes.AdapterUnavailable;
            return RunStartReport.Refused(errorCode, ex.Message);
        }

        // The adapter's own exit task is the observation that ends the run. Mapping its process result here keeps
        // the loop's job to "report what the host observed", not to interpret an adapter-specific exit code.
        var completion = CompletionFromAsync(runtime.WaitForExitAsync(session.SessionId, CancellationToken.None));

        lock (_gate)
        {
            _sessions[assignment.RunId] = new SessionHandle(session.SessionId, assignment.SteerKey, completion);
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Started session {SessionId} for run {RunId}.", session.SessionId, assignment.RunId);
        }

        return RunStartReport.Accepted();
    }

    /// <summary>
    /// The <see cref="IAgentCommandDispatcher"/> arm: applies a command addressed to one run. It is the same path the
    /// run host exposes, so there is one place a command becomes an adapter call.
    /// </summary>
    Task<CommandApplication> IAgentCommandDispatcher.DispatchAsync(
        RuntimeCommand command,
        CancellationToken cancellationToken) =>
        DispatchAsync(command.RunId, command, cancellationToken);

    public async Task<CommandApplication> DispatchAsync(
        long runId,
        RuntimeCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        SessionHandle session;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(runId, out var found))
            {
                // A command for a run with no session is refused rather than started implicitly: the platform
                // reported this run's start, and starting a second session here would run work nobody recorded.
                return CommandApplication.Refused(
                    RuntimeErrorCodes.AdapterUnavailable,
                    $"No runtime session is running for run '{runId}'.");
            }

            session = found;
        }

        return command.Type switch
        {
            AgentCommandType.Steer => await SteerAsync(session, command, cancellationToken),
            AgentCommandType.RequestStatus => await StatusAsync(session.SessionId, cancellationToken),
            AgentCommandType.Pause or AgentCommandType.Resume or AgentCommandType.Checkpoint
                or AgentCommandType.Finalize or AgentCommandType.Cancel => NotYetSupported(command),
            AgentCommandType.Kill => await AbortAsync(session.SessionId, cancellationToken),
            AgentCommandType.ExtendBudget => CommandApplication.Refused(
                RuntimeErrorCodes.UnsupportedCommand,
                "A budget extension is a Gateway operation; the Supervisor does not apply it to a runtime."),
            _ => CommandApplication.Refused(
                RuntimeErrorCodes.UnsupportedCommand,
                $"The Supervisor does not apply '{command.Type}'."),
        };
    }

    /// <summary>
    /// The adapter's terminal result for a started run, or <see langword="null"/> when this host holds no session for
    /// it. The returned task does not fault: a session that could not report an exit code is <c>Failed</c>, never a
    /// silent success. SPEC §11.2, §11.4, §16.7.
    /// </summary>
    public Task<AgentRunCompletion>? CompletionFor(long runId)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(runId, out var session) ? session.Completion : null;
        }
    }

    public async Task StopAsync(long runId, CancellationToken cancellationToken)
    {
        SessionHandle? session;
        lock (_gate)
        {
            if (!_sessions.Remove(runId, out var found))
            {
                return;
            }

            session = found;
        }

        // Tell the adapter, not just this dictionary: otherwise a refused report or a lost lease leaves an orphan
        // session running. The interface has a stop operation precisely so a real adapter can honour this contract.
        // SPEC §16.7.
        await runtime.StopSessionAsync(session.SessionId, cancellationToken);
    }

    private async Task<CommandApplication> SteerAsync(
        SessionHandle session,
        RuntimeCommand command,
        CancellationToken cancellationToken)
    {
        if (command.Message is not { Length: > 0 } message)
        {
            return CommandApplication.Refused(
                RuntimeErrorCodes.UnsupportedCommand,
                "A steer without a message carries no instruction.");
        }

        var instruction = new AgentInstruction(
            message,
            command.Mode,
            command.CommandId.ToString(CultureInfo.InvariantCulture),
            session.SteerKey);
        var result = await runtime.SteerAsync(session.SessionId, instruction, cancellationToken);

        return result.Status switch
        {
            // Applied means the adapter applied the instruction, which is not a claim that the agent complied.
            DeliveryStatus.Applied => CommandApplication.Applied(),
            DeliveryStatus.Rejected => CommandApplication.Refused(
                result.ErrorCode ?? RuntimeErrorCodes.UnsupportedDeliveryMode,
                result.Detail),
            _ => CommandApplication.Refused(
                result.ErrorCode ?? RuntimeErrorCodes.AdapterUnavailable,
                result.Detail),
        };
    }

    private async Task<CommandApplication> StatusAsync(string sessionId, CancellationToken cancellationToken)
    {
        // Reading status is an observation, so a reported state is not applied as a command; the platform learns it
        // by asking, not from this call. Applying a status request means the adapter answered about a known session.
        // An unknown id is a refusal rather than an "applied" observation of nothing. SPEC §16.3.
        var status = await runtime.GetStatusAsync(sessionId, cancellationToken);
        if (!status.SessionKnown)
        {
            return CommandApplication.Refused(
                RuntimeErrorCodes.AdapterUnavailable,
                status.Detail ?? $"The adapter does not know session '{sessionId}'.");
        }

        return new CommandApplication(CommandApplicationOutcome.Applied, Detail: status.Detail);
    }

    private async Task<CommandApplication> AbortAsync(string sessionId, CancellationToken cancellationToken)
    {
        // An abort does not claim the provider stopped billing, so the Supervisor does not convert it into a success
        // that implies spend has ended. Applied means the adapter stopped the turn; the billing caveat stays with the
        // ledger (LLM-04).
        var abort = await runtime.AbortTurnAsync(sessionId, cancellationToken);

        return abort.TurnStopped
            ? CommandApplication.Applied()
            : CommandApplication.Refused(RuntimeErrorCodes.AdapterUnavailable, abort.Detail);
    }

    /// <summary>
    /// Maps the adapter's process result to the platform's outcome vocabulary. Only a zero exit is a successful
    /// completion; a non-zero exit, a signal, or an exit code the transport could not observe is <c>Failed</c>, never
    /// <c>Completed</c>. SPEC §11.2, §11.4.
    /// </summary>
    private static async Task<AgentRunCompletion> CompletionFromAsync(Task<RuntimeSessionExit> exit)
    {
        var result = await exit.ConfigureAwait(false);
        var outcome = result.ExitCode == 0 ? AgentRunOutcome.Completed : AgentRunOutcome.Failed;
        return new AgentRunCompletion(outcome, result.Detail);
    }

    private static CommandApplication NotYetSupported(RuntimeCommand command) =>
        // A deliberate, explicit refusal: the Supervisor advertises no capability for these yet, and pretending to
        // apply them would be the silent substitution SPEC §16.3 forbids.
        CommandApplication.Refused(
            RuntimeErrorCodes.UnsupportedCommand,
            $"The Supervisor does not apply '{command.Type}' yet.");

    /// <summary>
    /// The live session, the attempt key the lease carried so a delivery can present it unchanged, and the adapter's
    /// terminal-result task so the loop can report a finished run rather than wait for its deadline.
    /// </summary>
    private sealed record SessionHandle(string SessionId, string? SteerKey, Task<AgentRunCompletion> Completion)
    {
        /// <summary>Never renders the attempt credential. SPEC §16.3, ADR-0043.</summary>
        public override string ToString() =>
            $"SessionHandle(sessionId={SessionId}, steerKey={(SteerKey is null ? "none" : "present")})";
    }
}
