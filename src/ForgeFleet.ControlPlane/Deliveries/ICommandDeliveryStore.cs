using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Deliveries;

/// <summary>
/// The persistence boundary for command delivery. Operation-shaped like
/// <see cref="ForgeFleet.ControlPlane.Leases.ILeaseStore"/>: a pull and an acknowledgement are each one call, because a
/// caller composing several calls cannot make them atomic across processes. The worker operations
/// (<see cref="PullAsync"/>, <see cref="AcknowledgeAsync"/>) are epoch-fenced, so a worker that no longer
/// holds the run can neither read its commands nor report on them; the operator reads
/// (<see cref="FindCommandAsync"/>, <see cref="ListAsync"/>) are project-scoped instead and take no
/// epoch. SPEC §16.4, §11.3, §12.3, ADR-0011, ADR-0022, ADR-0030.
/// </summary>
public interface ICommandDeliveryStore
{
    /// <summary>
    /// Returns the next batch of deliverable commands for the run the caller leases, hands each over on
    /// a delivery row, and writes the <c>CommandDelivered</c> event in the same transaction. A command
    /// already delivered in this epoch is handed over again as a retry rather than a second row, so a
    /// lost acknowledgement costs one redelivery and no new side effect. A command past its
    /// <see cref="AgentCommand.ExpiresAt"/> is marked <c>Expired</c> and never handed over.
    /// SPEC §16.4, ADR-0022.
    /// </summary>
    Task<CommandPullResult> PullAsync(CommandPullRequest request, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Advances one delivery along the table for the worker and epoch that hold it. A report from a
    /// different worker, a stale epoch, or a move the table does not allow is refused rather than
    /// applied, and a recorded transition writes its event in the same commit. SPEC §16.4, §11.3.
    /// </summary>
    /// <param name="workerId">The authenticated caller; must own the lease the row was delivered on. SPEC §11.3.</param>
    Task<CommandAcknowledgementResult> AcknowledgeAsync(
        string workerId,
        long runId,
        long commandId,
        CommandAcknowledgementRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    /// The command and its latest delivery row, or <see langword="null"/> when no such command exists on
    /// a run in the caller's project. The project is filtered in the query, so another project's run is
    /// reported as a miss. Inspection reads; it does not advance anything. SPEC §12.3, ADR-0030.
    /// </summary>
    Task<CommandInspection?> FindCommandAsync(
        long runId,
        long projectId,
        long commandId,
        CancellationToken cancellationToken);

    /// <summary>
    /// One page of a run's commands with their current delivery status, oldest sequence first, or
    /// <see langword="null"/> when no run with that id exists in the caller's project. The status is the
    /// latest delivery row's when one exists and the command row's otherwise, because no delivery row is
    /// written until a worker is first handed the command — a list reading only deliveries would omit
    /// every command not yet pulled. SPEC §12.3, ADR-0030, ADR-0036.
    /// </summary>
    Task<CommandListPage?> ListAsync(CommandListQuery query, CancellationToken cancellationToken);
}
