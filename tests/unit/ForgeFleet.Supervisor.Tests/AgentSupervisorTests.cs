using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;
using ForgeFleet.Supervisor;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// The Supervisor's command handling: a mode the adapter does not advertise is refused with an explicit capability
/// error, an applied instruction is reported <c>Applied</c>, and a refusal is reported <c>Failed</c> with a code. The
/// distinction is what keeps the reported status honest rather than a constant. SPEC §12.3, §16.3, LC-02.
/// </summary>
public sealed class AgentSupervisorTests
{
    private static (AgentSupervisor Supervisor, FakeAgentRuntime Runtime) Create()
    {
        var runtime = new FakeAgentRuntime();
        return (new AgentSupervisor(runtime, NullLogger<AgentSupervisor>.Instance), runtime);
    }

    private static RuntimeCommand Steer(DeliveryMode mode) => new()
    {
        CommandId = 1,
        RunId = 1,
        Type = AgentCommandType.Steer,
        Mode = mode,
        Message = "Use PostgreSQL.",
    };

    private static AgentRunAssignment Assignment() => new()
    {
        RunId = 1,
        TaskId = 1,
        AttemptId = "attempt-1",
        LeaseEpoch = 1,
        RequirementsRevision = 7,
        RepositoryUrl = "https://github.com/acme/repo.git",
        Branch = "feature/issue-72",
        Instruction = "Bind the run to the task revision.",
    };

    [Fact]
    public async Task Start_ConfirmsTheRunStarted_AndReportsAccepted()
    {
        var (supervisor, _) = Create();

        var report = await supervisor.StartAsync(Assignment(), CancellationToken.None);

        Assert.True(report.Started);
        Assert.Null(report.ErrorCode);
    }

    [Fact]
    public async Task Start_PassesTheRunsRevisionAndSnapshotToTheAdapter_Unchanged()
    {
        var (supervisor, runtime) = Create();
        var assignment = Assignment();

        await supervisor.StartAsync(assignment, CancellationToken.None);

        // SPEC §16.6: the adapter starts the work the control plane accepted, not a task it re-reads. The
        // revision, repository, branch, and instruction are the run's snapshot and must arrive verbatim.
        var started = Assert.Single(runtime.StartedTasks);
        Assert.Equal(assignment.TaskId, started.TaskId);
        Assert.Equal(assignment.RequirementsRevision, started.RequirementsRevision);
        Assert.Equal(assignment.RepositoryUrl, started.RepositoryUrl);
        Assert.Equal(assignment.Branch, started.Branch);
        Assert.Equal(assignment.Instruction, started.Instruction);
    }

    [Fact]
    public async Task TheAttemptToken_ReachesTheAdapter_AsTheAttemptScopedCredential_NotTheProviderKey()
    {
        var (supervisor, runtime) = Create();
        await supervisor.StartAsync(
            Assignment() with { AttemptToken = "attempt-token-123" },
            CancellationToken.None);

        // LLM-01: the adapter gets the opaque attempt-scoped token the lease carried, so it can present it to the
        // Gateway; the provider key never reaches here. SPEC §16.1, LLM-01.
        var started = Assert.Single(runtime.StartedTasks);
        Assert.Equal("attempt-token-123", started.AttemptToken);
    }

    [Fact]
    public async Task TheSteerKey_ReachesTheAdapter_AsTheExtensionChannelCredential()
    {
        var (supervisor, runtime) = Create();
        await supervisor.StartAsync(
            Assignment() with { SteerKey = "steer-key-123" },
            CancellationToken.None);

        // The key authenticates the adapter to the extension channel and never stands in for the provider key. The
        // Supervisor also presents it on each delivery, which is what lets the adapter refuse a mismatch before any
        // request. SPEC §16.3, ADR-0043.
        var started = Assert.Single(runtime.StartedTasks);
        Assert.Equal("steer-key-123", started.SteerKey);

        await supervisor.DispatchAsync(1, Steer(DeliveryMode.Enqueue), CancellationToken.None);
        Assert.Equal("steer-key-123", Assert.Single(runtime.QueuedInstructions()).SteerKey);
    }

    [Fact]
    public async Task Stop_EndsTheAdapterSession_SoNoOrphanSessionRemains()
    {
        var (supervisor, runtime) = Create();
        await supervisor.StartAsync(Assignment(), CancellationToken.None);
        Assert.True(runtime.HasSession("fake-session-1"));

        await supervisor.StopAsync(1, CancellationToken.None);

        // The stop path reaches the adapter, not only the Supervisor's dictionary. SPEC §16.7.
        Assert.False(runtime.HasSession("fake-session-1"));
    }

