using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ForgeFleet.Contracts.Runtime;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// The properties of the bridge transport that the re-run of the adapter's protocol tests cannot state, because they are
/// about the socket rather than the records: where it listens, what a Supervisor that cannot reach it does, and what a
/// start frame may name. ADR-0045.
/// </summary>
public sealed class PiBridgeContractTests(BridgeFixture bridge) : IClassFixture<BridgeFixture>
{
    [Fact]
    public async Task TheBridgeListensOnLiteralLoopback_AndNotOnAWildcardAddress()
    {
        // A Pod shares its network namespace, so loopback is the whole reachability boundary. Observing the address the
        // bridge reports, plus an attempt through a non-loopback local address, is the closest a single host can get to
        // "another Pod cannot reach it": a wildcard bind would answer on the second address, loopback cannot.
        var (address, failure) = await HandshakeAsync(Endpoint());
        Assert.Null(failure);
        Assert.Equal("127.0.0.1", address);

        var routable = LocalNonLoopbackAddress();
        if (routable is null)
        {
            return;
        }

        using var probe = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var refused = false;
        try
        {
            await probe.ConnectAsync(routable, Bridge().Port, timeout.Token);
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            refused = true;
        }

        Assert.True(refused, $"The bridge answered on {routable}, so it is not bound to loopback only.");
    }

