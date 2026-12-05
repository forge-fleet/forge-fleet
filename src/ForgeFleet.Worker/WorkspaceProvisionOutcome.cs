namespace ForgeFleet.Worker;

/// <summary>
/// What one attempt to provision a held run's workspace did. Each case is a decision the loop must make
/// differently: keep holding, drop the lease, stop the Worker, or retry next pass.
/// </summary>
public abstract record WorkspaceProvisionOutcome
{
    private WorkspaceProvisionOutcome()
    {
    }

    /// <summary>The namespace exists, matches the template, and is recorded on the run.</summary>
    public sealed record Provisioned(string WorkspaceId) : WorkspaceProvisionOutcome;

    /// <summary>The fence reported the run is no longer ours; the loop drops the lease and mutates nothing.</summary>
    public sealed record Fenced : WorkspaceProvisionOutcome;

    /// <summary>
    /// The workspace exists in the cluster but the Control Plane did not record it. The next pass converges
    /// and records again; creating nothing new, so a retry is safe. SPEC §16.8.
    /// </summary>
    public sealed record Unrecorded(string WorkspaceId, string Detail) : WorkspaceProvisionOutcome;

    /// <summary>
    /// The cluster refused the operation (RBAC denied). The Worker must not fall back; it fails closed and
    /// takes no new work. SPEC §19, ADR-0028.
    /// </summary>
    public sealed record AuthorityDenied(string Detail) : WorkspaceProvisionOutcome;

    /// <summary>
    /// A transient failure (the API was unreachable, a quota webhook timed out). The next pass retries the
    /// same, idempotent apply. SPEC §19 LC-09.
    /// </summary>
    public sealed record Retry(string Detail) : WorkspaceProvisionOutcome;
}
