using System.Diagnostics;
using System.Text.Json;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// Drives the Pi adapter against a scripted <c>pi</c>. Each test observes the child process rather than trusting the
/// adapter's own claim: the arguments, working directory, agent-directory mode, models.json contents, stdin commands,
/// and the process tree after a stop are all read by the test. SPEC §16.7, LLM-01, LLM-04.
/// </summary>
/// <remarks>
/// The class is abstract so the same tests run twice, unchanged: once over the child-process transport and once over the
/// agent-side bridge on loopback. The bridge must re-run these assertions rather than restate them (ADR-0045), and a
/// subclass that only changed the transport is what guarantees that.
/// </remarks>
public abstract class PiRpcAgentRuntimeTests : IAsyncLifetime
{
    private const string AttemptToken = "attempt-scoped-token";
    private const string GatewayBaseUrl = "http://gateway.test/v1";
    private const string Model = "test-model";

    public virtual Task InitializeAsync() => Task.CompletedTask;

    public virtual Task DisposeAsync() => Task.CompletedTask;

    /// <summary>
    /// Points the session at whichever transport this subclass exercises. The default is the child process, which the
    /// adapter always supported; the bridge subclass overrides it. ADR-0045.
    /// </summary>
    protected virtual void ConfigureTransport(SupervisorRuntimeOptions options)
    {
    }

    /// <summary>Whether this subclass reaches Pi through the bridge rather than as a child process.</summary>
    protected virtual bool UsesBridgeTransport => false;

    [Fact]
    public async Task Start_SpawnsPiWithTheProtocolArguments_InTheTaskWorkspace_AndWritesOnlyTheAttemptToken()
    {
        using var pi = new FakePiExecutable();
        var options = Options(pi);
        options.WorkspacePath = Path.GetTempPath();
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None);

