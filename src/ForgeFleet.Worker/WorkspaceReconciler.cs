using ForgeFleet.ControlPlaneClients;
using Microsoft.Extensions.Options;

namespace ForgeFleet.Worker;

/// <summary>
/// The Worker's workspace lifecycle reconciler: provisions the namespace, PVC, quota, and network policies for
/// the run it currently leases, then converges — a re-claim, a restart, or a second pass re-applies the same
/// fixed template rather than creating a second namespace. It is not a generic controller and accepts no
/// arbitrary PodSpec, Secret, or manifest (SPEC §16.8, ADR-0028).
/// </summary>
/// <remarks>
/// It acts only for the run the loop currently holds, at the epoch it holds. The fence between the render and
/// the record is a lease heartbeat, whose verdict the Control Plane decides with <c>Lease.CheckWrite</c> — the
/// one predicate both sides share — so a Worker that lost the run mid-apply stops before recording anything the
/// new holder would have to reconcile (SPEC §11.3). Cluster authority is proved at startup and again on every
/// mutation: a denial fails the Worker closed rather than falling back to another namespace (SPEC §19).
/// </remarks>
public sealed class WorkspaceReconciler(
    IWorkspaceCluster cluster,
    WorkspaceProvisioner provisioner,
    WorkspaceCleanupService cleanup,
    WorkspaceTemplate template,
    IOptions<WorkspaceOptions> options,
    ILogger<WorkspaceReconciler> logger)
{
    private readonly WorkspaceProgress _progress = new();

    /// <summary>
    /// Proves, before the Worker registers or claims anything, that it may create and delete namespaces and the
    /// objects they hold. A Worker that cannot is unready and takes no new work; it must not fall back to an
    /// existing namespace or a broader scope. Returns the refusal, or <see langword="null"/> when authority is
    /// present. SPEC §19, ADR-0028.
    /// </summary>
    public async Task<string?> CheckAuthorityAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            return null;
        }

        try
        {
            return await cluster.CheckAuthorityAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or k8s.Autorest.HttpOperationException && !cancellationToken.IsCancellationRequested)
        {
            return $"the cluster could not be reached to prove namespace authority: {ex.Message}";
        }
    }

    /// <summary>
    /// Ensures the held run's workspace exists and is recorded. Called by the loop after a claim and before it
    /// treats the run as ready to receive commands. A result of <see cref="WorkspaceProvisionOutcome.Fenced"/>
    /// means the loop must drop the lease; <see cref="WorkspaceProvisionOutcome.AuthorityDenied"/> means the
    /// Worker must stop claiming (SPEC §19, ADR-0028).
    /// </summary>
    /// <param name="fence">
    /// The lease fence the provisioner re-checks between the apply and the record. The loop supplies a call
    /// that heartbeats the lease, so the answer is the Control Plane's, not this process's.
    /// </param>
    public async Task<WorkspaceProvisionOutcome> EnsureAsync(
        WorkerLease held,
        WorkspaceFence fence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(held);

        // Once this process has applied and recorded the workspace for this run at this epoch, another poll of
        // the same lease need not re-apply it. The marker is derivable from the Control Plane's record and loses
        // no decision when dropped, so it is the only in-process state permitted here (AGENTS.md rule 4). A fresh
        // claim at a higher epoch is a different (run, epoch) pair and is not skipped.
        if (_progress.IsDone(held.RunId, held.LeaseEpoch))
        {
            return new WorkspaceProvisionOutcome.Provisioned(AttemptWorkspaceNames.Namespace(held.AttemptId));
        }

        var outcome = await provisioner.ProvisionAsync(
            held.RunId,
            held.AttemptId,
            held.LeaseEpoch,
            template,
            fence,
            cancellationToken);

        switch (outcome)
        {
            case WorkspaceProvisionOutcome.Provisioned:
                _progress.MarkDone(held.RunId, held.LeaseEpoch);
                break;

            case WorkspaceProvisionOutcome.Fenced:
                _progress.Reset();
                break;

            case WorkspaceProvisionOutcome.AuthorityDenied denied:
                logger.LogCritical(
                    "Workspace authority denied for run {RunId}: {Detail}. The Worker takes no new work. SPEC §19, ADR-0028.",
                    held.RunId,
                    denied.Detail);
                break;

            default:
                // Unrecorded or Retry: the next pass re-applies the same desired state and records again.
                break;
        }

        return outcome;
    }

    /// <summary>
    /// Drains finished runs' workspaces, bounded by <see cref="WorkspaceOptions.MaxCleanupPerPass"/>, so a
    /// backlog drains in bounded steps rather than holding the Worker for minutes. Operator configuration,
    /// never a request field. SPEC §19, LC-13.
    /// </summary>
    public Task<int> CleanupAsync(CancellationToken cancellationToken) =>
        cleanup.CleanupAsync(options.Value.MaxCleanupPerPass, cancellationToken);

    /// <summary>
    /// How often the loop converges a held workspace and drains cleanup work. Operator configuration.
    /// </summary>
    public TimeSpan ReconcileInterval => options.Value.ReconcileInterval;
}
