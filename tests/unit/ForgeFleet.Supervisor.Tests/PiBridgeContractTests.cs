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
public sealed class PiBridgeContractTests(BridgeFixture bridge) : IClassFixture<BridgeFixture>, IDisposable
{
    private readonly List<string> _created = [];

    public void Dispose()
    {
        foreach (var path in _created)
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Best-effort test cleanup.
            }
        }
    }

    // One instance: CA1861 objects to a fresh constant array at each call site, and the frame does not mutate it.
    private static readonly string[] ShellArguments = ["-c", "exit 0"];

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
    public async Task AStartedSession_WritesTheAttemptFile_WhereTheFrameSaidPiWouldFindIt()
    {
        // The Supervisor writes models.json under its own mount of the shared volume; the frame names the path the agent
        // container sees. Here both are the same directory, so the assertion is that the frame named a path the process
        // that reads it can open, with the file already there — the property that was wrong when the frame carried the
        // Supervisor's temp directory. ADR-0045.
        var shared = SharedTemp();
        using var pi = new FakePiExecutable();
        var options = new SupervisorRuntimeOptions
        {
            Adapter = SupervisorRuntimeOptions.PiAdapter,
            Transport = SupervisorRuntimeOptions.TransportBridge,
            BridgeEndpoint = Endpoint(),
            Executable = pi.ExecutablePath,
            SharedVolumePath = shared,
            AgentDirectoryPath = shared,
            WorkspacePath = pi.Workspace,
            GatewayBaseUrl = "http://gateway.test/v1",
            Model = "test-model",
            StartTimeout = TimeSpan.FromSeconds(5),
        };
        var runtime = new PiRpcAgentRuntime(options, NullLogger<PiRpcAgentRuntime>.Instance);

        RuntimeSession session;
        try
        {
            session = await runtime.StartAsync(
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
                    WorkspacePath = pi.Workspace,
                },
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                $"start failed: {exception.Message}. bridge log:\n{Bridge().ErrorText()}",
                exception);
        }

        try
        {
            // Pi recorded the directory the frame named. That path is under the shared volume, and it holds the
            // credential file the Supervisor wrote — the two mounts name the same directory.
            var named = pi.AgentDirectory();
            Assert.StartsWith(shared, named, StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(named, "models.json")));

            // The token reached that file, and only there.
            Assert.Contains("attempt-token", pi.ModelsJson(), StringComparison.Ordinal);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task SteeringOverTheBridge_PassesTheExtensionToPi_WithoutCheckingTheSupervisorsFilesystem()
    {
        // The extension is installed in the agent image, not the Supervisor's. A presence check against this host would
        // always be false, so `-e` would never be passed and Immediate steering would be silently impossible. With the
        // shipped default path, which does not exist here, the bridge must still load it and name it in the frame.
        // ADR-0043, ADR-0045.
        var shippedPath = new PiSteeringOptions().ExtensionPath;
        Assert.False(File.Exists(shippedPath));

        var key = SteerKey.Create();
        using var pi = new FakePiExecutable(new FakePiBehaviour { ConsumeSteerKeyFile = true });
        var shared = SharedTemp();
        var options = new SupervisorRuntimeOptions
        {
            Adapter = SupervisorRuntimeOptions.PiAdapter,
            Transport = SupervisorRuntimeOptions.TransportBridge,
            BridgeEndpoint = Endpoint(),
            Executable = pi.ExecutablePath,
            SharedVolumePath = shared,
            AgentDirectoryPath = shared,
            WorkspacePath = pi.Workspace,
            GatewayBaseUrl = "http://gateway.test/v1",
            Model = "test-model",
            StartTimeout = TimeSpan.FromSeconds(5),
            Steering = new PiSteeringOptions
            {
                Enabled = true,
                // A loopback endpoint the extension would answer on, but nothing listens here: the point is that the
                // adapter passes -e, not that the health check succeeds.
                Endpoint = $"http://127.0.0.1:{BridgeProcess.FreePort()}",
                ProbeTimeout = TimeSpan.FromMilliseconds(100),
            },
        };
        var runtime = new PiRpcAgentRuntime(options, NullLogger<PiRpcAgentRuntime>.Instance);

        var session = await runtime.StartAsync(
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
                SteerKey = key,
                WorkspacePath = pi.Workspace,
            },
            CancellationToken.None);

        try
        {
            var arguments = pi.Arguments();
            var extension = Array.IndexOf(arguments, "-e");
            Assert.True(extension >= 0, $"Pi was not started with -e over the bridge: {string.Join(' ', arguments)}");
            Assert.Equal(shippedPath, arguments[extension + 1]);
            Assert.Contains("FORGEFLEET_STEER_KEY_FILE=", pi.Environment(), StringComparison.Ordinal);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ADistinctAgentRoot_MapsTheSessionDirectoryOntoTheAgentVisiblePath()
    {
        // The Pod mounts one volume at two paths: the Supervisor writes /var/run/... and Pi reads /agent/... This asserts
        // the frame names the agent root while the file is written under the supervisor root, which an identity mapping
        // (both roots equal) cannot. ADR-0045.
        var supervisorRoot = SharedTemp();
        var agentRoot = $"/agent-{Guid.NewGuid():N}";
        using var pi = new FakePiExecutable();
        var options = new SupervisorRuntimeOptions
        {
            Adapter = SupervisorRuntimeOptions.PiAdapter,
            Transport = SupervisorRuntimeOptions.TransportBridge,
            BridgeEndpoint = Endpoint(),
            Executable = pi.ExecutablePath,
            SharedVolumePath = supervisorRoot,
            AgentDirectoryPath = agentRoot,
            WorkspacePath = pi.Workspace,
            GatewayBaseUrl = "http://gateway.test/v1",
            Model = "test-model",
            StartTimeout = TimeSpan.FromSeconds(5),
        };
        var runtime = new PiRpcAgentRuntime(options, NullLogger<PiRpcAgentRuntime>.Instance);

        // The two roots are not the same directory on this host, so Pi cannot open the agent path. The frame names it
        // before the handshake, so the start fails after Pi records the environment; the mapping, not a live session, is
        // the property under test. Any session that did start is stopped so the bridge's one slot is released.
        try
        {
            var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None);
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
        catch (PiRpcStartException)
        {
            // Expected: Pi was handed a path under AgentDirectoryPath that this fake cannot read.
        }

        // The frame must name the agent mount, not the Supervisor's. The session directory's own name is the relative
        // segment AgentVisiblePath appends, so the assertion is exact: agentRoot + the same name that was created under
        // the supervisor mount, which the cleanup removes after the failed start.
        var named = pi.AgentDirectory();
        Assert.Equal(agentRoot, Path.GetDirectoryName(named));
        Assert.Matches(@"forge-fleet-pi-[0-9a-f]{32}$", Path.GetFileName(named));
    }

    [Fact]
    public async Task ASilentListener_IsRefused_WithAdapterUnavailable_NotACancellation()
    {
        // A bridge that accepts and never answers must be a refused start. Otherwise the start timeout escapes as
        // OperationCanceledException into the Supervisor loop, which treats it as a shutdown. ADR-0045.
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var accepted = listener.AcceptSocketAsync();

        var runtime = new PiRpcAgentRuntime(
            new SupervisorRuntimeOptions
            {
                Adapter = SupervisorRuntimeOptions.PiAdapter,
                Transport = SupervisorRuntimeOptions.TransportBridge,
                BridgeEndpoint = endpoint,
                SharedVolumePath = SharedTemp(),
                AgentDirectoryPath = Path.GetTempPath(),
                WorkspacePath = Path.GetTempPath(),
                GatewayBaseUrl = "http://gateway.test/v1",
                Model = "test-model",
                StartTimeout = TimeSpan.FromMilliseconds(400),
            },
            NullLogger<PiRpcAgentRuntime>.Instance);

        var exception = await Assert.ThrowsAsync<PiRpcStartException>(() =>
            runtime.StartAsync(AgentTaskFor(Path.GetTempPath()), CancellationToken.None));

        Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, exception.ErrorCode);
        listener.Stop();
        await accepted.ContinueWith(_ => { }, CancellationToken.None);
    }

    private static ForgeFleet.Contracts.Runtime.AgentTask AgentTaskFor(string workspace) => new()
    {
        RunId = 1,
        TaskId = 2,
        AttemptId = "attempt-1",
        RequirementsRevision = 1,
        RepositoryUrl = "https://example.invalid/repository.git",
        Branch = "task/124",
        Instruction = "do the work",
        AttemptToken = "attempt-token",
        WorkspacePath = workspace,
    };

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
            arguments = ShellArguments,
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
        var (_, Success, Error, _) = await RawStartAsync(Endpoint(), new
        {
            id = "no-workspace",
            type = "start",
            executable = "/bin/sh",
            arguments = ShellArguments,
            environment = new Dictionary<string, string>(),
        });

        Assert.False(Success);
        Assert.Contains("working directory", Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AStartFrameThatIsNotTheFirstRecord_IsRefused()
    {
        var (_, Success, Error, _) = await RawStartAsync(Endpoint(), new
        {
            id = "not-a-start",
            type = "prompt",
            arguments = Array.Empty<string>(),
        });

        Assert.False(Success);
        Assert.Contains("start frame", Error, StringComparison.Ordinal);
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
                SharedVolumePath = SharedTemp(),
                AgentDirectoryPath = Path.GetTempPath(),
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
                SharedVolumePath = SharedTemp(),
                AgentDirectoryPath = Path.GetTempPath(),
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
            arguments = ShellArguments,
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

        // The fixture's bridge serves one session at a time and answers an explicit `busy` event while a previous
        // session is reaping. That is not the frame under test, so the send is retried until the bridge answers the frame
        // itself. ADR-0045.
        for (var attempt = 0; attempt < 200; attempt++)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Parse(uri.Host), uri.Port, CancellationToken.None);
            await using var stream = client.GetStream();
            await stream.WriteAsync(
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame) + "\n"),
                CancellationToken.None).ConfigureAwait(false);

            var reply = await ReadRecordAsync(stream);
            if (reply.Busy)
            {
                await Task.Delay(25, CancellationToken.None);
                continue;
            }

            return (reply.Id, reply.Success, reply.Error, reply.Data);
        }

        throw new TimeoutException("The bridge stayed busy and never answered the frame.");
    }

    private static async Task<(string? Id, bool Success, string? Error, JsonElement Data, bool Busy)> ReadRecordAsync(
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
                var busy = root.TryGetProperty("event", out var eventElement) && eventElement.GetString() == "busy";
                var success = root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True;
                var error = root.TryGetProperty("error", out var errorElement) ? errorElement.GetString() : null;
                var data = root.TryGetProperty("data", out var dataElement) ? dataElement.Clone() : default;
                return (id, success, error, data, busy);
            }

            var read = await stream.ReadAsync(chunk.AsMemory(), deadline.Token).ConfigureAwait(false);
            Assert.NotEqual(0, read);
            await buffer.WriteAsync(chunk.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
        }
    }

    private string SharedTemp()
    {
        var path = Path.Combine(Path.GetTempPath(), $"forge-fleet-shared-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _created.Add(path);
        return path;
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
