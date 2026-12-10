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
public sealed class PiRpcAgentRuntime : IAgentRuntime
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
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
            // A Pi that exits on its own must not leave the token-bearing directory behind; a stop removes it too,
            // and deletion is idempotent. LLM-01.
            process.Exited += (_, _) => DeleteAgentDirectory(agentDirectory);
            if (process.HasExited)
            {
                DeleteAgentDirectory(agentDirectory);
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
                if (!_sessions.TryAdd(session.Id, session))
                {
                    throw new PiRpcStartException(
                        RuntimeErrorCodes.AdapterUnavailable,
                        "Pi returned a session id that is already in use.");
                }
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

        PiSession? session;
        lock (_gate)
        {
            _sessions.TryGetValue(sessionId, out session);
        }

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
                _options.StartTimeout,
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
        catch (Exception exception)
        {
            return new DeliveryResult(DeliveryStatus.Failed, exception.Message, RuntimeErrorCodes.AdapterUnavailable);
        }
    }

    public async Task<RuntimeAbort> AbortTurnAsync(string sessionId, CancellationToken cancellationToken)
    {
        PiSession? session;
        lock (_gate)
        {
            _sessions.TryGetValue(sessionId, out session);
        }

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
                _options.StartTimeout,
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
        catch (Exception exception)
        {
            return new RuntimeAbort { TurnStopped = false, Detail = exception.Message };
        }
    }

    public async Task<RuntimeStatus> GetStatusAsync(string sessionId, CancellationToken cancellationToken)
    {
        PiSession? session;
        lock (_gate)
        {
            _sessions.TryGetValue(sessionId, out session);
        }

        if (session is null)
        {
            return new RuntimeStatus(AgentRunState.Finished, $"No Pi session '{sessionId}' is running.");
        }

        if (session.Process is not { HasExited: false })
        {
            DeleteAgentDirectory(session.AgentDirectory);
            return new RuntimeStatus(AgentRunState.Finished, "The Pi process has exited.");
        }

        try
        {
            var response = await SendCommandAsync(
                session,
                "get_state",
                message: null,
                _options.StartTimeout,
                cancellationToken).ConfigureAwait(false);

            if (!response.Success)
            {
                return new RuntimeStatus(
                    AgentRunState.Running,
                    response.Error ?? "Pi did not report its state.");
            }

            var streaming = ReadBoolean(response.Data, "isStreaming");
            return new RuntimeStatus(
                AgentRunState.Running,
                streaming == true ? "Pi is streaming a turn." : "Pi is idle and still running.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (session.Process is { HasExited: true })
            {
                DeleteAgentDirectory(session.AgentDirectory);
                return new RuntimeStatus(AgentRunState.Finished, $"The Pi process has exited: {exception.Message}");
            }

            return new RuntimeStatus(AgentRunState.Running, $"The Pi state probe failed: {exception.Message}");
        }
    }

    public async IAsyncEnumerable<RuntimeEvent> EventsAsync(
        string sessionId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        PiSession? session;
        lock (_gate)
        {
            _sessions.TryGetValue(sessionId, out session);
        }

        if (session is null)
        {
            yield break;
        }

        await foreach (var runtimeEvent in session.Events.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return runtimeEvent;
        }
    }

    public async Task StopSessionAsync(string sessionId, CancellationToken cancellationToken)
    {
        PiSession? session;
        lock (_gate)
        {
            _sessions.Remove(sessionId, out session);
        }

        if (session is null)
        {
            return;
        }

        await StopProcessAsync(session, graceful: true, cancellationToken).ConfigureAwait(false);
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
        var directory = Directory.CreateTempSubdirectory("forge-fleet-pi-").FullName;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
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

        // The child gets only the opaque attempt credential, carried by models.json, and no ambient provider key.
        startInfo.Environment["PI_CODING_AGENT_DIR"] = agentDirectory;
        startInfo.Environment.Remove("OPENAI_API_KEY");
        startInfo.Environment.Remove("ANTHROPIC_API_KEY");
        startInfo.Environment.Remove("GEMINI_API_KEY");
        startInfo.Environment.Remove("PI_API_KEY");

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
        try
        {
            var process = session.Process
                ?? throw new IOException("The Pi process is not attached to the session.");
            var reader = new PiRpcJsonLineReader(process.StandardOutput.BaseStream);
            while (true)
            {
                var line = await reader.ReadLineAsync(session.Lifetime.Token).ConfigureAwait(false);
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
            _logger.LogWarning(exception, "The Pi RPC output stream ended unexpectedly.");
            session.FailPending(exception.Message);
        }
        finally
        {
            session.FailPending("The Pi RPC output stream ended.");
            session.Events.Writer.TryComplete();
        }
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
            session.Events.Writer.TryWrite(new RuntimeEvent(
                RuntimeEventSource.Agent,
                eventType,
                DateTimeOffset.UtcNow,
                root.GetRawText()));
        }
        catch (JsonException exception)
        {
            _logger.LogWarning(exception, "Pi sent a record that is not valid RPC JSON.");
            session.FailPending($"Malformed Pi RPC record: {exception.Message}");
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
            if (process is not null && !process.HasExited)
            {
                try
                {
                    process.StandardInput.Close();
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // The process may have exited between HasExited and Close.
                }

                if (graceful)
                {
                    using var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    grace.CancelAfter(_options.ShutdownGrace);
                    try
                    {
                        await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        KillProcessTree(process);
                        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
                else
                {
                    KillProcessTree(process);
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await session.Lifetime.CancelAsync().ConfigureAwait(false);
            session.FailPending("The Pi session stopped.");
            session.Events.Writer.TryComplete();
            await session.WaitForPumpsAsync().ConfigureAwait(false);

            DeleteAgentDirectory(session.AgentDirectory);
            session.DisposeResources();
        }
    }

    private static void KillProcessTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException)
        {
            // The process already exited; there is no tree left to kill.
        }
    }

    private static void DeleteAgentDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The path is removed on a best-effort basis; the error does not turn a stopped session into a start.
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

    private sealed record PiRpcResponse(bool Success, string? Command, JsonElement Data, string? Error);

    private sealed class PiSession(string id, string agentDirectory)
    {
        private Task _stdoutPump = Task.CompletedTask;
        private Task _stderrPump = Task.CompletedTask;

        public string Id { get; } = id;

        public string AgentDirectory { get; } = agentDirectory;

        public Channel<RuntimeEvent> Events { get; } = Channel.CreateUnbounded<RuntimeEvent>();

        public ConcurrentDictionary<string, TaskCompletionSource<PiRpcResponse>> Pending { get; } =
            new(StringComparer.Ordinal);

        public SemaphoreSlim WriteLock { get; } = new(1, 1);

        public CancellationTokenSource Lifetime { get; } = new();

        public Process? Process { get; private set; }

        public void Attach(Process process, Func<PiSession, Task> startStdout, Func<PiSession, Task> startStderr)
        {
            Process = process;
            _stdoutPump = startStdout(this);
            _stderrPump = startStderr(this);
        }

        public void FailPending(string detail)
        {
            foreach (var pending in Pending)
            {
                pending.Value.TrySetException(new IOException(detail));
            }

            Pending.Clear();
        }

        public Task WaitForPumpsAsync() => Task.WhenAll(_stdoutPump, _stderrPump);

        public void DisposeResources()
        {
            WriteLock.Dispose();
            Lifetime.Dispose();
            var process = Process;
            Process = null;
            process?.Dispose();
        }
    }
}
