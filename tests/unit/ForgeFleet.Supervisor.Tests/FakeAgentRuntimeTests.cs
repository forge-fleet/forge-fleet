using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;
using ForgeFleet.Supervisor;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>
/// The fake adapter's own contract: an unsupported mode is an explicit capability error and never reaches the queue,
/// and an abort never claims the provider stopped billing. These are the properties the Supervisor is built on, so
/// they are proven at the adapter before they are proven through the loop. SPEC §16.3, §16.7, LLM-04, LC-02.
/// </summary>
public sealed class FakeAgentRuntimeTests
{
    private static async Task<(FakeAgentRuntime Runtime, string SessionId)> StartedAsync()
    {
        var runtime = new FakeAgentRuntime();
        var session = await runtime.StartAsync(Task(), CancellationToken.None);
        return (runtime, session.SessionId);
    }

    private static AgentTask Task() => new()
    {
        RunId = 1,
        TaskId = 1,
        AttemptId = "attempt-1",
        RequirementsRevision = 1,
        RepositoryUrl = "https://github.com/acme/repo.git",
        Branch = "main",
        Instruction = "do the work",
    };

    [Fact]
    public void TheFakeAdvertisesQueueing_ButNotImmediateSteering()
    {
        // Immediate is deliberately off so the LC-02 refusal is a real one rather than a mode the fake quietly handles.
        var capabilities = new FakeAgentRuntime().Capabilities;

        Assert.True(capabilities.Supports(DeliveryMode.Enqueue));
        Assert.False(capabilities.Supports(DeliveryMode.Immediate));
    }

    [Fact]
    public async Task AnUnsupportedMode_IsRejected_WithTheCapabilityError_AndTheQueueStaysEmpty()
    {
        var (runtime, sessionId) = await StartedAsync();

        var result = await runtime.SteerAsync(
            sessionId,
            new AgentInstruction("Use PostgreSQL.", DeliveryMode.Immediate, "actor-1"),
            CancellationToken.None);

        Assert.Equal(DeliveryStatus.Rejected, result.Status);
        Assert.Equal(RuntimeErrorCodes.UnsupportedDeliveryMode, result.ErrorCode);

        // No silent Immediate -> Enqueue downgrade: the instruction never entered the queue the adapter applies from.
        Assert.Empty(runtime.QueuedInstructions());
    }

    [Fact]
    public async Task ASupportedMode_IsApplied_AndQueued()
    {
        var (runtime, sessionId) = await StartedAsync();

        var result = await runtime.SteerAsync(
            sessionId,
            new AgentInstruction("Use PostgreSQL.", DeliveryMode.Enqueue, "actor-1"),
            CancellationToken.None);

        Assert.Equal(DeliveryStatus.Applied, result.Status);
        var instruction = Assert.Single(runtime.QueuedInstructions());
        Assert.Equal(DeliveryMode.Enqueue, instruction.Mode);
    }

    [Fact]
    public async Task Abort_ReportsTheTurnStopped_ButNeverThatTheProviderStoppedBilling()
    {
        var (runtime, sessionId) = await StartedAsync();

        var abort = await runtime.AbortTurnAsync(sessionId, CancellationToken.None);

        Assert.True(abort.TurnStopped);
        // LLM-04: revoking a token or dropping a stream does not stop inference already begun, so the result must
        // not read as "spend has ended".
        Assert.True(RuntimeAbort.ProviderMayStillBeBilling);
        Assert.Single(runtime.Aborts);
    }

    [Fact]
    public async Task ASupervisorEvent_IsLabelledSupervisor_AndNeverAgent()
    {
        var (runtime, sessionId) = await StartedAsync();

        var first = await FirstEventAsync(runtime, sessionId);

        // A session the Supervisor itself started is the Supervisor's observation; labelling it Agent would let an
        // observation be mistaken for a claim. SPEC §11.4, §16.11.
        Assert.Equal(RuntimeEventSource.Supervisor, first.Source);
        Assert.NotEqual(RuntimeEventSource.Agent, first.Source);
    }

    [Fact]
    public async Task AnAgentSourcedEvent_IsLabelledAgent_AndNotSupervisor()
    {
        var (runtime, sessionId) = await StartedAsync();

        // The adapter reports progress; that is the agent's claim, not the Supervisor's observation, and a consumer
        // must be able to tell the two apart. SPEC §11.4, §16.11.
        runtime.EmitAgentEvent(sessionId, "ProgressReported", "halfway");

        await using var events = runtime.EventsAsync(sessionId, CancellationToken.None).GetAsyncEnumerator();

        // Skip the session-start event the Supervisor wrote, then read the agent's.
        Assert.True(await events.MoveNextAsync());
        Assert.True(await events.MoveNextAsync());

        Assert.Equal(RuntimeEventSource.Agent, events.Current.Source);
        Assert.NotEqual(RuntimeEventSource.Supervisor, events.Current.Source);
    }

    private static async Task<RuntimeEvent> FirstEventAsync(FakeAgentRuntime runtime, string sessionId)
    {
        await using var events = runtime.EventsAsync(sessionId, CancellationToken.None).GetAsyncEnumerator();

        // Exactly one read: the session event was written when the session started, so a second event would mean
        // the fake emitted something the test did not ask for.
        Assert.True(await events.MoveNextAsync());
        return events.Current;
    }
}
