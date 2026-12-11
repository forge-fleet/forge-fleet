namespace ForgeFleet.Worker;

/// <summary>
/// Provisions one held run's workspace: renders the template, applies it, and records the namespace on the run.
/// It is the create/converge half of the reconciler, kept separate so a pass of cleanup does not have to know
/// how a namespace comes into being. SPEC §16.8, ADR-0028.
/// </summary>
/// <remarks>
/// The fence is checked before the apply and again after it: a Worker that loses the run between rendering and
/// applying must stop before it records a namespace the new holder would then have to reconcile, and a Worker
/// that loses it mid-apply must not report success for an object group it did not finish. The apply itself is
/// idempotent, so a re-run at a higher epoch converges rather than duplicating (SPEC §11.3, §16.8).
/// </remarks>
public sealed class WorkspaceProvisioner(
    IWorkspaceCluster cluster,
    IWorkspaceControlPlaneClient controlPlane,
    ILogger<WorkspaceProvisioner> logger)
{
    public async Task<WorkspaceProvisionOutcome> ProvisionAsync(
        long runId,
        string attemptId,
        long leaseEpoch,
        WorkspaceTemplate template,
        WorkspaceFence fence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(template);

        try
        {
            if (!await fence(cancellationToken))
            {
                return new WorkspaceProvisionOutcome.Fenced();
            }

            var desired = template.Render(runId, attemptId, leaseEpoch);
            await cluster.ApplyAsync(desired, fence, cancellationToken);

            if (!await fence(cancellationToken))
            {
                // The namespace exists, but this Worker no longer owns the run. Recording it under a stale
                // epoch would be refused by the Control Plane anyway; more importantly the new holder will
                // reconcile the same, deterministic namespace on its own pass. Stop here.
                return new WorkspaceProvisionOutcome.Fenced();
            }

            if (await controlPlane.RecordWorkspaceAsync(runId, desired.Namespace, leaseEpoch, cancellationToken))
            {
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation(
                        "Provisioned workspace {WorkspaceId} for run {RunId} at epoch {LeaseEpoch}.",
                        desired.Namespace,
                        runId,
                        leaseEpoch);
                }

                return new WorkspaceProvisionOutcome.Provisioned(desired.Namespace);
            }

            // The namespace exists and matches the template; only the Control Plane's record did not land.
            // The next pass re-applies the same desired state, creating nothing, and records again.
            return new WorkspaceProvisionOutcome.Unrecorded(
                desired.Namespace,
                "The Control Plane did not record the workspace.");
        }
        catch (WorkspaceFencedException)
        {
            return new WorkspaceProvisionOutcome.Fenced();
        }
        catch (WorkspaceAuthorityDeniedException ex)
        {
            logger.LogError(ex, "The cluster refused to provision workspace for run {RunId}; failing closed.", runId);
            return new WorkspaceProvisionOutcome.AuthorityDenied(ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or k8s.Autorest.HttpOperationException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Provisioning workspace for run {RunId} failed; retrying next pass.", runId);
            return new WorkspaceProvisionOutcome.Retry(ex.Message);
        }
    }
}