    [Fact]
    public async Task AnUnsupportedDeliveryMode_IsRefused_WithTheCapabilityError_AndNothingIsQueued()
    {
        var (supervisor, runtime) = Create();
        await supervisor.StartAsync(Assignment(), CancellationToken.None);

        var application = await supervisor.DispatchAsync(1, Steer(DeliveryMode.Immediate), CancellationToken.None);

        Assert.Equal(CommandApplicationOutcome.Refused, application.Outcome);
        Assert.Equal(RuntimeErrorCodes.UnsupportedDeliveryMode, application.ErrorCode);
        Assert.True(application.IsPermanentRefusal);
        Assert.Empty(runtime.QueuedInstructions());
    }

    [Fact]
    public async Task ASupportedSteer_IsApplied()
    {
        var (supervisor, runtime) = Create();
        await supervisor.StartAsync(Assignment(), CancellationToken.None);

        var application = await supervisor.DispatchAsync(1, Steer(DeliveryMode.Enqueue), CancellationToken.None);

        Assert.Equal(CommandApplicationOutcome.Applied, application.Outcome);
        Assert.Single(runtime.QueuedInstructions());
    }

    [Fact]
    public async Task ACommandForARunWithNoSession_IsRefused_RatherThanStartingOneImplicitly()
    {
        var (supervisor, _) = Create();

        var application = await supervisor.DispatchAsync(1209, Steer(DeliveryMode.Enqueue), CancellationToken.None);

        Assert.Equal(CommandApplicationOutcome.Refused, application.Outcome);
        Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, application.ErrorCode);
    }

    [Theory]
    [InlineData(AgentCommandType.Pause)]
    [InlineData(AgentCommandType.Resume)]
    [InlineData(AgentCommandType.Checkpoint)]
    [InlineData(AgentCommandType.Finalize)]
    [InlineData(AgentCommandType.Cancel)]
    public async Task ACommandTheSupervisorDoesNotApply_IsRefusedWithAnErrorCode_NotSilentlyApplied(
        AgentCommandType type)
    {
        var (supervisor, _) = Create();
        await supervisor.StartAsync(Assignment(), CancellationToken.None);

        var command = new RuntimeCommand
        {
            CommandId = 2,
            RunId = 1,
            Type = type,
            Mode = DeliveryMode.Enqueue,
        };

        var application = await supervisor.DispatchAsync(1, command, CancellationToken.None);

        // Applied means the adapter confirmed applying the instruction. A command with no adapter path is Failed with
        // a code, never reported as applied on a guess. SPEC §16.3.
        Assert.Equal(CommandApplicationOutcome.Refused, application.Outcome);
        Assert.Equal(RuntimeErrorCodes.UnsupportedCommand, application.ErrorCode);
        Assert.True(application.IsPermanentRefusal);
    }

    [Fact]
    public async Task RequestStatus_ForASessionTheAdapterNoLongerKnows_IsRefusedRatherThanApplied()
    {
        var (supervisor, runtime) = Create();
        await supervisor.StartAsync(Assignment(), CancellationToken.None);
        runtime.ExpireSession("fake-session-1");

        var status = new RuntimeCommand
        {
            CommandId = 5,
            RunId = 1,
            Type = AgentCommandType.RequestStatus,
            Mode = DeliveryMode.Enqueue,
        };

        var application = await supervisor.DispatchAsync(1, status, CancellationToken.None);

        Assert.Equal(CommandApplicationOutcome.Refused, application.Outcome);
        Assert.Equal(RuntimeErrorCodes.AdapterUnavailable, application.ErrorCode);
    }

    [Fact]
    public async Task RequestStatus_IsApplied_BecauseTheAdapterAnswered()
    {
        var (supervisor, _) = Create();
        await supervisor.StartAsync(Assignment(), CancellationToken.None);

        var status = new RuntimeCommand
        {
            CommandId = 3,
            RunId = 1,
            Type = AgentCommandType.RequestStatus,
            Mode = DeliveryMode.Enqueue,
        };

        var application = await supervisor.DispatchAsync(1, status, CancellationToken.None);

        Assert.Equal(CommandApplicationOutcome.Applied, application.Outcome);
    }
}