    [Fact]
    public async Task AStartFrameThatNamesACredentialVariable_IsRefused_AndPiIsNotStarted()
    {
        // The frame carries per-session paths, never the attempt token. A frame that tries to pass a credential by
        // environment is refused rather than filtered, so a Supervisor that believes it handed over a secret learns
        // that it did not. SPEC §17, LLM-01.
        var refusal = await RawStartAsync(Endpoint(), new
        {
            id = "credential-frame",
            type = "start",
            executable = "/bin/sh",
            arguments = new[] { "-c", "exit 0" },
            workingDirectory = Path.GetTempPath(),
            environment = new Dictionary<string, string>
            {
                ["PI_API_KEY"] = "must-not-cross-the-frame",
            },
        });

        Assert.Equal("credential-frame", refusal.Id);
        Assert.False(refusal.Success);
        Assert.Contains("PI_API_KEY", refusal.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("must-not-cross-the-frame", refusal.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStartFrameWithNoWorkingDirectory_IsRefused()
    {
        var refusal = await RawStartAsync(Endpoint(), new
        {
            id = "no-workspace",
            type = "start",
            executable = "/bin/sh",
            arguments = new[] { "-c", "exit 0" },
            environment = new Dictionary<string, string>(),
        });

        Assert.False(refusal.Success);
        Assert.Contains("working directory", refusal.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AStartFrameThatIsNotTheFirstRecord_IsRefused()
    {
        var refusal = await RawStartAsync(Endpoint(), new
        {
            id = "not-a-start",
            type = "prompt",
            arguments = Array.Empty<string>(),
        });

        Assert.False(refusal.Success);
        Assert.Contains("start frame", refusal.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASupervisorThatCannotReachTheBridge_RefusesTheStart_WithAdapterUnavailable()
    {
        // Nothing is listening: a Supervisor that cannot reach the bridge must refuse the start rather than launch
        // nothing and report running, which is the failure the sidecar shape exists to make impossible. SPEC §16.7.
        var runtime = new PiRpcAgentRuntime(
            new SupervisorRuntimeOptions
            {
                Adapter = SupervisorRuntimeOptions.PiAdapter,
                Transport = SupervisorRuntimeOptions.TransportBridge,
                BridgeEndpoint = $"http://127.0.0.1:{BridgeProcess.FreePort()}",
                WorkspacePath = Path.GetTempPath(),
                GatewayBaseUrl = "http://gateway.test/v1",
                Model = "test-model",
                StartTimeout = TimeSpan.FromMilliseconds(500),
            },
            NullLogger<PiRpcAgentRuntime>.Instance);

        var exception = await Assert.ThrowsAsync<PiRpcStartException>(() =>
            runtime.StartAsync(
                new AgentTask
                {
                    RunId = 1,
                    TaskId = 2,
                    AttemptId = "attempt-1",
                    RequirementsRevision = 1,
                    RepositoryUrl = "https://example.invalid/repository.git",
                    Branch = "task/124",
                    Instruction = "do the work",
                    AttemptToken = "attempt-token",
                    WorkspacePath = Path.GetTempPath(),
                },
                CancellationToken.None));

        Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, exception.ErrorCode);
    }

    [Fact]
    public async Task ANonLoopbackBridgeEndpoint_IsRefused_BeforeAConnectionIsAttempted()
    {
        var runtime = new PiRpcAgentRuntime(
            new SupervisorRuntimeOptions
            {
                Adapter = SupervisorRuntimeOptions.PiAdapter,
                Transport = SupervisorRuntimeOptions.TransportBridge,
                BridgeEndpoint = "http://10.0.0.1:43124",
                WorkspacePath = Path.GetTempPath(),
                GatewayBaseUrl = "http://gateway.test/v1",
                Model = "test-model",
            },
            NullLogger<PiRpcAgentRuntime>.Instance);

        var exception = await Assert.ThrowsAsync<PiRpcStartException>(() =>
            runtime.StartAsync(
                new AgentTask
                {
                    RunId = 1,
                    TaskId = 2,
                    AttemptId = "attempt-1",
                    RequirementsRevision = 1,
                    RepositoryUrl = "https://example.invalid/repository.git",
                    Branch = "task/124",
                    Instruction = "do the work",
                    AttemptToken = "attempt-token",
                    WorkspacePath = Path.GetTempPath(),
                },
                CancellationToken.None));

        Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, exception.ErrorCode);
        Assert.Contains("loopback", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private BridgeProcess Bridge() =>
        bridge.Bridge ?? throw new InvalidOperationException("The bridge fixture did not start.");

    private string Endpoint() => Bridge().Endpoint;

    private static async Task<(string? Address, string? Failure)> HandshakeAsync(string endpoint)
    {
        var uri = new Uri(endpoint);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Parse(uri.Host), uri.Port, CancellationToken.None);
        await using var stream = client.GetStream();

        var frame = JsonSerializer.Serialize(new
        {
            id = "probe",
            type = "start",
            executable = "/bin/sh",
            arguments = new[] { "-c", "exit 0" },
            workingDirectory = Path.GetTempPath(),
            environment = new Dictionary<string, string>(),
        });
        await stream.WriteAsync(Encoding.UTF8.GetBytes(frame + "\n"), CancellationToken.None);

        var reply = await ReadRecordAsync(stream);
        Assert.True(reply.Success, reply.Error);
        var address = reply.Data.GetProperty("address").GetString();
        return (address?.Split(':')[0], null);
    }

    private static async Task<(string? Id, bool Success, string? Error, JsonElement Data)> RawStartAsync(
        string endpoint,
        object frame)
    {
        var uri = new Uri(endpoint);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Parse(uri.Host), uri.Port, CancellationToken.None);
        await using var stream = client.GetStream();
        await stream.WriteAsync(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame) + "\n"),
            CancellationToken.None).ConfigureAwait(false);

        var reply = await ReadRecordAsync(stream);
        return (reply.Id, reply.Success, reply.Error, reply.Data);
    }

    private static async Task<(string? Id, bool Success, string? Error, JsonElement Data)> ReadRecordAsync(
        Stream stream)
    {
        var buffer = new MemoryStream();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var chunk = new byte[1024];
        while (true)
        {
            var newline = Array.IndexOf(buffer.GetBuffer(), (byte)'\n', 0, (int)buffer.Length);
            if (newline >= 0)
            {
                var line = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, newline);
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                var id = root.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
                var success = root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True;
                var error = root.TryGetProperty("error", out var errorElement) ? errorElement.GetString() : null;
                var data = root.TryGetProperty("data", out var dataElement) ? dataElement.Clone() : default;
                return (id, success, error, data);
            }

            var read = await stream.ReadAsync(chunk.AsMemory(), deadline.Token).ConfigureAwait(false);
            Assert.NotEqual(0, read);
            await buffer.WriteAsync(chunk.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
        }
    }

    private static IPAddress? LocalNonLoopbackAddress()
    {
        foreach (var networkInterface in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
            {
                continue;
            }

            foreach (var unicast in networkInterface.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(unicast.Address))
                {
                    return unicast.Address;
                }
            }
        }

        return null;
    }
}
