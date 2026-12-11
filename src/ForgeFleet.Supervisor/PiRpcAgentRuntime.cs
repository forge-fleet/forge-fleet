using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// The Pi RPC runtime adapter. It implements the platform-facing contract and composes the focused collaborators that
/// own launch validation, credential files, the child process, the JSONL transport, the session registry, and terminal
/// lifecycle. The upstream provider key never exists in this process. SPEC §16.7, §21, LLM-01.
/// </summary>
/// <remarks>
/// This is an adapter, not a base class: <see cref="IAgentRuntime"/> is the only contract a Supervisor composes
/// against, and another engine (for example Copilot) plugs in as its own implementation plus one
/// <see cref="SupervisorRuntimeAdapterCatalog"/> descriptor. A shared base would force a second engine to inherit
/// Pi's process/JSONL assumptions; these collaborators stay internal to this adapter until a second implementation
/// demonstrably needs them.
/// </remarks>
public sealed class PiRpcAgentRuntime : IAgentRuntime
{
    private static readonly RuntimeCapabilities PiCapabilities = new()
    {
        // Immediate steering is a per-session extension capability, advertised only after its health check. The
        // baseline is queue-only, so a host without the pinned extension keeps the original contract. SPEC §16.3.
        SupportsImmediateSteering = false,
        SupportsQueueing = true,
        SupportsAbortTurn = true,
        SupportsSessionResume = false,
        SupportsSafePause = false,
        SupportsStructuredEvents = true,
        ReportsTokenUsage = false,
    };

    private readonly SupervisorRuntimeOptions _options;
    private readonly ILogger<PiRpcAgentRuntime> _logger;
    private readonly PiSessionConfiguration _configuration;
    private readonly PiAgentDirectory _agentDirectory;
    private readonly PiTransportFactory _transportFactory;
    private readonly PiSessionRegistry _registry;
    private readonly PiRpcConnection _connection;
    private readonly PiSessionStarter _starter;
    private readonly PiSessionReaper _reaper;

    public PiRpcAgentRuntime(SupervisorRuntimeOptions options, ILogger<PiRpcAgentRuntime> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _configuration = new PiSessionConfiguration(options);
        _agentDirectory = new PiAgentDirectory(logger);
        _transportFactory = new PiTransportFactory(options);
        _registry = new PiSessionRegistry();

        var terminator = new PiProcessTerminator(options, logger);
        _reaper = new PiSessionReaper(_registry, terminator, _agentDirectory, logger);
        _connection = new PiRpcConnection(options, logger, _reaper.ReapFailedAsync);
        _starter = new PiSessionStarter(options.StartTimeout);
    }

    public RuntimeCapabilities Capabilities =>
        PiCapabilities with { SupportsImmediateSteering = _registry.HasImmediateSteering() };

    public async Task<RuntimeSession> StartAsync(AgentTask task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);

        // Every refusal below happens before a transport starts, so a bad configuration cannot leave a process or a
        // credential-bearing directory behind. SPEC §16.3, LLM-01.
        var workspace = _configuration.ResolveWorkspace(task);
        var attemptToken = PiSessionConfiguration.RequireAttemptToken(task);
        _configuration.RequireGatewaySettings();

        var steerChannel = PiSteerChannel.Create(_options, task, _logger);

        var paths = CreateAgentPaths();
        var agentDirectory = paths.Local;
        var agentDirectoryForPi = paths.AgentVisible;
        var steerKeyFile = paths.SteerKeyFile;
        var steerKeyFileForPi = paths.SteerKeyFileAgentVisible;
        PiSession? session = null;

