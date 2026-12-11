using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Supervisor;

/// <summary>
/// Pi reached over the Pod's loopback: the Supervisor opens a TCP connection to the bridge in the agent container,
/// sends one start frame, and from then on writes and reads exactly the JSONL records it would have written to a child's
/// pipes. The bridge owns the process tree; this transport ends a session by closing the socket. SPEC §16.7, ADR-0045.
/// </summary>
/// <remarks>
/// The bridge's start acknowledgement shares the connection with Pi's first records, so exactly one line is consumed
/// here before the protocol reader sees the rest of the stream. The acknowledgement is correlated by the same
/// <c>id</c> the adapter already uses, so a bridge that answered a different request is refused rather than accepted
/// by arrival.
/// </remarks>
internal sealed class PiBridgeTransport : PiTransport
{
    /// <summary>
    /// The one transport-control record the bridge writes after Pi's stdout ends, carrying the child's exit code. It
    /// is not relayed as an agent event: the code is an observation by the bridge, not a claim by the agent.
    /// SPEC §11.4.
    /// </summary>
    public const string ExitRecordType = "bridge_exit";

    private readonly Socket _socket;
    private readonly NetworkStream _network;
    private readonly Stream _output;
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private PiBridgeTransport(Socket socket, NetworkStream network, byte[] remainder)
    {
        _socket = socket;
        _network = network;

        // End of stream is observed where the protocol pump reads, and it is the bridge's exit signal: the bridge closes
        // the connection when Pi exits and on any transport error, so a later write must not be mistaken for a live
        // session. ADR-0045.
        _output = new AcknowledgedOutput(remainder, network, OnEndOfStream);
    }

    public override Stream Input => _network;

    public override Stream Output => _output;

    public override Stream? Error => null;

    public override bool HasExited => _ended.Task.IsCompleted;

