using ForgeFleet.ControlPlaneClients;

namespace ForgeFleet.Supervisor.Tests;

/// <summary>A scripted start report, so the loop's order and its reaction to a refusal can be asserted without a Control Plane.</summary>
public sealed class FakeRunStartClient : IRunStartClient
{
    public List<WorkerLease> Reported { get; } = [];

    public RunStartOutcome Outcome { get; set; } = RunStartOutcome.Accepted;

    public Task<RunStartOutcome> ReportRunningAsync(WorkerLease lease, CancellationToken cancellationToken)
    {
        Reported.Add(lease);
        return Task.FromResult(Outcome);
    }
}
