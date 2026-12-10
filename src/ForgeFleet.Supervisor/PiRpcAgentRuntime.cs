using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// The Pi RPC runtime adapter. It owns one child process per session, speaks Pi's JSONL RPC protocol over stdin/stdout,
/// and gives the attempt token to that child only as the Gateway credential in a per-session <c>models.json</c>.
/// The upstream provider key never exists in this process. SPEC §16.7, §21, LLM-01.
/// </summary>
/// <remarks>
/// This is an adapter, not a base class: <see cref="IAgentRuntime"/> is the only contract a Supervisor composes
/// against, and another engine (for example Copilot) plugs in as its own implementation plus one
/// <see cref="SupervisorRuntimeAdapterCatalog"/> descriptor. A shared base would force a second engine to inherit
/// Pi's process/JSONL assumptions; the reusable pieces here (<see cref="PiSession"/>, the credential directory, and
/// the line reader) stay private to this adapter until a second implementation demonstrably needs them.
/// </remarks>
public sealed class PiRpcAgentRuntime : IAgentRuntime
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // A relay with no production reader must not grow with the agent's output. Once the bound is reached the oldest
    // buffered event is dropped and counted, so a late consumer sees a bounded tail rather than unbounded memory.
    private const int MaxBufferedEvents = 1024;

    // Finished sessions are retained only long enough for a late status or stop call to observe them. The bound keeps
    // a long-lived Supervisor from accumulating one entry per session even when nothing removes it. SPEC §16.7.
    private const int MaxFinishedSessions = 64;

    // A child process inherits the whole environment by default. Only these non-credential variables cross the
    // boundary; PATH/HOME/TMPDIR are needed to run, and the rest make a child behave normally. Anything else,
    // including provider keys this list has never heard of, must be requested explicitly rather than inherited.
    private static readonly string[] InheritedEnvironmentVariables =
    [
        "PATH", "HOME", "TMPDIR", "TMP", "TEMP", "LANG", "LC_ALL", "TERM",
        "SystemRoot", "WINDIR", "ComSpec", "PATHEXT", "USERPROFILE", "HOMEDRIVE", "HOMEPATH",
    ];

    private static readonly RuntimeCapabilities PiCapabilities = new()
    {
        // Pi has no immediate steering mode: an instruction is either queued or refused. SPEC §16.3.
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
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PiSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FinishedSession> _finishedSessions = new(StringComparer.Ordinal);

    public PiRpcAgentRuntime(SupervisorRuntimeOptions options, ILogger<PiRpcAgentRuntime> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public RuntimeCapabilities Capabilities => PiCapabilities;

    public async Task<RuntimeSession> StartAsync(AgentTask task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);

        // Every refusal below happens before Process.Start, so a bad configuration cannot leave a process or a
        // credential-bearing directory behind. SPEC §16.3, LLM-01.
        var workspace = ResolveWorkspace(task);
        var attemptToken = RequireAttemptToken(task);
        RequireGatewaySettings();

        var agentDirectory = CreateAgentDirectory();
        PiSession? session = null;

        try
        {
            await WriteModelsJsonAsync(agentDirectory, attemptToken, cancellationToken).ConfigureAwait(false);

            session = new PiSession(CreateSessionId(), agentDirectory);
            var process = StartProcess(workspace, agentDirectory);
            session.Attach(process, StartStdoutPump, StartStderrPump);
            // A Pi that exits on its own must not leave the token-bearing directory or a live-looking session behind;
            // a stop removes both too, and every step is idempotent. LLM-01, SPEC §16.7.
            process.Exited += (_, _) => OnProcessExited(session);
            if (process.HasExited)
            {
                OnProcessExited(session);
            }

            await CompleteHandshakeAsync(session, cancellationToken).ConfigureAwait(false);
            await PromptIfRequestedAsync(session, task, cancellationToken).ConfigureAwait(false);

            // A handshake answer from a process that is already gone is not a live session. Check once before the
            // id is published; after this point an exit is an ordinary Finished observation. SPEC §16.7.
            if (session.Process is not { HasExited: false })
            {
                throw new PiRpcStartException(
                    RuntimeErrorCodes.AdapterUnavailable,
                    "Pi exited before the session was established.");
            }

            lock (_gate)
            {
                // The id is minted here, so a collision would be a bug rather than a Pi response. Add keeps that
                // failure explicit instead of silently replacing a live session.
                _sessions.Add(session.Id, session);
            }

            return new RuntimeSession(session.Id, PiCapabilities);
        }
        catch (Exception exception)
        {
            if (session is not null)
            {
                await StopProcessAsync(session, graceful: false, CancellationToken.None).ConfigureAwait(false);
            }

            DeleteAgentDirectory(agentDirectory);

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

        if (!PiCapabilities.Supports(instruction.Mode))
        {
            return new DeliveryResult(
                DeliveryStatus.Rejected,
                $"Pi does not support delivery mode {instruction.Mode}; it was not sent to the adapter.",
                RuntimeErrorCodes.UnsupportedDeliveryMode);
        }

        var session = FindSession(sessionId);
        if (session is null)
        {
            return new DeliveryResult(
                DeliveryStatus.Failed,
                $"No Pi session '{sessionId}' is running.",
                RuntimeErrorCodes.AdapterUnavailable);
        }

        try
        {
            var response = await SendCommandAsync(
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

            var disposition = ReadString(response.Data, "disposition");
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

    public async Task<RuntimeAbort> AbortTurnAsync(string sessionId, CancellationToken cancellationToken)
    {
        var session = FindSession(sessionId);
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
            var response = await SendCommandAsync(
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
        var session = FindSession(sessionId);
        if (session is null)
        {
            // No record of the id is not the same as a known session that finished. The state enum cannot grow an
            // Unknown member without widening every consumer, so SessionKnown carries the distinction.
            var known = false;
            lock (_gate)
            {
                known = _finishedSessions.ContainsKey(sessionId);
            }

            return known
                ? new RuntimeStatus(AgentRunState.Finished, "The Pi process has exited and the session finished.")
                : new RuntimeStatus(
                    AgentRunState.Finished,
                    $"No Pi session '{sessionId}' is running; it never existed or was already stopped.",
                    SessionKnown: false);
        }

        var processExited = HasProcessExited(session, out var exitError);
        if (session.HasFinished || processExited)
        {
            if (exitError is not null)
            {
                _logger.LogDebug(exitError, "The Pi process handle was already disposed while reading its state.");
            }

            session.MarkFinished();
            return new RuntimeStatus(AgentRunState.Finished, "The Pi process has exited.");
        }

        try
        {
            var response = await SendCommandAsync(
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

            var streaming = ReadBoolean(response.Data, "isStreaming");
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
            if (HasProcessExited(session, out _))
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
        // A live session and a finished session expose the same channel. The channel is bounded and completed by
        // cleanup, so a consumer that subscribes after an exit still drains the buffered tail instead of seeing an
        // empty stream that is indistinguishable from an unknown id. SPEC §16.7.
        var reader = FindEventReader(sessionId);
        if (reader is null)
        {
            yield break;
        }

        await foreach (var runtimeEvent in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return runtimeEvent;
        }
    }

    public async Task StopSessionAsync(string sessionId, CancellationToken cancellationToken)
    {
        PiSession? session;
        FinishedSession? finished;
        lock (_gate)
        {
            _sessions.Remove(sessionId, out session);
            _finishedSessions.Remove(sessionId, out finished);
        }

        if (session is not null)
        {
            await StopProcessAsync(session, graceful: true, cancellationToken).ConfigureAwait(false);

            // Keep the completed session in the bounded finished history so a late status or event subscription
            // still observes the id and its buffered event tail after an explicit stop.
            lock (_gate)
            {
                RememberFinishedLocked(session.Id, session.CleanupTask, session.Events);
            }
        }
        else if (finished is not null)
        {
            // An exit already started the same cleanup. Await it so a stop still means the resources are released,
            // rather than returning as soon as the status table no longer has the id. Re-remember the completed
            // session so a second stop does not turn a known id back into an unknown one.
            await finished.Cleanup.ConfigureAwait(false);
            lock (_gate)
            {
                RememberFinishedLocked(sessionId, finished.Cleanup, finished.Events);
            }
        }
    }

    /// <summary>
    /// One lookup for every operation that only reads the live table. Stop removes under the same lock instead,
    /// because it needs the removal and the finished-cleanup hand-off to be one atomic step.
    /// </summary>
    private PiSession? FindSession(string sessionId)
    {
        lock (_gate)
        {
            return _sessions.GetValueOrDefault(sessionId);
        }
    }

    private ChannelReader<RuntimeEvent>? FindEventReader(string sessionId)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var session))
            {
                return session.Events.Reader;
            }

            return _finishedSessions.TryGetValue(sessionId, out var finished)
                ? finished.Events.Reader
                : null;
        }
    }

    private string ResolveWorkspace(AgentTask task)
    {
        var workspace = string.IsNullOrWhiteSpace(task.WorkspacePath)
            ? _options.WorkspacePath
            : task.WorkspacePath;

        if (string.IsNullOrWhiteSpace(workspace))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "No workspace is configured for the run; Pi is never started in the Supervisor's own directory.");
        }

        var fullPath = Path.GetFullPath(workspace);
        if (!Directory.Exists(fullPath))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                $"The Pi workspace '{fullPath}' does not exist.");
        }

        return fullPath;
    }

    private static string RequireAttemptToken(AgentTask task)
    {
        if (string.IsNullOrWhiteSpace(task.AttemptToken))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "The run has no attempt-scoped credential; Pi is not started without one.");
        }

        return task.AttemptToken;
    }

    private void RequireGatewaySettings()
    {
        if (string.IsNullOrWhiteSpace(_options.GatewayBaseUrl)
            || !Uri.TryCreate(_options.GatewayBaseUrl, UriKind.Absolute, out var gateway)
            || (gateway.Scheme != Uri.UriSchemeHttp && gateway.Scheme != Uri.UriSchemeHttps))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "Supervisor:Runtime:GatewayBaseUrl must be an absolute http(s) URL.");
        }

        if (string.IsNullOrWhiteSpace(_options.Model))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "Supervisor:Runtime:Model is required; the Gateway does not expose a model catalogue.");
        }
    }

    private static string CreateSessionId() => $"pi-{Guid.NewGuid():N}";

    private static string CreateAgentDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"forge-fleet-pi-{Guid.NewGuid():N}");
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(directory);
        }
        else
        {
            // Create with the final mode instead of narrowing after the fact: the token-bearing directory must never
            // exist with permissions another user can use. UnixCreateMode is masked by umask, which can only remove
            // bits, so a 0700 request cannot become more permissive. LLM-01.
            Directory.CreateDirectory(
                directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return directory;
    }

    private async Task WriteModelsJsonAsync(
        string agentDirectory,
        string attemptToken,
        CancellationToken cancellationToken)
    {
        var providerId = string.IsNullOrWhiteSpace(_options.Provider) ? "forge-fleet" : _options.Provider;
        var document = new Dictionary<string, object?>
        {
            ["providers"] = new Dictionary<string, object?>
            {
                [providerId] = new Dictionary<string, object?>
                {
                    ["baseUrl"] = _options.GatewayBaseUrl,
                    ["api"] = "openai-completions",
                    ["apiKey"] = attemptToken,
                    ["models"] = new[] { new Dictionary<string, object?> { ["id"] = _options.Model } },
                },
            },
        };

        var json = JsonSerializer.Serialize(document, JsonOptions);
        var path = Path.Combine(agentDirectory, "models.json");
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);

        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Create the token-bearing file at 0600 rather than writing it and narrowing the mode afterwards: the
        // credential must never exist in a file another user can read. LLM-01.
        var streamOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        await using var stream = new FileStream(path, streamOptions);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    private Process StartProcess(string workspace, string agentDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(_options.Executable) ? "pi" : _options.Executable,
            WorkingDirectory = workspace,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        startInfo.ArgumentList.Add("--mode");
        startInfo.ArgumentList.Add("rpc");
        startInfo.ArgumentList.Add("--no-session");
        startInfo.ArgumentList.Add("-na");
        startInfo.ArgumentList.Add("--provider");
        startInfo.ArgumentList.Add(string.IsNullOrWhiteSpace(_options.Provider) ? "forge-fleet" : _options.Provider);
        startInfo.ArgumentList.Add("--model");
        startInfo.ArgumentList.Add(_options.Model!);

        // An inherited environment is not a credential boundary: a blocklist would leak every provider key it has
        // never heard of. Keep only the non-credential variables a child needs, then add the agent directory. The
        // opaque attempt credential itself travels in models.json, not in an environment variable. LLM-01, SPEC §16.7.
        var inherited = new HashSet<string>(
            InheritedEnvironmentVariables,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var name in startInfo.Environment.Keys.Where(name => !inherited.Contains(name)).ToArray())
        {
            startInfo.Environment.Remove(name);
        }

        startInfo.Environment["PI_CODING_AGENT_DIR"] = agentDirectory;

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
            {
                throw new PiRpcStartException(
                    RuntimeErrorCodes.AdapterUnavailable,
                    "The Pi process could not be started.");
            }
        }
        catch
        {
            process.Dispose();
            throw;
        }

        return process;
    }

    private async Task CompleteHandshakeAsync(PiSession session, CancellationToken cancellationToken)
    {
        var response = await SendCommandAsync(
            session,
            "get_state",
            message: null,
            _options.StartTimeout,
            cancellationToken,
            session.Id).ConfigureAwait(false);

        if (!response.Success)
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                $"Pi's get_state handshake failed: {response.Error ?? "no reason reported"}.");
        }

        if (!string.Equals(response.Command, "get_state", StringComparison.Ordinal))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                $"Pi answered the handshake as '{response.Command ?? "an unknown command"}', not get_state.");
        }

        // A success envelope with no state is not proof that Pi is ready: it would accept a version that ignores
        // get_state and let the first real instruction discover the mismatch. Require the two fields the adapter
        // consumes before publishing a session. SPEC §16.7.
        if (string.IsNullOrWhiteSpace(ReadString(response.Data, "sessionId")))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "Pi's get_state handshake reported no sessionId.");
        }

        if (ReadBoolean(response.Data, "isStreaming") is null)
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "Pi's get_state handshake reported no boolean isStreaming.");
        }
    }

    private async Task PromptIfRequestedAsync(
        PiSession session,
        AgentTask task,
        CancellationToken cancellationToken)
    {
        // The contract calls Instruction required, but an idle start is still expressible as null/empty and must not
        // invent a prompt. No other field is changed to make that possible.
        if (string.IsNullOrEmpty(task.Instruction))
        {
            return;
        }

        var response = await SendCommandAsync(
            session,
            "prompt",
            task.Instruction,
            _options.StartTimeout,
            cancellationToken).ConfigureAwait(false);

        if (!response.Success)
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                $"Pi refused the initial prompt: {response.Error ?? "no reason reported"}.");
        }
    }

    private static async Task<PiRpcResponse> SendCommandAsync(
        PiSession session,
        string command,
        string? message,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? requestId = null)
    {
        requestId ??= Guid.NewGuid().ToString("N");
        var request = new Dictionary<string, object?>
        {
            ["id"] = requestId,
            ["type"] = command,
        };

        if (message is not null)
        {
            request["message"] = message;
        }

        var completion = new TaskCompletionSource<PiRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!session.Pending.TryAdd(requestId, completion))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                $"The Pi request id '{requestId}' is already pending.");
        }

        try
        {
            await WriteRequestAsync(session, request, cancellationToken).ConfigureAwait(false);

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);

            try
            {
                return await completion.Task.WaitAsync(timeoutSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"Pi did not answer '{command}' within {timeout}.");
            }
        }
        finally
        {
            session.Pending.TryRemove(requestId, out _);
        }
    }

    private static async Task WriteRequestAsync(
        PiSession session,
        Dictionary<string, object?> request,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(request, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json + "\n");

        await session.WriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var process = session.Process
                ?? throw new IOException("The Pi process is not attached to the session.");
            await process.StandardInput.BaseStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            session.WriteLock.Release();
        }
    }

    private Task StartStdoutPump(PiSession session) => PumpStdoutAsync(session);

    private Task StartStderrPump(PiSession session) => PumpStderrAsync(session);

    private async Task PumpStdoutAsync(PiSession session)
    {
        Exception? failure = null;
        try
        {
            var process = session.Process
                ?? throw new IOException("The Pi process is not attached to the session.");
            var reader = new PiRpcJsonLineReader(process.StandardOutput.BaseStream, _options.MaxRecordBytes);
            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(session.Lifetime.Token).ConfigureAwait(false);
                }
                catch (PiRpcRecordTooLargeException exception)
                {
                    // The reader resynchronized past the record's LF. Dropping one record is survivable; killing the
                    // session because a tool produced a large payload is not. SPEC §16.7.
                    _logger.LogWarning(
                        exception,
                        "Dropped a Pi RPC record of {RecordBytes} bytes for session {SessionId}; the configured bound is {MaxRecordBytes} bytes.",
                        exception.RecordBytes,
                        session.Id,
                        exception.MaxRecordBytes);
                    continue;
                }

                if (line is null)
                {
                    break;
                }

                ProcessRecord(session, line);
            }
        }
        catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested)
        {
            // Stop cancels the pump after the process has been reaped.
        }
        catch (Exception exception)
        {
            failure = exception;
            _logger.LogWarning(exception, "The Pi RPC output stream ended unexpectedly.");
        }

        // The stdout pump is the adapter's only ear. If it ends while the session is still live, the session is dead
        // even though the child may still be running: later commands would only time out. End it through the same
        // reap path as a process exit, but off this pump's stack because cleanup waits for the pumps to finish.
        if (!session.HasFinished && !session.Lifetime.IsCancellationRequested)
        {
            _ = Task.Run(() => ReapFailedSessionAsync(session, failure));
        }

        session.FailPending(failure?.Message ?? "The Pi RPC output stream ended.");
        session.Events.Writer.TryComplete();
    }

    private async Task PumpStderrAsync(PiSession session)
    {
        try
        {
            var process = session.Process
                ?? throw new IOException("The Pi process is not attached to the session.");
            var text = await process.StandardError.ReadToEndAsync(session.Lifetime.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text) && _logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Pi stderr: {PiStderr}", text);
            }
        }
        catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested)
        {
            // Expected when a stop has to kill the process tree.
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "The Pi stderr stream ended unexpectedly.");
        }
    }

    private void ProcessRecord(PiSession session, string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("A Pi RPC record must be a JSON object.");
            }

            if (ReadString(root, "type") == "response")
            {
                CompleteResponse(session, root);
                return;
            }

            var eventType = ReadString(root, "type") ?? "event";
            if (session.Events.Reader.Count >= MaxBufferedEvents)
            {
                var dropped = session.RecordDroppedEvent();
                if (dropped == 1)
                {
                    _logger.LogWarning(
                        "The Pi event relay is full; dropping buffered events for session {SessionId} after {MaxBufferedEvents} records. No production consumer reads the relay yet.",
                        session.Id,
                        MaxBufferedEvents);
                }
            }

            session.Events.Writer.TryWrite(new RuntimeEvent(
                RuntimeEventSource.Agent,
                eventType,
                DateTimeOffset.UtcNow,
                root.GetRawText()));
        }
        catch (JsonException exception)
        {
            // A malformed record means the adapter can no longer trust the framing of this stream. End the session
            // through the pump's failure path rather than leaving it live but deaf. SPEC §16.7.
            _logger.LogWarning(exception, "Pi sent a record that is not valid RPC JSON; ending the session.");
            throw new InvalidDataException("Pi sent a record that is not valid RPC JSON.", exception);
        }
    }

    private static void CompleteResponse(PiSession session, JsonElement root)
    {
        var requestId = ReadString(root, "id");
        if (requestId is null || !session.Pending.TryRemove(requestId, out var completion))
        {
            return;
        }

        var data = root.TryGetProperty("data", out var dataElement) ? dataElement.Clone() : default;
        completion.TrySetResult(new PiRpcResponse(
            ReadBoolean(root, "success") == true,
            ReadString(root, "command"),
            data,
            ReadString(root, "error")));
    }

    private async Task StopProcessAsync(PiSession session, bool graceful, CancellationToken cancellationToken)
    {
        try
        {
            var process = session.Process;
            if (process is null)
            {
                return;
            }

            try
            {
                if (process.HasExited)
                {
                    return;
                }

                try
                {
                    process.StandardInput.Close();
                }
                catch (Exception exception)
                    when (exception is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // The process may have exited between HasExited and Close, or a concurrent exit handler may have
                    // disposed the handle. Either way there is nothing left to close.
                }

                if (graceful)
                {
                    using var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    grace.CancelAfter(_options.ShutdownGrace);
                    if (!await WaitForExitAsync(process, grace.Token).ConfigureAwait(false))
                    {
                        await KillAndWaitAsync(process, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    await KillAndWaitAsync(process, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
            {
                // A concurrent exit/reap already released the handle.
            }
        }
        finally
        {
            await session.RunCleanupAsync(() => CleanupSessionAsync(session, "The Pi session stopped."))
                .ConfigureAwait(false);
        }
    }

    private void OnProcessExited(PiSession session)
    {
        if (!session.TryBeginExit())
        {
            return;
        }

        session.MarkFinished();
        _ = ReapExitedSessionAsync(session, "The Pi process exited.");
    }

    private async Task ReapFailedSessionAsync(PiSession session, Exception? failure)
    {
        if (!session.TryBeginExit())
        {
            return;
        }

        session.MarkFinished();
        if (session.Process is { } process)
        {
            // Nothing drains the child's stdout any more, so leaving it alive only strands the process tree.
            KillProcessTree(process);
        }

        var reason = failure is null
            ? "The Pi RPC output stream ended."
            : $"The Pi RPC output stream failed: {failure.Message}";
        await ReapExitedSessionAsync(session, reason).ConfigureAwait(false);
    }

    private async Task ReapExitedSessionAsync(PiSession session, string reason)
    {
        // The exit handler is the only path that sees a process leave on its own. Move the session out of the live table
        // immediately, keep its cleanup task and event channel for a late stop or event subscription, and retain only a
        // bounded history of ids. A process handle is disposed by the cleanup, so neither the table nor the handle grows
        // with each exit.
        var cleanup = session.RunCleanupAsync(() => CleanupSessionAsync(session, reason));
        lock (_gate)
        {
            if (_sessions.TryGetValue(session.Id, out var current) && ReferenceEquals(current, session))
            {
                _sessions.Remove(session.Id);
                RememberFinishedLocked(session.Id, cleanup, session.Events);
            }
        }

        try
        {
            await cleanup.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The Pi session's exit cleanup failed; the process and directory may remain.");
        }
    }

    private async Task CleanupSessionAsync(PiSession session, string reason)
    {
        session.MarkFinished();
        await session.Lifetime.CancelAsync().ConfigureAwait(false);
        session.FailPending(reason);
        session.Events.Writer.TryComplete();
        await session.WaitForPumpsAsync().ConfigureAwait(false);

        DeleteAgentDirectory(session.AgentDirectory);
        session.DisposeResources();
    }

    private void RememberFinishedLocked(string sessionId, Task cleanup, Channel<RuntimeEvent> events)
    {
        _finishedSessions[sessionId] = new FinishedSession(cleanup, events);
        while (_finishedSessions.Count > MaxFinishedSessions)
        {
            // The dictionary is the only history structure, so there is no parallel queue to leak. With at most 65
            // entries, taking the first key is cheaper than maintaining a second ordering structure.
            _finishedSessions.Remove(_finishedSessions.Keys.First());
        }
    }

    private static async Task<bool> WaitForExitAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            // Another path already reaped or released the process.
            return true;
        }
    }

    private async Task KillAndWaitAsync(Process process, CancellationToken cancellationToken)
    {
        var processId = ProcessIdOrNull(process);
        KillProcessTree(process);

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(_options.ShutdownGrace);
        if (!await WaitForExitAsync(process, wait.Token).ConfigureAwait(false))
        {
            // The pid is recoverable state for an operator; the workspace path is not logged.
            _logger.LogWarning(
                "The Pi process {PiProcessId} did not exit within {ShutdownGrace} after Kill; continuing cleanup rather than waiting forever.",
                processId,
                _options.ShutdownGrace);
        }
    }

    private static int? ProcessIdOrNull(Process process)
    {
        try
        {
            return process.Id;
        }
        catch (Exception exception)
            when (exception is InvalidOperationException or NotSupportedException or ObjectDisposedException)
        {
            return null;
        }
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception)
            when (exception is InvalidOperationException or NotSupportedException or ObjectDisposedException)
        {
            // The process already exited or its handle was released; there is no tree left to kill.
        }
        catch (AggregateException)
        {
            // Process.Kill(entireProcessTree: true) aggregates a child that disappeared while the tree was being
            // enumerated. The process is already gone, which is the outcome this call wanted.
        }
    }

    private void DeleteAgentDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (DirectoryNotFoundException)
        {
            // The reap cleanup and an explicit stop can delete the same directory; the loser sees it already gone.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The path is removed on a best-effort basis; the failure does not turn a stopped session into a start.
            // The path itself is not logged: it names a directory that held the attempt token. LLM-01.
            _logger.LogWarning(
                exception,
                "The token-bearing Pi agent directory could not be deleted; the session is still stopped.");
        }
    }

    private static bool HasProcessExited(PiSession session, out Exception? error)
    {
        error = null;
        var process = session.Process;
        if (process is null)
        {
            return true;
        }

        try
        {
            return process.HasExited;
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
            error = exception;
            return true;
        }
    }

    private static string? ReadString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(property, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }

    private static bool? ReadBoolean(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(property, out var value)
            || (value.ValueKind != JsonValueKind.True && value.ValueKind != JsonValueKind.False))
        {
            return null;
        }

        return value.GetBoolean();
    }

    private sealed record FinishedSession(Task Cleanup, Channel<RuntimeEvent> Events);

    private sealed record PiRpcResponse(bool Success, string? Command, JsonElement Data, string? Error);

    private sealed class PiSession(string id, string agentDirectory)
    {
        private readonly Lock _cleanupGate = new();
        private Task _stdoutPump = Task.CompletedTask;
        private Task _stderrPump = Task.CompletedTask;
        private Task? _cleanup;
        private Process? _process;
        private int _finished;
        private int _exitHandled;
        private int _droppedEvents;

        public string Id { get; } = id;

        public string AgentDirectory { get; } = agentDirectory;

        public Channel<RuntimeEvent> Events { get; } = Channel.CreateBounded<RuntimeEvent>(
            new BoundedChannelOptions(MaxBufferedEvents)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = false,
                SingleWriter = true,
            });

        public ConcurrentDictionary<string, TaskCompletionSource<PiRpcResponse>> Pending { get; } =
            new(StringComparer.Ordinal);

        public SemaphoreSlim WriteLock { get; } = new(1, 1);

        public CancellationTokenSource Lifetime { get; } = new();

        public Process? Process => Volatile.Read(ref _process);

        public bool HasFinished => Volatile.Read(ref _finished) != 0;

        public void Attach(Process process, Func<PiSession, Task> startStdout, Func<PiSession, Task> startStderr)
        {
            Volatile.Write(ref _process, process);
            _stdoutPump = startStdout(this);
            _stderrPump = startStderr(this);
        }

        public void MarkFinished() => Interlocked.Exchange(ref _finished, 1);

        public bool TryBeginExit() => Interlocked.Exchange(ref _exitHandled, 1) == 0;

        public int RecordDroppedEvent() => Interlocked.Increment(ref _droppedEvents);

        public void FailPending(string detail)
        {
            foreach (var pending in Pending)
            {
                pending.Value.TrySetException(new IOException(detail));
            }

            Pending.Clear();
        }

        public Task WaitForPumpsAsync() => Task.WhenAll(_stdoutPump, _stderrPump);

        public Task CleanupTask
        {
            get
            {
                lock (_cleanupGate)
                {
                    return _cleanup ?? Task.CompletedTask;
                }
            }
        }

        public Task RunCleanupAsync(Func<Task> cleanup)
        {
            lock (_cleanupGate)
            {
                return _cleanup ??= cleanup();
            }
        }

        public void DisposeProcess() => Interlocked.Exchange(ref _process, null)?.Dispose();

        public void DisposeResources()
        {
            WriteLock.Dispose();
            Lifetime.Dispose();
            DisposeProcess();
        }
    }
}