    /// <summary>
    /// Connects to the bridge, sends the start frame, and reads its acknowledgement. A refusal is a
    /// <see cref="PiRpcStartException"/> carrying <see cref="RuntimeErrorCodes.AdapterUnavailable"/>, so a Supervisor that
    /// cannot reach the bridge refuses the start instead of launching nothing and reporting running.
    /// SPEC §16.7, ADR-0045.
    /// </summary>
    public static async Task<PiBridgeTransport> StartAsync(
        SupervisorRuntimeOptions options,
        string workspace,
        string agentDirectory,
        string providerId,
        string model,
        PiSteerLaunch? steering,
        CancellationToken cancellationToken)
    {
        if (!TryResolveLoopback(options.BridgeEndpoint, out _, out _))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "Supervisor:Runtime:BridgeEndpoint must be an IPv4 loopback http URL with an explicit port and no path.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.StartTimeout);

        var delay = TimeSpan.FromMilliseconds(25);
        while (true)
        {
            try
            {
                var attempt = await ConnectAndStartAsync(options, workspace, agentDirectory, providerId, model, steering, deadline.Token)
                    .ConfigureAwait(false);
                if (attempt.Transport is not null)
                {
                    return attempt.Transport;
                }
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The start deadline, not the caller, cancelled this attempt: a bridge that never acknowledged is a
                // refusal, not a cancellation that may escape as an unhandled exception from the Supervisor loop.
                // SPEC §16.7, ADR-0045.
                throw new PiRpcStartException(
                    RuntimeErrorCodes.AdapterUnavailable,
                    $"The Pi bridge at {options.BridgeEndpoint} did not accept a session before the start timeout.",
                    exception);
            }

            // A bridge serves one session at a time and releases its slot when the previous connection closes. A
            // sequential attempt is a retry, not a second Supervisor contending for the session. The wait backs off so a
            // genuinely occupied bridge costs a handful of attempts rather than one every 25 ms, and the deadline turns
            // it into a refusal. ADR-0045.
            try
            {
                await Task.Delay(delay, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new PiRpcStartException(
                    RuntimeErrorCodes.AdapterUnavailable,
                    $"The Pi bridge at {options.BridgeEndpoint} did not accept a session before the start timeout.",
                    exception);
            }

            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 1000));
        }
    }

    /// <summary>Either the connected session, or the fact that the bridge was still releasing the previous one.</summary>
    private readonly record struct StartAttempt(PiBridgeTransport? Transport);

    private static async Task<StartAttempt> ConnectAndStartAsync(
        SupervisorRuntimeOptions options,
        string workspace,
        string agentDirectory,
        string providerId,
        string model,
        PiSteerLaunch? steering,
        CancellationToken cancellationToken)
    {
        if (!TryResolveLoopback(options.BridgeEndpoint, out var host, out var port))
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "Supervisor:Runtime:BridgeEndpoint must be an IPv4 loopback http URL with an explicit port and no path.");
        }

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        NetworkStream? network = null;
        try
        {
            await socket.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            network = new NetworkStream(socket, ownsSocket: false);

            var requestId = Guid.NewGuid().ToString("N");
            var frame = JsonSerializer.Serialize(
                new Dictionary<string, object?>
                {
                    ["id"] = requestId,
                    ["type"] = "start",
                    ["executable"] = PiLaunch.Executable(options),
                    ["arguments"] = PiLaunch.Arguments(options, providerId, model, steering),
                    ["workingDirectory"] = workspace,
                    ["environment"] = PiLaunch.ExtraEnvironment(options, agentDirectory, steering),
                },
                PiRpcJson.SerializerOptions);

            await network.WriteAsync(Encoding.UTF8.GetBytes(frame + "\n"), cancellationToken).ConfigureAwait(false);

            var remainder = await ReadAcknowledgedAsync(network, requestId, cancellationToken).ConfigureAwait(false);
            if (remainder is null)
            {
                // The bridge was serving another session and refused this one on accept. Disposal belongs to the caller's
                // retry loop, which treats it like any other transient close.
                await DisposeConnectionAsync(network, socket).ConfigureAwait(false);
                return new StartAttempt(null);
            }

            return new StartAttempt(new PiBridgeTransport(socket, network, remainder));
        }
        catch (PiRpcStartException)
        {
            await DisposeConnectionAsync(network, socket).ConfigureAwait(false);
            throw;
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.ConnectionRefused)
        {
            await DisposeConnectionAsync(network, socket).ConfigureAwait(false);

            // Nothing is listening. Retrying cannot change that before the start deadline, and a Supervisor that
            // cannot reach the bridge must refuse the start rather than launch nothing and report running.
            // SPEC §16.7, ADR-0045.
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                $"The Pi bridge at {options.BridgeEndpoint} is not reachable; Pi was not started.",
                exception);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The token that cancelled this attempt is the caller's or the start deadline; the retry loop tells them
            // apart. Disposal happens here either way, and the loop converts the deadline case to a refusal while the
            // caller's cancellation propagates as the cancellation every other await in the start path produces.
            // SPEC §16.7.
            await DisposeConnectionAsync(network, socket).ConfigureAwait(false);
            throw;
        }
        catch (Exception exception) when (exception is SocketException or IOException)
        {
            await DisposeConnectionAsync(network, socket).ConfigureAwait(false);

            // A reset before any record is not a refusal: the bridge did not accept this session. It is transient while
            // a previous session is still closing, so the caller retries until the start deadline. A refused frame, by
            // contrast, arrives as a well-formed refusal and is not retried.
            if (!cancellationToken.IsCancellationRequested)
            {
                return new StartAttempt(null);
            }

            throw;
        }
    }

    public override void CloseInput()
    {
        try
        {
            // Half-closing tells the bridge the Supervisor is done writing, exactly as closing a child's stdin does.
            _socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // The bridge already closed the connection.
        }
    }

    public override void Kill()
    {
        // Closing the connection is what makes the bridge end the process group it leads. This transport owns no child
        // of its own; the pump observes end of stream and marks the session finished. Completing the wait here too is
        // what lets a caller that killed after a failed pump return: that pump will never read another end of stream.
        // ADR-0045.
        CloseConnection();
        _ended.TrySetResult();
    }

    public override async Task WaitForExitAsync(CancellationToken cancellationToken) =>
        await _ended.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        CloseConnection();
        _network.Dispose();
        _socket.Dispose();
    }

    private void OnEndOfStream()
    {
        _ended.TrySetResult();
        SignalExited();
    }

    private void CloseConnection()
    {
        try
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // Already closed by the bridge, or never connected.
        }
    }

    /// <summary>
    /// Reads the one-line acknowledgement. A <c>busy</c> event means the bridge was serving another session and the
    /// caller retries after a short wait; a close with no record is a broken bridge and becomes a refusal rather than an
    /// unbounded retry. <see langword="null"/> is the busy case. ADR-0045.
    /// </summary>
    private static async Task<byte[]?> ReadAcknowledgedAsync(
        NetworkStream network,
        string requestId,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var accumulated = new MemoryStream();

        while (true)
        {
            var read = await network.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                // The bridge said nothing. That is a broken bridge, not a busy one, so it is refused rather than
                // retried for the whole start timeout.
                throw new PiRpcStartException(
                    RuntimeErrorCodes.AdapterUnavailable,
                    "The Pi bridge closed the connection without accepting or refusing the session.");
            }

            var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            if (newline < 0)
            {
                await accumulated.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                if (accumulated.Length > PiRpcJsonLineReader.DefaultMaxRecordBytes)
                {
                    throw new PiRpcStartException(
                        RuntimeErrorCodes.AdapterUnavailable,
                        "The Pi bridge's start acknowledgement exceeded the record bound.");
                }

                continue;
            }

            await accumulated.WriteAsync(buffer.AsMemory(0, newline), cancellationToken).ConfigureAwait(false);
            var remainder = buffer.AsSpan(newline + 1, read - newline - 1).ToArray();

            var line = Encoding.UTF8
                .GetString(accumulated.GetBuffer(), 0, (int)accumulated.Length)
                .TrimEnd('\r');

            if (IsBusyRecord(line))
            {
                return null;
            }

            ReadAcknowledgement(line, requestId);
            return remainder;
        }
    }

    private static bool IsBusyRecord(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            return PiRpcJson.ReadString(document.RootElement, "event") == "busy";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void ReadAcknowledgement(string line, string requestId)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException exception)
        {
            throw new PiRpcStartException(
                RuntimeErrorCodes.AdapterUnavailable,
                "The Pi bridge's start acknowledgement was not valid JSON.",
                exception);
        }

        using (document)
        {
            var root = document.RootElement;
            if (PiRpcJson.ReadString(root, "type") != "response"
                || !string.Equals(PiRpcJson.ReadString(root, "id"), requestId, StringComparison.Ordinal))
            {
                throw new PiRpcStartException(
                    RuntimeErrorCodes.AdapterUnavailable,
                    "The Pi bridge answered a different start request than the one this session sent.");
            }

            if (PiRpcJson.ReadBoolean(root, "success") is not true)
            {
                throw new PiRpcStartException(
                    RuntimeErrorCodes.AdapterUnavailable,
                    $"The Pi bridge refused the session: {PiRpcJson.ReadString(root, "error") ?? "no reason reported"}.");
            }
        }
    }

    private static async Task DisposeConnectionAsync(NetworkStream? network, Socket socket)
    {
        if (network is not null)
        {
            await network.DisposeAsync().ConfigureAwait(false);
        }

        socket.Dispose();
    }

    /// <summary>
    /// Resolves the endpoint to an IPv4 loopback socket address. The transport is a plain IPv4 TCP socket and the frame
    /// is written in clear text, so <c>https</c>, a non-IPv4 loopback (<c>[::1]</c>), and a host name are refused here
    /// rather than accepted by a validator and then failing — or, worse, silently sent without TLS. ADR-0045.
    /// </summary>
    private static bool TryResolveLoopback(string? endpoint, out IPAddress host, out int port)
    {
        host = IPAddress.None;
        port = 0;
        if (string.IsNullOrWhiteSpace(endpoint)
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttp
            || parsed.IsDefaultPort
            || parsed.UserInfo.Length != 0
            || parsed.Query.Length != 0
            || parsed.Fragment.Length != 0)
        {
            return false;
        }

        if (!IPAddress.TryParse(parsed.Host, out var address)
            || address.AddressFamily != AddressFamily.InterNetwork
            || !IPAddress.IsLoopback(address)
            || (parsed.AbsolutePath.Length > 1))
        {
            // A path is not a prefix this transport honours; accepting one would silently ignore it.
            return false;
        }

        host = address;
        port = parsed.Port;
        return true;
    }

    /// <summary>
    /// Yields the bytes buffered after the acknowledgement line first, then the live connection. End of stream is
    /// reported once, so <see cref="HasExited"/> stops reporting a dead bridge as a live session.
    /// </summary>
    private sealed class AcknowledgedOutput(byte[] prefix, NetworkStream network, Action onEndOfStream) : Stream
    {
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_offset < prefix.Length)
            {
                var copied = Math.Min(buffer.Length, prefix.Length - _offset);
                prefix.AsMemory(_offset, copied).CopyTo(buffer);
                _offset += copied;
                return copied;
            }

            var read = await network.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                onEndOfStream();
            }

            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
