using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Workers;

/// <summary>
/// What a worker-registry list row needs: identity, the platform's declared state, the readiness verdict
/// computed for this read, and what the worker advertises. Deliberately not <see cref="Worker"/>: the row
/// carries <c>DeregisteredAt</c>, which the list never returns because a tombstoned worker is absent, and
/// a summary keeps a later column from leaking into the wire shape. SPEC §10, §12.3, ADR-0033.
/// </summary>
/// <param name="Readiness">
/// The verdict at the request's instant, from <see cref="Worker.ReadinessAt"/> — the same predicate a
/// lease claim refuses with, so the list and a refusal cannot disagree. Never <c>NotRegistered</c>: a row
/// that is not registered is not in the list. ADR-0025, ADR-0033.
/// </param>
public sealed record WorkerSummary(
    string WorkerId,
    DateTimeOffset RegisteredAt,
    DateTimeOffset LastHeartbeatAt,
    WorkerState State,
    WorkerReadiness Readiness,
    IReadOnlyList<string> Capabilities,
    long? EgressPolicyRevision);
