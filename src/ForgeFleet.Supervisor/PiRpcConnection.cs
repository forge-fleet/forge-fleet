using System.Text;
using System.Text.Json;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// Owns Pi's JSONL RPC transport: one request id per command, serialized stdin writes, bounded stdout/stderr pumps,
/// response correlation, and conversion of non-response records into agent-sourced events. It does not decide when a
/// session should be reaped; a failed stdout pump is reported to the lifecycle collaborator through a callback.
/// SPEC §16.7.
/// </summary>
internal sealed class PiRpcConnection(
    SupervisorRuntimeOptions options,
    ILogger logger,
    Func<PiSession, Exception?, Task> onPumpFailure)
{
    public Task StartStdoutPump(PiSession session) => PumpStdoutAsync(session);

    public Task StartStderrPump(PiSession session) => PumpStderrAsync(session);

    public static async Task<PiRpcResponse> SendCommandAsync(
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
        var json = JsonSerializer.Serialize(request, PiRpcJson.SerializerOptions);
        var bytes = Encoding.UTF8.GetBytes(json + "\n");

        await session.WriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var transport = session.Transport
                ?? throw new IOException("The Pi transport is not attached to the session.");
            await transport.Input.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await transport.Input.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            session.WriteLock.Release();
        }
    }

    private async Task PumpStdoutAsync(PiSession session)
    {
        Exception? failure = null;
        try
        {
            var transport = session.Transport
                ?? throw new IOException("The Pi transport is not attached to the session.");
            var reader = new PiRpcJsonLineReader(transport.Output, options.MaxRecordBytes);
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
                    logger.LogWarning(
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
            logger.LogWarning(exception, "The Pi RPC output stream ended unexpectedly.");
        }

        // The stdout pump is the adapter's only ear. If it ends while the session is still live, the session is dead
        // even though the child may still be running: later commands would only time out. End it through the same
        // reap path as a process exit, but off this pump's stack because cleanup waits for the pumps to finish.
        if (!session.HasFinished && !session.Lifetime.IsCancellationRequested)
        {
            _ = Task.Run(() => onPumpFailure(session, failure));
        }

        session.FailPending(failure?.Message ?? "The Pi RPC output stream ended.");
        session.Events.Writer.TryComplete();
    }

    private async Task PumpStderrAsync(PiSession session)
    {
        try
        {
            var transport = session.Transport
                ?? throw new IOException("The Pi transport is not attached to the session.");
            if (transport.Error is null)
            {
                // The bridge forwards Pi's stderr on its own stderr, so the Supervisor has no separate stream to read.
                return;
            }

            var text = await ReadAllAsync(transport.Error, session.Lifetime.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text) && logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug("Pi stderr: {PiStderr}", text);
            }
        }
        catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested)
        {
            // Expected when a stop has to kill the process tree.
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "The Pi stderr stream ended unexpectedly.");
        }
    }

    private static async Task<string> ReadAllAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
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

            var recordType = PiRpcJson.ReadString(root, "type");
            if (recordType == "response")
            {
                CompleteResponse(session, root);
                return;
            }

            if (recordType == PiBridgeTransport.ExitRecordType)
            {
                // The bridge is the only party that can observe Pi's process code. This is a transport control record,
                // not an agent event, so it updates the session result and is not relayed as something the agent said.
                // The bridge writes it after Pi's stdout ends, so a later record supersedes any earlier claim.
                // SPEC §11.4.
                session.RecordExitCode(PiRpcJson.ReadInteger(root, "exitCode"));
                return;
            }

            var eventType = recordType ?? "event";
            if (session.Events.Reader.Count >= PiSession.MaxBufferedEvents)
            {
                var dropped = session.RecordDroppedEvent();
                if (dropped == 1)
                {
                    logger.LogWarning(
                        "The Pi event relay is full; dropping buffered events for session {SessionId} after {MaxBufferedEvents} records. No production consumer reads the relay yet.",
                        session.Id,
                        PiSession.MaxBufferedEvents);
                }
            }

            var runtimeEvent = new RuntimeEvent(
                RuntimeEventSource.Agent,
                eventType,
                DateTimeOffset.UtcNow,
                root.GetRawText());
            session.RecordRetainedEvent(runtimeEvent);
            session.Events.Writer.TryWrite(runtimeEvent);
        }
        catch (JsonException exception)
        {
            // Framing is stateless: PiRpcJsonLineReader has already consumed this record through its LF, so a bad
            // record cannot de-synchronize the next one. Drop it and keep the session alive -- ordinary Node noise
            // must not kill a long attempt, and a lost response already times out with an indeterminate result.
            // Only a dead stream (EOF, read error, cancellation) ends the session. SPEC §16.7.
            var malformed = session.RecordMalformedRecord();
            if (malformed == 1)
            {
                logger.LogWarning(
                    exception,
                    "Pi sent a record that is not valid RPC JSON; dropping it and continuing to read the stream {SessionId}. Later malformed records are counted without another warning.",
                    session.Id);
            }
        }
    }

    private static void CompleteResponse(PiSession session, JsonElement root)
    {
        var requestId = PiRpcJson.ReadString(root, "id");
        if (requestId is null || !session.Pending.TryRemove(requestId, out var completion))
        {
            return;
        }

        var data = root.TryGetProperty("data", out var dataElement) ? dataElement.Clone() : default;
        completion.TrySetResult(new PiRpcResponse(
            // A missing or non-boolean "success" is a failed response, not a successful one with an unknown flag.
            PiRpcJson.ReadBoolean(root, "success") is true,
            PiRpcJson.ReadString(root, "command"),
            data,
            PiRpcJson.ReadString(root, "error")));
    }
}
