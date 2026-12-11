using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>A scripted finish report, so the loop's reaction to the adapter's result can be asserted without a Control Plane.</summary>
public sealed class FakeRunFinishClient : IRunFinishClient
{
    public List<(WorkerLease Lease, AgentRunOutcome Outcome)> Reported { get; } = [];

    public RunFinishOutcome Outcome { get; set; } = RunFinishOutcome.Accepted;

    public Task<RunFinishOutcome> ReportFinishedAsync(
        WorkerLease lease,
        AgentRunOutcome outcome,
        CancellationToken cancellationToken)
    {
        Reported.Add((lease, outcome));
        return Task.FromResult(Outcome);
    }
}
