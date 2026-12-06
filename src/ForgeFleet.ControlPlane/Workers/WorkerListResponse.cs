namespace ForgeFleet.ControlPlane.Workers;

/// <summary>
/// The body of <c>GET /v1/workers</c>. An object rather than a bare array so a later paging cursor is an
/// added field instead of a breaking shape change. SPEC §12.3, ADR-0033.
/// </summary>
public sealed record WorkerListResponse(IReadOnlyList<WorkerSummary> Workers);
