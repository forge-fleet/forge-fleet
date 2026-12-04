using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Workers;

/// <summary>
/// What the platform reports about a worker. Built from the stored row so a client never sees a value
/// the platform did not persist, and never sees <c>RegisteredAt</c> from its own body (ADR-0025).
/// </summary>
public sealed record WorkerResponse(
    string WorkerId,
    DateTimeOffset RegisteredAt,
    DateTimeOffset LastHeartbeatAt,
    string State,
    IReadOnlyList<string> Capabilities,
    long? EgressPolicyRevision)
{
    public static WorkerResponse FromDomain(Worker worker) => new(
        worker.WorkerId,
        worker.RegisteredAt,
        worker.LastHeartbeatAt,
        worker.State.ToString(),
        worker.Capabilities,
        worker.EgressPolicyRevision);
}
