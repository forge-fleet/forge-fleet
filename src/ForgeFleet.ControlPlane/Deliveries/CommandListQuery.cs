using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// One page request for <c>GET /v1/agent-runs/{runId}/commands</c>: the run, the caller's project, the
/// optional delivery-status filter, and the per-run sequence cursor.
/// <see cref="AfterSequence"/> is the last command sequence a previous page returned, so the next page
/// resumes strictly after it. A per-run sequence is dense and unique, which is the cursor property a
/// command stream already has. SPEC §12.3, ADR-0032, ADR-0036.
/// </summary>
/// <param name="RunId">The run whose commands are listed.</param>
/// <param name="ProjectId">The caller's project; a run outside it is reported as a miss. ADR-0030.</param>
/// <param name="Status">Only commands whose current delivery status is this, when supplied.</param>
/// <param name="AfterSequence">The cursor: return commands with a larger sequence than this.</param>
/// <param name="Max">The page bound, already clamped by the endpoint.</param>
public sealed record CommandListQuery(
    long RunId,
    long ProjectId,
    CommandDeliveryStatus? Status,
    long AfterSequence,
    int Max);