        try
        {
            Assert.StartsWith("pi-", session.SessionId, StringComparison.Ordinal);
            Assert.Equal(
                ["--mode", "rpc", "--no-session", "-na", "--no-approve", "--provider", "forge-fleet", "--model", Model],
                pi.Arguments());
            Assert.Equal(RealPath(pi.Workspace), RealPath(pi.WorkingDirectory()));
            Assert.DoesNotContain(AttemptToken, string.Join('\n', pi.Arguments()), StringComparison.Ordinal);

            var agentDirectory = pi.AgentDirectory();
            Assert.True(Directory.Exists(agentDirectory));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(agentDirectory));
            }

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(Path.Combine(agentDirectory, "models.json")));
            }

            var models = pi.ModelsJson();
            Assert.Contains(AttemptToken, models, StringComparison.Ordinal);
            Assert.DoesNotContain("OPENAI_API_KEY", models, StringComparison.Ordinal);
            Assert.DoesNotContain("ANTHROPIC_API_KEY", models, StringComparison.Ordinal);
            Assert.DoesNotContain("PI_API_KEY", models, StringComparison.Ordinal);

            using var document = JsonDocument.Parse(models);
            var provider = document.RootElement.GetProperty("providers").GetProperty("forge-fleet");
            Assert.Equal(GatewayBaseUrl, provider.GetProperty("baseUrl").GetString());
            Assert.Equal(AttemptToken, provider.GetProperty("apiKey").GetString());
            Assert.Equal("openai-completions", provider.GetProperty("api").GetString());
            Assert.Equal(Model, provider.GetProperty("models")[0].GetProperty("id").GetString());
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }

        Assert.False(Directory.Exists(pi.AgentDirectory()));
    }

    [Fact]
    public async Task Start_WithoutAWorkspace_IsRefused_AndNoProcessIsSpawned()
    {
        using var pi = new FakePiExecutable();
        var options = Options(pi);
        options.WorkspacePath = null;
        var runtime = CreateRuntime(options);

        var exception = await Assert.ThrowsAsync<PiRpcStartException>(() =>
            runtime.StartAsync(AgentTaskFor(workspace: null), CancellationToken.None));

        Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, exception.ErrorCode);
        Assert.False(pi.Started);
    }

    [Fact]
    public async Task Start_WhenTheHandshakeAnswerHasAnotherId_IsRefusedRatherThanAcceptedByArrival()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { WrongGetStateId = true });
        var options = Options(pi);
        options.StartTimeout = TimeSpan.FromMilliseconds(250);
        var runtime = CreateRuntime(options);

        var exception = await Assert.ThrowsAsync<PiRpcStartException>(() =>
            runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None));

        Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, exception.ErrorCode);
        Assert.True(pi.Started);
        Assert.False(Directory.Exists(pi.AgentDirectory()));
    }

    [Fact]
    public async Task Start_WhenPiExitsBeforeTheHandshake_IsRefusedAndLeavesNoAgentDirectoryBehind()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { ExitWithoutAnswering = true });
        var runtime = CreateRuntime(Options(pi));

        var exception = await Assert.ThrowsAsync<PiRpcStartException>(() =>
            runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None));

        Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, exception.ErrorCode);
        Assert.True(pi.Started);
        Assert.False(Directory.Exists(pi.AgentDirectory()));
    }

    [Fact]
    public async Task Start_WhenTheHandshakeHasNoStateFields_IsRefusedRatherThanPublishedAsHealthy()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { GetStateWithoutState = true });
        var runtime = CreateRuntime(Options(pi));

        var exception = await Assert.ThrowsAsync<PiRpcStartException>(() =>
            runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None));

        Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, exception.ErrorCode);
        Assert.Contains("isStreaming", exception.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(pi.AgentDirectory()));
    }

    [Fact]
    public async Task Start_GivesTheChildOnlyTheAllowlistedEnvironment_NotAnInheritedProviderSecret()
    {
        const string secretName = "FORGEFLEET_TEST_AMBIENT_SECRET";
        const string secretValue = "must-not-reach-pi";
        Environment.SetEnvironmentVariable(secretName, secretValue);
        using var pi = new FakePiExecutable();
        var runtime = CreateRuntime(Options(pi));

        RuntimeSession? session = null;
        try
        {
            session = await runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None);
            var environment = pi.Environment();

            Assert.DoesNotContain(secretName, environment, StringComparison.Ordinal);
            Assert.DoesNotContain(secretValue, environment, StringComparison.Ordinal);
            Assert.Contains("PATH=", environment, StringComparison.Ordinal);
            Assert.Contains("PI_CODING_AGENT_DIR=", environment, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretName, null);
            if (session is not null)
            {
                await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
            }
        }
    }

    [Fact]
    public async Task Start_WhenTheExecutableDoesNotExist_IsRefusedInsteadOfEscapingAsAFrameworkError()
    {
        using var pi = new FakePiExecutable();
        var options = Options(pi);
        options.Executable = Path.Combine(pi.Workspace, "no-such-pi");
        var runtime = CreateRuntime(options);

        var exception = await Assert.ThrowsAsync<PiRpcStartException>(() =>
            runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None));

        Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, exception.ErrorCode);
        Assert.False(pi.Started);
    }

    [Fact]
    public async Task Start_WithoutAnAttemptToken_IsRefused_AndNoProcessIsSpawned()
    {
        using var pi = new FakePiExecutable();
        var runtime = CreateRuntime(Options(pi));

        var exception = await Assert.ThrowsAsync<PiRpcStartException>(() =>
            runtime.StartAsync(AgentTaskFor(pi.Workspace, token: null), CancellationToken.None));

        Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, exception.ErrorCode);
        Assert.False(pi.Started);
    }

    [Fact]
    public async Task Start_UsesTheConfiguredWorkspace_WhenTheTaskHasNone()
    {
        using var pi = new FakePiExecutable();
        var options = Options(pi);
        options.WorkspacePath = pi.Workspace;
        var runtime = CreateRuntime(options);

        var session = await runtime.StartAsync(AgentTaskFor(workspace: null), CancellationToken.None);
        try
        {
            Assert.Equal(RealPath(pi.Workspace), RealPath(pi.WorkingDirectory()));
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Start_SendsTheInitialPrompt_WhenTheTaskHasOne_AndStaysIdleWhenItDoesNot()
    {
        using var pi = new FakePiExecutable();
        var runtime = CreateRuntime(Options(pi));

        var prompted = await runtime.StartAsync(AgentTaskFor(pi.Workspace, instruction: "do the work"), CancellationToken.None);
        try
        {
            Assert.Contains("prompt", pi.CommandTypes());
            Assert.Contains("do the work", pi.CommandMessages());
        }
        finally
        {
            await runtime.StopSessionAsync(prompted.SessionId, CancellationToken.None);
        }

        using var idlePi = new FakePiExecutable();
        var idleRuntime = CreateRuntime(Options(idlePi));
        var idle = await idleRuntime.StartAsync(AgentTaskFor(idlePi.Workspace, instruction: string.Empty), CancellationToken.None);
        try
        {
            Assert.DoesNotContain("prompt", idlePi.CommandTypes());
        }
        finally
        {
            await idleRuntime.StopSessionAsync(idle.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Enqueue_IsAppliedOnlyWhenPiReportsQueued_AndAnImmediateSteerNeverReachesStdin()
    {
        using var pi = new FakePiExecutable();
        var runtime = CreateRuntime(Options(pi));
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None);

        try
        {
            var beforeImmediate = pi.Commands().Length;
            foreach (var unsupported in new[] { DeliveryMode.Immediate, DeliveryMode.RestartFromCheckpoint })
            {
                var refused = await runtime.SteerAsync(
                    session.SessionId,
                    new AgentInstruction("do not send this", unsupported, "operator"),
                    CancellationToken.None);

                Assert.Equal(DeliveryStatus.Rejected, refused.Status);
                Assert.Equal(RuntimeErrorCodes.UnsupportedDeliveryMode, refused.ErrorCode);
            }

            Assert.Equal(beforeImmediate, pi.Commands().Length);

            var queued = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("continue", DeliveryMode.Enqueue, "operator"),
                CancellationToken.None);
            Assert.Equal(DeliveryStatus.Applied, queued.Status);
            Assert.Contains("steer", pi.CommandTypes());

            var handled = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("HANDLED by an extension", DeliveryMode.Enqueue, "operator"),
                CancellationToken.None);
            Assert.NotEqual(DeliveryStatus.Applied, handled.Status);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Immediate_WhenTheExtensionIsReachable_IsAppliedThroughTheChannel_AndNeverReachesStdin()
    {
        var key = SteerKey.Create();
        using var extension = new FakeSteerExtension(key);
        using var package = new FakeExtensionPackage();
        using var pi = new FakePiExecutable(new FakePiBehaviour { ConsumeSteerKeyFile = true });
        var options = Options(pi);
        options.Steering.Enabled = true;
        options.Steering.Endpoint = extension.BaseUri.ToString();
        options.Steering.ExtensionPath = package.Path;
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace, steerKey: key), CancellationToken.None);

        try
        {
            Assert.True(session.Capabilities.SupportsImmediateSteering);
            Assert.True(runtime.Capabilities.SupportsImmediateSteering);
            Assert.Contains("-e", pi.Arguments());
            Assert.DoesNotContain(key, string.Join('\n', pi.Arguments()), StringComparison.Ordinal);
            Assert.Contains("FORGEFLEET_STEER_PORT=", pi.Environment(), StringComparison.Ordinal);
            Assert.Contains("FORGEFLEET_STEER_KEY_FILE=", pi.Environment(), StringComparison.Ordinal);
            Assert.DoesNotContain(key, pi.Environment(), StringComparison.Ordinal);
            Assert.DoesNotContain(key, pi.ModelsJson(), StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(pi.AgentDirectory(), "steer-key")));

            var before = pi.Commands().Length;
            var result = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("change course", DeliveryMode.Immediate, "operator", key),
                CancellationToken.None);

            Assert.Equal(DeliveryStatus.Applied, result.Status);
            Assert.Equal(before, pi.Commands().Length);
            var sent = Assert.Single(extension.Requests, request => request.Path == "/steer");
            Assert.Equal(key, sent.Key);
            Assert.Contains("change course", sent.Body, StringComparison.Ordinal);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }

        Assert.False(Directory.Exists(pi.AgentDirectory()));
    }

    [Fact]
    public async Task Immediate_WithANonDefaultKeyHeader_PassesTheHeaderToTheExtension()
    {
        const string header = "X-Test-Steer-Key";
        var key = SteerKey.Create();
        using var extension = new FakeSteerExtension(key, keyHeader: header);
        using var package = new FakeExtensionPackage();
        using var pi = new FakePiExecutable(new FakePiBehaviour { ConsumeSteerKeyFile = true });
        var options = Options(pi);
        options.Steering.Enabled = true;
        options.Steering.Endpoint = extension.BaseUri.ToString();
        options.Steering.ExtensionPath = package.Path;
        options.Steering.KeyHeader = header;
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace, steerKey: key), CancellationToken.None);

        try
        {
            // The extension must read the same header the adapter sends. A hardcoded name in the package would make
            // every health probe answer 401 for a configured value and silently leave the session queue-only.
            Assert.True(session.Capabilities.SupportsImmediateSteering);
            Assert.Contains($"FORGEFLEET_STEER_KEY_HEADER={header}", pi.Environment(), StringComparison.Ordinal);

            var result = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("change course", DeliveryMode.Immediate, "operator", key),
                CancellationToken.None);

            Assert.Equal(DeliveryStatus.Applied, result.Status);
            var sent = Assert.Single(extension.Requests, request => request.Path == "/steer");
            Assert.Equal(key, sent.Key);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Immediate_WhenTheExtensionIsUnreachable_IsRejected_AndNeverFallsBackToStdin()
    {
        var key = SteerKey.Create();
        using var package = new FakeExtensionPackage();
        using var pi = new FakePiExecutable(new FakePiBehaviour { ConsumeSteerKeyFile = true });
        var options = Options(pi);
        options.Steering.Enabled = true;
        options.Steering.Endpoint = $"http://127.0.0.1:{FakeSteerExtension.FreePort()}";
        options.Steering.ExtensionPath = package.Path;
        options.Steering.ProbeTimeout = TimeSpan.FromMilliseconds(100);
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(
            AgentTaskFor(pi.Workspace, steerKey: key),
            CancellationToken.None);

        try
        {
            Assert.False(session.Capabilities.SupportsImmediateSteering);
            Assert.False(runtime.Capabilities.SupportsImmediateSteering);
            var before = pi.Commands().Length;

            var result = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("must not be queued", DeliveryMode.Immediate, "operator", key),
                CancellationToken.None);

            Assert.Equal(DeliveryStatus.Rejected, result.Status);
            Assert.Equal(RuntimeErrorCodes.UnsupportedDeliveryMode, result.ErrorCode);
            Assert.Equal(before, pi.Commands().Length);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Immediate_WhenTheExtensionRefuses_Fails_AndNeverFallsBackToStdin()
    {
        var key = SteerKey.Create();
        using var extension = new FakeSteerExtension(key, steerStatus: 500);
        using var package = new FakeExtensionPackage();
        using var pi = new FakePiExecutable(new FakePiBehaviour { ConsumeSteerKeyFile = true });
        var options = Options(pi);
        options.Steering.Enabled = true;
        options.Steering.Endpoint = extension.BaseUri.ToString();
        options.Steering.ExtensionPath = package.Path;
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace, steerKey: key), CancellationToken.None);

        try
        {
            var before = pi.Commands().Length;
            var result = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("must not be queued", DeliveryMode.Immediate, "operator", key),
                CancellationToken.None);

            Assert.Equal(DeliveryStatus.Failed, result.Status);
            Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, result.ErrorCode);
            Assert.Equal(before, pi.Commands().Length);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Immediate_WhenTheExtensionRejectsTheAttemptKey_LeavesTheSessionQueueOnly_AndSendsNoSteerRequest()
    {
        var extensionKey = SteerKey.Create();
        var taskKey = SteerKey.Create();
        using var extension = new FakeSteerExtension(extensionKey);
        using var package = new FakeExtensionPackage();
        using var pi = new FakePiExecutable(new FakePiBehaviour { ConsumeSteerKeyFile = true });
        var options = Options(pi);
        options.Steering.Enabled = true;
        options.Steering.Endpoint = extension.BaseUri.ToString();
        options.Steering.ExtensionPath = package.Path;
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace, steerKey: taskKey), CancellationToken.None);

        try
        {
            // The health check is the only request the extension may see: a key it rejects must choose the queue-only
            // capability set, never a start failure and never a fallback to Pi's stdin. ADR-0043.
            Assert.False(session.Capabilities.SupportsImmediateSteering);
            var health = Assert.Single(extension.Requests);
            Assert.Equal("/healthz", health.Path);
            Assert.Equal(taskKey, health.Key);
            var before = pi.Commands().Length;

            var result = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("must not be queued", DeliveryMode.Immediate, "operator"),
                CancellationToken.None);

            Assert.Equal(DeliveryStatus.Rejected, result.Status);
            Assert.Equal(RuntimeErrorCodes.UnsupportedDeliveryMode, result.ErrorCode);
            Assert.Equal(before, pi.Commands().Length);
            Assert.DoesNotContain(extension.Requests, request => request.Path == "/steer");
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Immediate_WhenTheExtensionPackageIsMissing_IsQueueOnlyEvenIfAListenerAnswers()
    {
        // Over the bridge the package lives in the agent container, so this host cannot see whether it is missing. It
        // resolves the channel and passes `-e`; a package that is genuinely absent there makes Pi refuse the start
        // rather than leaving the session silently queue-only (ADR-0045), which the "does not consume the key file" case
        // covers. Asserting absence from the Supervisor's filesystem would be the bug, not the property.
        if (UsesBridgeTransport)
        {
            return;
        }

        var key = SteerKey.Create();
        using var extension = new FakeSteerExtension(key);
        using var pi = new FakePiExecutable(new FakePiBehaviour { ConsumeSteerKeyFile = true });
        var options = Options(pi);
        options.Steering.Enabled = true;
        options.Steering.Endpoint = extension.BaseUri.ToString();
        options.Steering.ExtensionPath = Path.Combine(Path.GetTempPath(), $"forge-fleet-missing-{Guid.NewGuid():N}");
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace, steerKey: key), CancellationToken.None);

        try
        {
            // A listener that answers health must not make a missing package look steerable. No key file is written,
            // no -e or channel environment is exported, and the endpoint sees nothing. SPEC §16.3, ADR-0043.
            Assert.False(session.Capabilities.SupportsImmediateSteering);
            Assert.Empty(extension.Requests);
            Assert.DoesNotContain("-e", pi.Arguments());
            Assert.DoesNotContain("FORGEFLEET_STEER_PORT=", pi.Environment(), StringComparison.Ordinal);
            Assert.DoesNotContain("FORGEFLEET_STEER_KEY_FILE=", pi.Environment(), StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(pi.AgentDirectory(), "steer-key")));
            var before = pi.Commands().Length;

            var result = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("must not leave the adapter", DeliveryMode.Immediate, "operator"),
                CancellationToken.None);

            Assert.Equal(DeliveryStatus.Rejected, result.Status);
            Assert.Equal(RuntimeErrorCodes.UnsupportedDeliveryMode, result.ErrorCode);
            Assert.Equal(before, pi.Commands().Length);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Immediate_WhenTheExtensionDoesNotConsumeTheKeyFile_LeavesTheSessionQueueOnly_AndDoesNotProbe()
    {
        var key = SteerKey.Create();
        using var extension = new FakeSteerExtension(key);
        using var package = new FakeExtensionPackage();
        using var pi = new FakePiExecutable();
        var options = Options(pi);
        options.Steering.Enabled = true;
        options.Steering.Endpoint = extension.BaseUri.ToString();
        options.Steering.ExtensionPath = package.Path;
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace, steerKey: key), CancellationToken.None);

        try
        {
            // Pi exposes the key-file path only when a channel was configured. If no extension consumed the file, a
            // tool could read it and answer health. The adapter deletes it before the prompt and never probes.
            Assert.False(session.Capabilities.SupportsImmediateSteering);
            Assert.Empty(extension.Requests);
            Assert.False(File.Exists(Path.Combine(pi.AgentDirectory(), "steer-key")));
            var before = pi.Commands().Length;

            var result = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("must not leave the adapter", DeliveryMode.Immediate, "operator"),
                CancellationToken.None);

            Assert.Equal(DeliveryStatus.Rejected, result.Status);
            Assert.Equal(before, pi.Commands().Length);
            Assert.Empty(extension.Requests);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Immediate_WithAWrongDeliveredSteerKey_IsRefusedBeforeTheExtensionReceivesARequest()
    {
        var key = SteerKey.Create();
        using var extension = new FakeSteerExtension(key);
        using var package = new FakeExtensionPackage();
        using var pi = new FakePiExecutable(new FakePiBehaviour { ConsumeSteerKeyFile = true });
        var options = Options(pi);
        options.Steering.Enabled = true;
        options.Steering.Endpoint = extension.BaseUri.ToString();
        options.Steering.ExtensionPath = package.Path;
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace, steerKey: key), CancellationToken.None);

        try
        {
            Assert.True(session.Capabilities.SupportsImmediateSteering);
            extension.ClearRequests();
            var before = pi.Commands().Length;

            var result = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("must not leave the adapter", DeliveryMode.Immediate, "operator", SteerKey.Create()),
                CancellationToken.None);

            Assert.Equal(DeliveryStatus.Rejected, result.Status);
            Assert.Equal(RuntimeErrorCodes.SteerKeyRejected, result.ErrorCode);
            Assert.Empty(extension.Requests);
            Assert.Equal(before, pi.Commands().Length);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Immediate_WithAMissingDeliveredSteerKey_IsRefusedBeforeTheExtensionReceivesARequest()
    {
        var key = SteerKey.Create();
        using var extension = new FakeSteerExtension(key);
        using var package = new FakeExtensionPackage();
        using var pi = new FakePiExecutable(new FakePiBehaviour { ConsumeSteerKeyFile = true });
        var options = Options(pi);
        options.Steering.Enabled = true;
        options.Steering.Endpoint = extension.BaseUri.ToString();
        options.Steering.ExtensionPath = package.Path;
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace, steerKey: key), CancellationToken.None);

        try
        {
            Assert.True(session.Capabilities.SupportsImmediateSteering);
            extension.ClearRequests();
            var before = pi.Commands().Length;

            var result = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("must not leave the adapter", DeliveryMode.Immediate, "operator"),
                CancellationToken.None);

            Assert.Equal(DeliveryStatus.Rejected, result.Status);
            Assert.Equal(RuntimeErrorCodes.SteerKeyRejected, result.ErrorCode);
            Assert.Empty(extension.Requests);
            Assert.Equal(before, pi.Commands().Length);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Immediate_WithAMissingSteerKey_LeavesTheSessionQueueOnly_AndRefusesWithoutARequest()
    {
        var key = SteerKey.Create();
        using var extension = new FakeSteerExtension(key);
        using var package = new FakeExtensionPackage();
        using var pi = new FakePiExecutable(new FakePiBehaviour { ConsumeSteerKeyFile = true });
        var options = Options(pi);
        options.Steering.Enabled = true;
        options.Steering.Endpoint = extension.BaseUri.ToString();
        options.Steering.ExtensionPath = package.Path;
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace, steerKey: null), CancellationToken.None);

        try
        {
            Assert.False(session.Capabilities.SupportsImmediateSteering);
            var before = pi.Commands().Length;
            var result = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("must not leave the adapter", DeliveryMode.Immediate, "operator"),
                CancellationToken.None);

            Assert.Equal(DeliveryStatus.Rejected, result.Status);
            Assert.Equal(before, pi.Commands().Length);
            Assert.Empty(extension.Requests);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Abort_SendsAbort_AndNeverClaimsTheProviderStoppedBilling()
    {
        using var pi = new FakePiExecutable();
        var runtime = CreateRuntime(Options(pi));
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None);

        try
        {
            var abort = await runtime.AbortTurnAsync(session.SessionId, CancellationToken.None);

            Assert.True(abort.TurnStopped);
            Assert.Contains("may still be billing", abort.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("abort", pi.CommandTypes());
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task Stop_RemovesTheTokenBearingDirectory_AndKillsTheProcessTree()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { SpawnGrandchild = true });
        var runtime = CreateRuntime(Options(pi));
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None);
        var agentDirectory = pi.AgentDirectory();
        var grandchild = pi.GrandchildProcessId();

        Assert.True(Directory.Exists(agentDirectory));
        Assert.True(IsProcessAlive(grandchild));

        await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);

        Assert.False(Directory.Exists(agentDirectory));
        Assert.True(await WaitForProcessToDisappear(grandchild), "The Pi process tree was not killed.");
    }

    [Fact]
    public async Task GetStatus_ReportsFinishedInsteadOfThrowing_AfterPiExits()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { ExitAfterGetState = true });
        var runtime = CreateRuntime(Options(pi));
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace, instruction: string.Empty), CancellationToken.None);

        RuntimeStatus? status = null;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            status = await runtime.GetStatusAsync(session.SessionId, CancellationToken.None);
            if (status.State == AgentRunState.Finished)
            {
                break;
            }

            await Task.Delay(50, CancellationToken.None);
        }

        Assert.NotNull(status);
        Assert.Equal(AgentRunState.Finished, status.State);
        Assert.True(status.SessionKnown);
        Assert.True(
            await WaitForDirectoryToDisappear(pi.AgentDirectory()),
            "A PI exit left the token-bearing directory behind.");
    }

    [Fact]
    public async Task WaitForExit_ReportsTheProcessResult_SoTheSupervisorCanMapZeroToCompleted()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { ExitAfterGetState = true, ExitCode = 0 });
        var runtime = CreateRuntime(Options(pi));
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None);

        // The scripted Pi exits after its second get_state; the start handshake already made the first call.
        await runtime.GetStatusAsync(session.SessionId, CancellationToken.None);
        var exit = await runtime.WaitForExitAsync(session.SessionId, CancellationToken.None);

        Assert.Equal(0, exit.ExitCode);
    }

    [Fact]
    public async Task WaitForExit_PreservesANonZeroExit_SoTheSupervisorReportsFailed()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { ExitAfterGetState = true, ExitCode = 7 });
        var runtime = CreateRuntime(Options(pi));
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None);

        // The scripted Pi exits after its second get_state; the start handshake already made the first call.
        await runtime.GetStatusAsync(session.SessionId, CancellationToken.None);
        var exit = await runtime.WaitForExitAsync(session.SessionId, CancellationToken.None);

        // A non-zero result must reach the Supervisor intact; mapping it to Completed would make a crashed adapter
        // look like finished work. SPEC §11.2, §11.4.
        Assert.Equal(7, exit.ExitCode);
    }

    [Fact]
    public async Task GetStatus_DistinguishesAnUnknownSessionFromAFinishedOne()
    {
        using var pi = new FakePiExecutable();
        var runtime = CreateRuntime(Options(pi));

        var status = await runtime.GetStatusAsync("pi-never-started", CancellationToken.None);

        Assert.Equal(AgentRunState.Finished, status.State);
        Assert.False(status.SessionKnown);
        Assert.Contains("never existed", status.Detail, StringComparison.Ordinal);
        Assert.False(pi.Started);
    }

    [Fact]
    public async Task Stop_ClosesStdinAndLetsPiExitGracefullyBeforeKillingIt()
    {
        using var pi = new FakePiExecutable();
        var options = Options(pi);
        // This test is about behaviour, not timing: the 150 ms used by the kill-path test is a coin-flip on a
        // loaded runner for a child that has to notice EOF, write a marker, and exit.
        options.ShutdownGrace = TimeSpan.FromSeconds(5);
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None);

        await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);

        Assert.True(pi.ExitedGracefully(), "The adapter had to kill a Pi that would have exited on stdin close.");
        Assert.False(Directory.Exists(pi.AgentDirectory()));
    }

    [Fact]
    public async Task ARecordOverTheConfiguredBound_IsDropped_AndTheSessionStaysLive()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { OversizedOnSteer = true });
        var options = Options(pi);
        options.MaxRecordBytes = 1024;
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None);

        try
        {
            var steer = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("continue", DeliveryMode.Enqueue, "operator"),
                CancellationToken.None);

            Assert.Equal(DeliveryStatus.Applied, steer.Status);
            var status = await runtime.GetStatusAsync(session.SessionId, CancellationToken.None);
            Assert.Equal(AgentRunState.Running, status.State);
            Assert.True(status.SessionKnown);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task ADeadStdoutPump_EndsTheSessionAsFinished_AndKillsTheProcessTree()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { SpawnGrandchild = true, CloseStdoutOnPrompt = true });
        var options = Options(pi);
        // The child stops reading stdin before it closes stdout, so a status probe can race the pump failure. A short
        // command timeout keeps that probe from waiting for the whole default budget while the reap is in progress.
        options.CommandTimeout = TimeSpan.FromMilliseconds(100);
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None);
        var grandchild = pi.GrandchildProcessId();

        var status = await WaitForFinishedAsync(runtime, session.SessionId);

        Assert.Equal(AgentRunState.Finished, status.State);
        Assert.True(status.SessionKnown);
        Assert.True(
            await WaitForProcessToDisappear(grandchild),
            "A dead stdout pump left the process tree running.");
        Assert.True(
            await WaitForDirectoryToDisappear(pi.AgentDirectory()),
            "A dead stdout pump left the token-bearing directory behind.");
    }

    [Fact]
    public async Task AMalformedRecord_IsDropped_AndTheSessionStaysLive()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { SpawnGrandchild = true, MalformedOnSteer = true });
        var options = Options(pi);
        options.CommandTimeout = TimeSpan.FromMilliseconds(250);
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None);
        var grandchild = pi.GrandchildProcessId();

        try
        {
            var steer = await runtime.SteerAsync(
                session.SessionId,
                new AgentInstruction("break one record", DeliveryMode.Enqueue, "operator"),
                CancellationToken.None);

            // The malformed line replaced this command's reply, so the pending request times out with the honest
            // indeterminate result. The important part is that the stream and process are still alive.
            Assert.Equal(DeliveryStatus.Failed, steer.Status);
            Assert.Contains("may still be applied", steer.Detail, StringComparison.Ordinal);

            var status = await runtime.GetStatusAsync(session.SessionId, CancellationToken.None);
            Assert.Equal(AgentRunState.Running, status.State);
            Assert.True(status.SessionKnown);
            Assert.True(IsProcessAlive(grandchild), "A malformed record killed the process tree.");
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }

        Assert.True(
            await WaitForProcessToDisappear(grandchild),
            "Stopping a session that survived a malformed record left the process tree running.");
        Assert.True(
            await WaitForDirectoryToDisappear(pi.AgentDirectory()),
            "Stopping a session that survived a malformed record left the token-bearing directory behind.");
    }

    [Fact]
    public async Task Events_AfterTheSessionExits_ReturnTheBufferedTail()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { ExitAfterGetState = true });
        var runtime = CreateRuntime(Options(pi));
        var session = await runtime.StartAsync(
            AgentTaskFor(pi.Workspace, instruction: "do the work"),
            CancellationToken.None);

        await WaitForFinishedAsync(runtime, session.SessionId);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var types = new List<string>();
        await foreach (var runtimeEvent in runtime.EventsAsync(session.SessionId, cancellation.Token))
        {
            types.Add(runtimeEvent.Type);
        }

        Assert.Contains("agent_start", types);
    }

    [Fact]
    public async Task Events_AfterAnExplicitStop_KeepOnlyTheBoundedRetainedTail()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { EventBurstOnPrompt = 300 });
        var runtime = CreateRuntime(Options(pi));
        var session = await runtime.StartAsync(
            AgentTaskFor(pi.Workspace, instruction: "do the work"),
            CancellationToken.None);

        // Drain the live relay until all 301 events have been observed, so the tail is known to have seen every one.
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var observed = 0;
        await foreach (var _ in runtime.EventsAsync(session.SessionId, cancellation.Token))
        {
            if (++observed == 301)
            {
                break;
            }
        }

        Assert.Equal(301, observed);
        await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);

        var types = new List<string>();
        await foreach (var runtimeEvent in runtime.EventsAsync(session.SessionId, cancellation.Token))
        {
            types.Add(runtimeEvent.Type);
        }

        // 301 events were written, but the finished session keeps only the last 256. This is the bound that stops
        // 64 finished sessions from retaining a full relay each for the life of the process.
        Assert.Equal(256, types.Count);
        Assert.All(types, type => Assert.Equal("agent_start", type));
    }

    [Fact]
    public async Task Events_AfterAnExplicitStop_ReturnTheBufferedTail()
    {
        using var pi = new FakePiExecutable();
        var runtime = CreateRuntime(Options(pi));
        var session = await runtime.StartAsync(
            AgentTaskFor(pi.Workspace, instruction: "do the work"),
            CancellationToken.None);

        await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var types = new List<string>();
        await foreach (var runtimeEvent in runtime.EventsAsync(session.SessionId, cancellation.Token))
        {
            types.Add(runtimeEvent.Type);
        }

        Assert.Contains("agent_start", types);
        var status = await runtime.GetStatusAsync(session.SessionId, CancellationToken.None);
        Assert.Equal(AgentRunState.Finished, status.State);
        Assert.True(status.SessionKnown);
    }

    [Fact]
    public async Task Events_AreRelayedAsAgentSourcedPiEvents()
    {
        using var pi = new FakePiExecutable();
        var runtime = CreateRuntime(Options(pi));
        var session = await runtime.StartAsync(AgentTaskFor(pi.Workspace, instruction: "do the work"), CancellationToken.None);

        try
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var events = runtime.EventsAsync(session.SessionId, cancellation.Token)
                .GetAsyncEnumerator(cancellation.Token);

            Assert.True(await events.MoveNextAsync());
            Assert.Equal(RuntimeEventSource.Agent, events.Current.Source);
            Assert.Equal("agent_start", events.Current.Type);
            Assert.Contains("agent_start", events.Current.Payload, StringComparison.Ordinal);
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
        }
    }

    [Fact]
    public async Task AStartTimeout_LeavesNoProcessOrAgentDirectoryBehind()
    {
        using var pi = new FakePiExecutable(new FakePiBehaviour { HangGetState = true });
        var options = Options(pi);
        options.StartTimeout = TimeSpan.FromMilliseconds(250);
        var runtime = CreateRuntime(options);

        var exception = await Assert.ThrowsAsync<PiRpcStartException>(() =>
            runtime.StartAsync(AgentTaskFor(pi.Workspace), CancellationToken.None));

        Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, exception.ErrorCode);
        Assert.True(pi.Started);
        Assert.False(Directory.Exists(pi.AgentDirectory()));
    }

    [Fact]
    public void Capabilities_AdvertiseQueueingButNotImmediateSteeringOrSessionResume()
    {
        using var pi = new FakePiExecutable();
        var runtime = CreateRuntime(Options(pi));

        Assert.True(runtime.Capabilities.SupportsQueueing);
        Assert.True(runtime.Capabilities.SupportsAbortTurn);
        Assert.True(runtime.Capabilities.SupportsStructuredEvents);
        Assert.False(runtime.Capabilities.SupportsImmediateSteering);
        Assert.False(runtime.Capabilities.SupportsSessionResume);
        Assert.False(runtime.Capabilities.SupportsSafePause);
    }

    [RealPiFact]
    public async Task RealPi_CompletesAPromptThroughTheGateway_WhenTheOptInIsSet()
    {
        var executable = Environment.GetEnvironmentVariable("FORGEFLEET_PI_EXECUTABLE") ?? "pi";
        var gateway = RequiredEnvironment("FORGEFLEET_PI_GATEWAY_BASE_URL");
        var model = RequiredEnvironment("FORGEFLEET_PI_MODEL");
        var attemptToken = RequiredEnvironment("FORGEFLEET_PI_ATTEMPT_TOKEN");
        var provider = Environment.GetEnvironmentVariable("FORGEFLEET_PI_PROVIDER") ?? "forge-fleet";
        var workspace = Path.Combine(Path.GetTempPath(), $"forge-fleet-real-pi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);

        var options = new SupervisorRuntimeOptions
        {
            Adapter = SupervisorRuntimeOptions.PiAdapter,
            Executable = executable,
            WorkspacePath = workspace,
            GatewayBaseUrl = gateway,
            Provider = provider,
            Model = model,
            StartTimeout = TimeSpan.FromMinutes(2),
            ShutdownGrace = TimeSpan.FromSeconds(10),
        };
        var runtime = CreateRuntime(options);
        var session = await runtime.StartAsync(new AgentTask
        {
            RunId = 1,
            TaskId = 2,
            AttemptId = "real-attempt",
            RequirementsRevision = 3,
            RepositoryUrl = "https://github.com/forge-fleet/forge-fleet.git",
            Branch = "task/94",
            Instruction = "Do not use any tools. Reply with exactly the word OK and nothing else.",
            AttemptToken = attemptToken,
            WorkspacePath = workspace,
        }, CancellationToken.None);

        var sawEnd = false;
        var assistantText = string.Empty;
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await foreach (var runtimeEvent in runtime.EventsAsync(session.SessionId, wait.Token))
            {
                if (runtimeEvent.Type == "agent_end")
                {
                    assistantText = AssistantText(runtimeEvent.Payload ?? string.Empty);
                    sawEnd = true;
                    break;
                }
            }
        }
        finally
        {
            await runtime.StopSessionAsync(session.SessionId, CancellationToken.None);
            try
            {
                Directory.Delete(workspace, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Best-effort opt-in test cleanup.
            }
        }

        Assert.True(sawEnd, "Pi did not finish a turn through the Gateway.");
        Assert.Contains("OK", assistantText, StringComparison.Ordinal);
    }

    private static string AssistantText(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        if (!document.RootElement.TryGetProperty("messages", out var messages)
            || messages.ValueKind != JsonValueKind.Array)
        {
            return string.Empty;
        }

        var texts = new List<string>();
        foreach (var message in messages.EnumerateArray())
        {
            if (message.ValueKind != JsonValueKind.Object
                || !message.TryGetProperty("role", out var role)
                || role.GetString() != "assistant"
                || !message.TryGetProperty("content", out var content)
                || content.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object
                    && part.TryGetProperty("type", out var type)
                    && type.GetString() == "text"
                    && part.TryGetProperty("text", out var text)
                    && text.ValueKind == JsonValueKind.String)
                {
                    texts.Add(text.GetString()!);
                }
            }
        }

        return string.Join('\n', texts);
    }

    // The child reports the kernel's view of its cwd. On macOS that is /private/var/... while GetTempPath returns
    // /var/...; the same directory, reached through a symlink. Compare resolved paths so the assertion means "the child
    // ran in this directory" rather than "the OS spells the path the way the test does".
    private static string RealPath(string path)
    {
        // Resolve every component, not just the last: on macOS /var is a symlink and the kernel reports the child's cwd
        // as /private/var/..., while GetTempPath answers /var/....
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? string.Empty;
        var current = root;
        foreach (var segment in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, segment);
            var info = new DirectoryInfo(next);
            var target = info.Exists ? info.ResolveLinkTarget(returnFinalTarget: true) : null;
            current = target?.FullName ?? next;
        }

        return current;
    }

    private static string RequiredEnvironment(string name) =>
        Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException(
            $"{name} is required when FORGEFLEET_REAL_PI=1; this opt-in test never guesses a credential.");

    private static PiRpcAgentRuntime CreateRuntime(SupervisorRuntimeOptions options) =>
        new(options, NullLogger<PiRpcAgentRuntime>.Instance);

    private SupervisorRuntimeOptions Options(FakePiExecutable pi)
    {
        var options = new SupervisorRuntimeOptions
        {
            Adapter = SupervisorRuntimeOptions.PiAdapter,
            Executable = pi.ExecutablePath,
            WorkspacePath = pi.Workspace,
            GatewayBaseUrl = GatewayBaseUrl,
            Provider = "forge-fleet",
            Model = Model,
            StartTimeout = TimeSpan.FromSeconds(5),
            ShutdownGrace = TimeSpan.FromMilliseconds(150),
        };

        ConfigureTransport(options);
        return options;
    }

    private static AgentTask AgentTaskFor(
        string? workspace,
        string instruction = "do the work",
        string? token = AttemptToken,
        string? steerKey = null) => new()
        {
            RunId = 1,
            TaskId = 2,
            AttemptId = "attempt-1",
            RequirementsRevision = 3,
            RepositoryUrl = "https://github.com/forge-fleet/forge-fleet.git",
            Branch = "task/94",
            Instruction = instruction,
            AttemptToken = token,
            SteerKey = steerKey,
            WorkspacePath = workspace,
        };

    // Portable, so the process-tree assertions mean the same thing on Linux and on a developer's macOS: /proc does not
    // exist there and the old check reported every process as dead.
    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<RuntimeStatus> WaitForFinishedAsync(PiRpcAgentRuntime runtime, string sessionId)
    {
        RuntimeStatus? status = null;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            status = await runtime.GetStatusAsync(sessionId, CancellationToken.None);
            if (status.State == AgentRunState.Finished && status.SessionKnown)
            {
                return status;
            }

            await Task.Delay(50, CancellationToken.None);
        }

        Assert.NotNull(status);
        return status;
    }

    private static async Task<bool> WaitForDirectoryToDisappear(string path)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (!Directory.Exists(path))
            {
                return true;
            }

            await Task.Delay(50, CancellationToken.None);
        }

        return false;
    }

    private static async Task<bool> WaitForProcessToDisappear(int processId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (!IsProcessAlive(processId))
            {
                return true;
            }

            await Task.Delay(50, CancellationToken.None);
        }

        return false;
    }
}

/// <summary>
/// Skips the real-Pi test unless the operator opts in. The flag is checked at discovery, so a normal test run neither
/// needs a Gateway nor pretends the adapter was exercised against a model. SPEC §16.7.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RealPiFactAttribute : FactAttribute
{
    public RealPiFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FORGEFLEET_REAL_PI")))
        {
            Skip = "Set FORGEFLEET_REAL_PI=1 plus FORGEFLEET_PI_GATEWAY_BASE_URL, FORGEFLEET_PI_MODEL, and FORGEFLEET_PI_ATTEMPT_TOKEN to run against a real Pi and Gateway.";
        }
    }
}