        try
        {
            await PiAgentDirectory.WriteModelsJsonAsync(agentDirectory, attemptToken, _configuration, cancellationToken)
                .ConfigureAwait(false);

            PiSteerLaunch? steerLaunch = null;
            if (steerChannel is not null)
            {
                await PiAgentDirectory.WriteSteerKeyAsync(agentDirectory, steerChannel.Key, cancellationToken)
                    .ConfigureAwait(false);
                steerLaunch = new PiSteerLaunch(steerChannel.Port, steerKeyFileForPi);
            }

            var piSession = new PiSession(CreateSessionId(), agentDirectory, steerChannel);
            session = piSession;

            var transport = await _transportFactory.StartAsync(
                workspace,
                agentDirectoryForPi,
                _configuration.ProviderId,
                _configuration.Model,
                steerLaunch,
                cancellationToken).ConfigureAwait(false);
            piSession.Attach(transport, _connection.StartStdoutPump, _connection.StartStderrPump);

            // A Pi that exits on its own must not leave the token-bearing directory or a live-looking session behind;
            // a stop removes both too, and every step is idempotent. LLM-01, SPEC §16.7.
            transport.Exited += (_, _) => _reaper.OnProcessExited(piSession);
            if (transport.HasExited)
            {
                _reaper.OnProcessExited(piSession);
            }

            await _starter.HandshakeAsync(piSession, cancellationToken).ConfigureAwait(false);

            var steerKeyConsumed = ConsumeSteerKey(steerChannel, steerKeyFile);

            // A handshake answer from a process that is already gone is not a live session. Check once before the
            // id is published; after this point an exit is an ordinary Finished observation. SPEC §16.7.
            if (piSession.Transport is not { HasExited: false })
            {
                throw new PiRpcStartException(
                    RuntimeErrorCodes.AdapterUnavailable,
                    "Pi exited before the session was established.");
            }

            await _starter.PromptIfRequestedAsync(piSession, task, cancellationToken).ConfigureAwait(false);

            if (steerChannel is not null)
            {
                if (steerKeyConsumed)
                {
                    await ProbeSteeringAsync(steerChannel, cancellationToken).ConfigureAwait(false);
                }

                PiAgentDirectory.DeleteSteerKeyFile(steerKeyFile);
            }

            _registry.Add(piSession);
            return new RuntimeSession(
                piSession.Id,
                PiCapabilities with { SupportsImmediateSteering = piSession.SupportsImmediateSteering });
        }
        catch (Exception exception)
        {
            if (session is not null)
            {
                await _reaper.StopAsync(session, graceful: false, CancellationToken.None).ConfigureAwait(false);
            }

            _agentDirectory.Delete(agentDirectory);

            if (exception is OperationCanceledException or PiRpcStartException)
            {
                throw;
            }

            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                $"Pi failed to start: {exception.Message}",
                exception);
        }
    }

    public async Task<DeliveryResult> SteerAsync(
        string sessionId,
        AgentInstruction instruction,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instruction);

        if (instruction.Mode == DeliveryMode.Immediate)
        {
            return await SteerImmediateAsync(sessionId, instruction, cancellationToken).ConfigureAwait(false);
        }

        if (!PiCapabilities.Supports(instruction.Mode))
        {
            return new DeliveryResult(
                DeliveryStatus.Rejected,
                $"Pi does not support delivery mode {instruction.Mode}; it was not sent to the adapter.",
                RuntimeErrorCodes.UnsupportedDeliveryMode);
        }

        var session = _registry.Find(sessionId);
        if (session is null)
        {
            return new DeliveryResult(
                DeliveryStatus.Failed,
                $"No Pi session '{sessionId}' is running.",
                RuntimeErrorCodes.AdapterUnavailable);
        }

        try
        {
            var response = await PiRpcConnection.SendCommandAsync(
                session,
                "steer",
                instruction.Message,
                _options.CommandTimeout,
                cancellationToken).ConfigureAwait(false);

            if (!response.Success)
            {
                return new DeliveryResult(
                    DeliveryStatus.Failed,
                    response.Error ?? "Pi refused the steer command.",
                    RuntimeErrorCodes.AdapterUnavailable);
            }

            var disposition = PiRpcJson.ReadString(response.Data, "disposition");
            if (!string.Equals(disposition, "queued", StringComparison.Ordinal))
            {
                return new DeliveryResult(
                    DeliveryStatus.Failed,
                    $"Pi reported disposition '{disposition ?? "none"}' rather than 'queued', so the instruction was not applied.",
                    RuntimeErrorCodes.AdapterUnavailable);
            }

            return new DeliveryResult(DeliveryStatus.Applied, "Pi queued the instruction for the next safe point.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException exception)
        {
            return new DeliveryResult(
                DeliveryStatus.Failed,
                $"{exception.Message} The instruction may still be applied.",
                RuntimeErrorCodes.AdapterUnavailable);
        }
        catch (Exception exception)
        {
            return new DeliveryResult(DeliveryStatus.Failed, exception.Message, RuntimeErrorCodes.AdapterUnavailable);
        }
    }

    private async Task<DeliveryResult> SteerImmediateAsync(
        string sessionId,
        AgentInstruction instruction,
        CancellationToken cancellationToken)
    {
        var session = _registry.Find(sessionId);
        if (session is null)
        {
            return new DeliveryResult(
                DeliveryStatus.Failed,
                $"No Pi session '{sessionId}' is running.",
                RuntimeErrorCodes.AdapterUnavailable);
        }

        // The channel is not a constant capability: it is present only when the extension loaded, its health check
        // accepted this attempt's key, and this session is live. Without it Immediate is refused rather than quietly
        // sent as Enqueue on stdin. SPEC §16.3, ADR-0043.
        if (session.SteerChannel is not { IsReachable: true } channel)
        {
            return new DeliveryResult(
                DeliveryStatus.Rejected,
                "Pi's extension steering channel is not available for this session; immediate steering was not sent.",
                RuntimeErrorCodes.UnsupportedDeliveryMode);
        }

        return await channel.SteerAsync(
            instruction.SteerKey,
            instruction.Message,
            _options.SteerTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ProbeSteeringAsync(PiSteerChannel channel, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.Steering.ProbeTimeout);

        try
        {
            if (!await channel.ProbeAsync(deadline.Token).ConfigureAwait(false))
            {
                _logger.LogWarning(
                    "Pi's steering extension did not answer its health check; this session is queue-only. SPEC §16.3.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            _logger.LogWarning(
                exception,
                "Pi's steering extension health check timed out; this session is queue-only. SPEC §16.3.");
        }
    }

    public async Task<RuntimeAbort> AbortTurnAsync(string sessionId, CancellationToken cancellationToken)
    {
        var session = _registry.Find(sessionId);
        if (session is null)
        {
            return new RuntimeAbort
            {
                TurnStopped = false,
                Detail = $"No Pi session '{sessionId}' is running.",
            };
        }

        try
        {
            var response = await PiRpcConnection.SendCommandAsync(
                session,
                "abort",
                message: null,
                _options.CommandTimeout,
                cancellationToken).ConfigureAwait(false);

            return response.Success
                ? RuntimeAbort.Stopped("Pi accepted the abort. The provider may still be billing the interrupted turn.")
                : new RuntimeAbort
                {
                    TurnStopped = false,
                    Detail = response.Error ?? "Pi refused the abort command.",
                };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException exception)
        {
            return new RuntimeAbort
            {
                TurnStopped = false,
                Detail = $"{exception.Message} Pi may still be running the turn.",
            };
        }
        catch (Exception exception)
        {
            return new RuntimeAbort { TurnStopped = false, Detail = exception.Message };
        }
    }

    public async Task<RuntimeStatus> GetStatusAsync(string sessionId, CancellationToken cancellationToken)
    {
        var session = _registry.Find(sessionId);
        if (session is null)
        {
            // No record of the id is not the same as a known session that finished. The state enum cannot grow an
            // Unknown member without widening every consumer, so SessionKnown carries the distinction.
            return _registry.IsFinished(sessionId)
                ? new RuntimeStatus(AgentRunState.Finished, "The Pi process has exited and the session finished.")
                : new RuntimeStatus(
                    AgentRunState.Finished,
                    $"No Pi session '{sessionId}' is running; it never existed or was already stopped.",
                    SessionKnown: false);
        }

        if (session.HasFinished || session.Transport is not { HasExited: false })
        {
            session.MarkFinished();
            return new RuntimeStatus(AgentRunState.Finished, "The Pi process has exited.");
        }

        try
        {
            var response = await PiRpcConnection.SendCommandAsync(
                session,
                "get_state",
                message: null,
                _options.CommandTimeout,
                cancellationToken).ConfigureAwait(false);

            if (!response.Success)
            {
                return new RuntimeStatus(
                    AgentRunState.Running,
                    response.Error ?? "Pi did not report its state.");
            }

            var streaming = PiRpcJson.ReadBoolean(response.Data, "isStreaming");
            if (streaming is null)
            {
                // A missing or non-boolean field is protocol drift, not an idle run. Say the state is unknown rather
                // than making Pi look healthy on an answer this adapter did not understand.
                return new RuntimeStatus(
                    AgentRunState.Running,
                    "Pi's get_state answer had no boolean isStreaming; the run's state is unknown.");
            }

            return new RuntimeStatus(
                AgentRunState.Running,
                streaming.Value ? "Pi is streaming a turn." : "Pi is idle and still running.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException exception)
        {
            return new RuntimeStatus(
                AgentRunState.Running,
                $"{exception.Message} The run's state is unknown.");
        }
        catch (Exception exception)
        {
            if (session.Transport is not { HasExited: false })
            {
                session.MarkFinished();
                return new RuntimeStatus(AgentRunState.Finished, $"The Pi process has exited: {exception.Message}");
            }

            return new RuntimeStatus(AgentRunState.Running, $"The Pi state probe failed: {exception.Message}");
        }
    }

    public async IAsyncEnumerable<RuntimeEvent> EventsAsync(
        string sessionId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // A live session exposes its bounded relay; a finished one exposes only its copied tail. The distinction
        // matters because a finished session must not keep the whole relay alive for a late subscriber. SPEC §16.7.
        var events = _registry.FindEvents(sessionId);
        if (events is null)
        {
            yield break;
        }

        if (events.Live is { } reader)
        {
            await foreach (var runtimeEvent in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return runtimeEvent;
            }

            yield break;
        }

        foreach (var runtimeEvent in events.Retained ?? [])
        {
            yield return runtimeEvent;
        }
    }

    /// <summary>
    /// Waits for the session's terminal result. A finished session keeps its result in the bounded history, so a caller
    /// that asks after the process exited still gets the real exit code rather than a fabricated success or a hang.
    /// SPEC §11.2, §11.4, §16.7.
    /// </summary>
    public async Task<RuntimeSessionExit> WaitForExitAsync(string sessionId, CancellationToken cancellationToken)
    {
        var exit = _registry.FindExit(sessionId)
            ?? Task.FromResult(new RuntimeSessionExit(
                null,
                $"No Pi session '{sessionId}' is running; it never existed or was already forgotten."));

        return await exit.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopSessionAsync(string sessionId, CancellationToken cancellationToken)
    {
        _registry.TryTakeForStop(sessionId, out var session, out var finished);

        if (session is not null)
        {
            await _reaper.StopAsync(session, graceful: true, cancellationToken).ConfigureAwait(false);

            // Keep the completed session in the bounded finished history so a late status or event subscription
            // still observes the id and its retained event tail after an explicit stop.
            _registry.RememberFinished(session.Id, session.CleanupTask, session.SnapshotRetainedEvents(), session.ExitTask);
        }
        else if (finished is not null)
        {
            // An exit already started the same cleanup. Await it so a stop still means the resources are released,
            // rather than returning as soon as the status table no longer has the id. Re-remember the completed
            // session so a second stop does not turn a known id back into an unknown one.
            await finished.Cleanup.ConfigureAwait(false);
            _registry.RememberFinished(sessionId, finished.Cleanup, finished.Events, finished.Exit);
        }
    }

    /// <summary>
    /// Decides whether the session may advertise immediate steering. The extension reads and unlinks the key while Pi
    /// loads its extensions, before the handshake; if the file is still there, no extension consumed it, so it is deleted
    /// before the initial prompt (a tool must not read it) and the listener is not probed. SPEC §16.3, ADR-0043.
    /// </summary>
    private bool ConsumeSteerKey(PiSteerChannel? steerChannel, string steerKeyFile)
    {
        if (steerChannel is null)
        {
            return false;
        }

        var consumed = !File.Exists(steerKeyFile);
        if (!consumed)
        {
            _logger.LogWarning(
                "Pi did not consume the steering extension's key file; this session is queue-only. SPEC §16.3.");
            PiAgentDirectory.DeleteSteerKeyFile(steerKeyFile);
        }

        return consumed;
    }

    /// <summary>
    /// Creates the session's credential directory and the two names it has: the path this host writes, and the path Pi
    /// reads. The child transport shares this filesystem, so both are the temp directory. The bridge transport writes on
    /// the shared volume and names the agent container's mount, because Pi runs there. A volume that is missing, not
    /// writable, or named by incompatible roots is a refused start with the adapter's code. ADR-0045, LLM-01.
    /// </summary>
    private (string Local, string AgentVisible, string SteerKeyFile, string SteerKeyFileAgentVisible) CreateAgentPaths()
    {
        try
        {
            var local = PiAgentDirectory.Create(_options.UsesBridge ? _options.SharedVolumePath : null);
            var agentVisible = _options.UsesBridge
                ? AgentVisiblePath(_options.SharedVolumePath, _options.AgentDirectoryPath, local)
                : local;
            return (local, agentVisible, Path.Combine(local, "steer-key"), Path.Combine(agentVisible, "steer-key"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // There is no directory to remove: the failure is what stopped it being created.
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                $"The per-session agent directory could not be created: {exception.Message}",
                exception);
        }
    }

    /// <summary>
    /// Translates a directory this host created under its mount of the shared volume into the path the agent container
    /// sees for the same directory, so the frame names a path Pi can open. Both mounts hold the same <c>Name</c> once the
    /// session directory is stripped. ADR-0045.
    /// </summary>
    private static string AgentVisiblePath(string sharedVolumePath, string agentDirectoryPath, string directory)
    {
        if (!Path.IsPathFullyQualified(agentDirectoryPath))
        {
            // Options built directly, without going through Bind, can carry a relative root. The frame would then name a
            // path Pi cannot resolve, so this is refused rather than sent.
            throw new ArgumentException(
                "Supervisor:Runtime:AgentDirectoryPath must be absolute when the shared volume and the agent directory are different mounts.",
                nameof(agentDirectoryPath));
        }

        var relative = Path.GetRelativePath(sharedVolumePath, directory);
        if (relative.StartsWith("..", StringComparison.Ordinal))
        {
            // The directory is not under the shared volume, so no agent-visible path names the same file.
            throw new ArgumentException(
                "The session directory is not beneath Supervisor:Runtime:SharedVolumePath.",
                nameof(sharedVolumePath));
        }

        return Path.Combine(agentDirectoryPath, relative);
    }

    private static string CreateSessionId() => $"pi-{Guid.NewGuid():N}";
}
