using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.GitHub;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Reconciliation;

/// <summary>
/// Advances runs to their terminal state in PostgreSQL. Each run is handled in its own transaction that
/// locks its row, decides the next step with <see cref="RunReconciler"/>, changes it, and appends the
/// describing event before committing — one fact per commit, so no event outlives its change and no
/// change is left without its event (SPEC §11.2, §16.5, ADR-0023).
/// </summary>
/// <remarks>
/// Per-run transactions keep the sweep from holding a lock across another run's work, and no Gateway call
/// happens while a run lock is held: the credential revoke is committed first and performed afterwards, so
/// a slow Gateway delays one retry, not the pass (ADR-0011, ADR-0026). If the revoke fails, the run is
/// already terminal and the next pass retries, because its recorded credential expiry is still set.
/// </remarks>
public sealed class PostgresRunReconcilerStore(
    ControlPlaneDbContext db,
    ILifecycleGatewayClient gateway,
    IGitHubCredentialClient github,
    ILogger<PostgresRunReconcilerStore> logger) : IRunReconcilerStore
{
    /// <summary>
    /// The most transitions one run may take in a single pass. A deadline run needs three — terminate,
    /// finish, clean up — and the bound exists so a decision that failed to move the run cannot spin.
    /// </summary>
    private const int MaxStepsPerRun = 4;

    public async Task<int> ReconcileAsync(DateTimeOffset now, int maxRuns, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRuns, 1);

        var candidates = await CandidateIdsAsync(now, maxRuns, cancellationToken);
        var changed = 0;

        foreach (var runId in candidates)
        {
            if (await ReconcileRunAsync(runId, now, cancellationToken))
            {
                changed++;
            }
        }

        return changed;
    }

    /// <summary>
    /// The runs a pass must consider: anything live past its deadline, a <c>Finalizing</c> run past its
    /// grace, anything <c>Terminating</c>, a finished run whose cleanup is unfinished, and a run that still
    /// records a credential after it may no longer use one — the last is how an unreachable Gateway's revoke
    /// is retried. Chosen without a lock so the read is cheap; each is re-read under its own lock.
    /// </summary>
    /// <remarks>
    /// Ordered by what is due, with the oldest first inside a class, rather than by age alone. A run whose
    /// deadline passed is the most urgent work the platform has; ordering by <c>CreatedAt</c> would let a
    /// backlog of older <c>Finished</c> rows waiting on an unreachable Gateway consume the whole bounded batch
    /// and postpone the deadline guarantee by however long their credentials live (ADR-0027). The credential
    /// retry sorts last for the same reason, so it drains only in the passes the live work leaves room in.
    /// </remarks>
    private async Task<List<long>> CandidateIdsAsync(
        DateTimeOffset now,
        int maxRuns,
        CancellationToken cancellationToken) =>
        await db.AgentRuns
            .AsNoTracking()
            .Where(r =>
                (r.State != AgentRunState.Finished && r.Deadline <= now)
                // A Finalizing row with no bound predates the column (a migration does not backfill an
                // in-flight run). The decision treats null as already expired, and the query must hand that
                // row over or it would be the stranding this reconciler exists to end.
                || (r.State == AgentRunState.Finalizing && (r.GraceExpiresAt == null || r.GraceExpiresAt <= now))
                || r.State == AgentRunState.Terminating
                // A provisioned run's cleanup belongs to the Worker, which reports each step through
                // the workspace API; selecting it here would stamp success on resources that still
                // exist. Only a run that never got a namespace is the Control Plane's to close out.
                || (r.State == AgentRunState.Finished
                    && r.WorkspaceId == null
                    && r.CleanupStatus == CleanupStatus.Pending)
                || (r.CredentialExpiresAt != null
                    && (r.State == AgentRunState.Terminating
                        || r.State == AgentRunState.Checkpointing
                        || r.State == AgentRunState.Finished))
                // A run that still holds a sealed installation token in a state that forbids one is the GitHub
                // retry, symmetric with the LLM credential above: the columns survive exactly the revokes that
                // failed, so this clause is the only way such a token is ever withdrawn. The states are spelled
                // out because the shared predicate is a method EF cannot translate; this mirrors it exactly.
                // ADR-0039.
                || (r.GitHubTokenExpiresAt != null
                    && (r.State == AgentRunState.Terminating
                        || r.State == AgentRunState.Checkpointing
                        || r.State == AgentRunState.Finished)))
            // 0 = its deadline or finalization grace is due; 1 = it only needs a revoke retried. Within a
            // class the oldest goes first so a long backlog still drains in a stable order.
            .OrderBy(r => r.State == AgentRunState.Terminating
                || (r.State != AgentRunState.Finished && r.Deadline <= now)
                || (r.State == AgentRunState.Finalizing
                    && (r.GraceExpiresAt == null || r.GraceExpiresAt <= now))
                ? 0
                : 1)
            .ThenBy(r => r.CreatedAt)
            .ThenBy(r => r.RunId)
            .Take(maxRuns)
            .Select(r => r.RunId)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// One run's whole next step, in one locked transaction, followed by the credential revoke outside it.
    /// Returns whether anything changed. A run nothing is due for costs one read and no write.
    /// </summary>
    private async Task<bool> ReconcileRunAsync(long runId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        RunPass pass;

        try
        {
            pass = await AdvanceRunAsync(runId, now, cancellationToken);
        }
        catch (DbUpdateException ex) when (AgentEventLog.IsSequenceCollision(ex))
        {
            // Another writer appended to this run's stream between our sequence read and insert. The
            // transaction rolled back, so nothing is half-written; retry once, which re-reads and
            // recomputes. A second collision is surfaced rather than looped on. SPEC §16.11, ADR-0023.
            db.ChangeTracker.Clear();

            if (logger.IsEnabled(LogLevel.Debug))
            {
                logger.LogDebug(ex, "Retrying reconciliation of run {RunId} after an event sequence collision.", runId);
            }

            pass = await AdvanceRunAsync(runId, now, cancellationToken);
        }

        // The two credentials are independent: a run whose Gateway revoke succeeded and whose GitHub revoke failed
        // has no attempt id to report but still needs the GitHub retry, so neither gate may short-circuit the
        // other. ADR-0039.
        if (pass.HasLiveCredential && pass.AttemptId.Length > 0)
        {
            await RevokeAsync(runId, pass.AttemptId, now, cancellationToken);
        }

        if (pass.HasLiveInstallationToken)
        {
            await RevokeInstallationTokenAsync(runId, now, cancellationToken);
        }

        return pass.Changed;
    }

    /// <summary>
    /// What one run's transaction produced: whether it changed the run, and whether a credential is still
    /// recorded for an attempt that may no longer use one — the info the revoke after the commit needs.
    /// </summary>
    private sealed record RunPass(
        bool Changed,
        string AttemptId,
        bool HasLiveCredential,
        bool HasLiveInstallationToken = false);

    /// <summary>
    /// Runs the state changes for one run inside one transaction and commits them. Returns the attempt id
    /// (empty when nothing changed) and whether a credential is still recorded, so the caller can revoke it
    /// after the lock is released.
    /// </summary>
    private async Task<RunPass> AdvanceRunAsync(
        long runId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var record = await RowLocks.LockRunAsync(db, runId, cancellationToken);
        if (record is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new RunPass(Changed: false, string.Empty, HasLiveCredential: false);
        }

        var run = record.ToDomain();
        var events = new RunEventStream(db, runId);
        var changed = false;

        for (var step = 0; step < MaxStepsPerRun; step++)
        {
            var action = RunReconciler.Decide(run, now);
            if (action == RunReconciliationAction.None)
            {
                break;
            }

            if (!await ApplyAsync(run, action, now, events, cancellationToken))
            {
                break;
            }

            changed = true;
        }

        if (!changed)
        {
            // Nothing to move, but a run that may no longer use its credential can still need the revoke
            // retried. Report it without writing, so a Gateway outage costs one revoke attempt per pass.
            var pendingRevocation = run.State.RequiresImmediateAccessRevocation()
                && record.CredentialExpiresAt is not null;
            var pendingInstallationRevocation = run.State.RequiresImmediateAccessRevocation()
                && GitHubCredentialService.SealedTokenOf(record) is not null;

            await transaction.CommitAsync(cancellationToken);
            return new RunPass(
                Changed: false,
                pendingRevocation ? run.AttemptId : string.Empty,
                pendingRevocation,
                pendingInstallationRevocation);
        }

        Save(record, run);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (AgentEventLog.IsSequenceCollision(ex))
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            throw;
        }

        var needsRevocation = run.State.RequiresImmediateAccessRevocation()
            && record.CredentialExpiresAt is not null;
        var needsInstallationRevocation = run.State.RequiresImmediateAccessRevocation()
            && GitHubCredentialService.SealedTokenOf(record) is not null;

        return new RunPass(Changed: true, run.AttemptId, needsRevocation, needsInstallationRevocation);
    }

    /// <summary>
    /// Applies one action to the in-memory run and stages its event. Returns false when the state machine
    /// or the cleanup table refused the move, which is the honest answer for a concurrent instance having
    /// already taken the same step.
    /// </summary>
    private static async Task<bool> ApplyAsync(
        AgentRun run,
        RunReconciliationAction action,
        DateTimeOffset now,
        RunEventStream events,
        CancellationToken cancellationToken)
    {
        switch (action)
        {
            case RunReconciliationAction.Terminate:
                return await TerminateAsync(run, RunTerminationReason.Deadline, now, events, cancellationToken);

            case RunReconciliationAction.ForceTermination:
                return await TerminateAsync(
                    run,
                    RunTerminationReason.FinalizationGraceExpired,
                    now,
                    events,
                    cancellationToken);

            case RunReconciliationAction.Finish:
                return await FinishAsync(run, now, events, cancellationToken);

            case RunReconciliationAction.Cleanup:
                return await CleanupAsync(run, now, events, cancellationToken);

            default:
                return false;
        }
    }

    /// <summary>
    /// A run past its deadline, or one whose finalization grace ran out, enters <c>Terminating</c> with the
    /// reason recorded and <c>AgentTerminated</c> appended. The deadline's grace is zero — the life is
    /// already spent — so the same pass finishes it; an expired finalization grace is likewise already past
    /// its bound. The outcome is stamped on <c>Finished</c>, not here, so a crash between the two leaves the
    /// reason for the next pass. SPEC §11.2, §16.5.
    /// </summary>
    private static async Task<bool> TerminateAsync(
        AgentRun run,
        RunTerminationReason reason,
        DateTimeOffset now,
        RunEventStream events,
        CancellationToken cancellationToken)
    {
        if (!run.TryTerminate(reason, now, TimeSpan.Zero))
        {
            return false;
        }

        await events.AppendAsync(
            AgentEventNames.AgentTerminated,
            now,
            new
            {
                runId = run.RunId,
                attemptId = run.AttemptId,
                reason = reason.ToString(),
                state = run.State.ToString(),
                version = run.Version,
                deadline = run.Deadline,
            },
            cancellationToken);

        return true;
    }

    /// <summary>
    /// <c>Terminating → Finished</c>, stamping the outcome the recorded reason implies, and appending
    /// <c>RunFinished</c>. No checkpoint is possible yet — there is no workspace and no Checkpoint Job — so
    /// this is the honest path; <c>Terminating → Checkpointing</c> becomes reachable when that job lands
    /// (SPEC §16.6).
    /// </summary>
    private static async Task<bool> FinishAsync(
        AgentRun run,
        DateTimeOffset now,
        RunEventStream events,
        CancellationToken cancellationToken)
    {
        if (!run.TryCompleteTermination(now))
        {
            return false;
        }

        await events.AppendAsync(
            AgentEventNames.RunFinished,
            now,
            new
            {
                runId = run.RunId,
                attemptId = run.AttemptId,
                outcome = run.Outcome?.ToString(),
                state = run.State.ToString(),
                version = run.Version,
                finishedAt = run.FinishedAt,
            },
            cancellationToken);

        return true;
    }

    /// <summary>
    /// Records the cleanup of a finished run that was never provisioned: it has no namespace, PVC, or
    /// quota, so there is nothing to reclaim and <c>Pending → InProgress → Succeeded</c> is the honest
    /// record. A run that <em>was</em> provisioned is the Worker's to clean, and its
    /// <c>InProgress</c>/<c>Succeeded</c>/<c>Failed</c> steps arrive through
    /// <see cref="Cleanup.ICleanupStore"/>, so this method never manufactures a success for resources it
    /// did not delete. Cleanup is independent of <see cref="AgentRun.Outcome"/>. SPEC §11.2, LC-13.
    /// </summary>
    private static async Task<bool> CleanupAsync(
        AgentRun run,
        DateTimeOffset now,
        RunEventStream events,
        CancellationToken cancellationToken)
    {
        if (!run.TryAdvanceCleanup(CleanupStatus.InProgress, now)
            || !run.TryAdvanceCleanup(CleanupStatus.Succeeded, now))
        {
            return false;
        }

        await events.AppendAsync(
            AgentEventNames.CleanupCompleted,
            now,
            new
            {
                runId = run.RunId,
                attemptId = run.AttemptId,
                cleanupStatus = run.CleanupStatus.ToString(),
                version = run.Version,
            },
            cancellationToken);

        return true;
    }

    /// <summary>
    /// Withdraws every credential for an attempt once its run may no longer use one, and records that in
    /// the same short transaction that clears the recorded expiry. A run whose revoke fails keeps the expiry,
    /// so the next pass retries instead of assuming the credential is gone. Nothing here holds a run lock
    /// while the Gateway is called (ADR-0011, ADR-0026).
    /// </summary>
    private async Task RevokeAsync(long runId, string attemptId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        RevocationOutcome outcome;
        try
        {
            outcome = await gateway.RevokeAttemptAsync(attemptId, scope: null, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or LifecycleGatewayUnavailableException)
        {
            logger.LogWarning(ex, "Gateway unreachable while revoking credentials for attempt {AttemptId}; retrying next pass.", attemptId);
            return;
        }

        if (!outcome.AttemptFound)
        {
            logger.LogWarning("The Gateway does not know attempt {AttemptId}; its credential cannot be revoked and will lapse at its own expiry.", attemptId);
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var record = await RowLocks.LockRunAsync(db, runId, cancellationToken);
        if (record is null || record.CredentialExpiresAt is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        record.CredentialExpiresAt = null;

        if (outcome.RevokedCount > 0)
        {
            var sequence = await AgentEventLog.NextSequenceAsync(db, runId, cancellationToken);
            AgentEventLog.Append(
                db,
                runId,
                sequence,
                AgentEventNames.CredentialRevoked,
                AgentEventSource.Observed,
                now,
                new
                {
                    runId,
                    attemptId,
                    scope = "all",
                    revokedCount = outcome.RevokedCount,
                });
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Withdraws the sealed installation token a terminal run still holds, and clears the columns only when GitHub
    /// confirmed the token is gone. A revoke it cannot complete leaves the seal set, so the next pass selects the
    /// same run and tries again — that retry is why the clause exists. A token whose envelope cannot be opened is
    /// the one exception: nobody can withdraw it, so its columns are cleared and it lapses at its own expiry.
    /// ADR-0039.
    /// </summary>
    private async Task RevokeInstallationTokenAsync(long runId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ForgeFleet.Contracts.Lifecycle.GitHubInstallationCredential? credential;

        await using (var read = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var record = await RowLocks.LockRunAsync(db, runId, cancellationToken);
            credential = record is null ? null : GitHubCredentialService.SealedTokenOf(record);
            await read.CommitAsync(cancellationToken);
        }

        if (credential is null)
        {
            return;
        }

        if (!github.Enabled)
        {
            // A host that cannot mint cannot revoke either. The disabled client answers NothingToRevoke, which
            // would otherwise be read as success and record a CredentialRevoked for a token that is still live —
            // and it would clear the one handle an enabled host needs. Leave the seal and record nothing.
            // ADR-0039.
            return;
        }

        GitHubCredentialOutcome outcome;
        try
        {
            outcome = await github.RevokeAsync(credential, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "GitHub unreachable while revoking the installation token of run {RunId}; retrying next pass.", runId);
            return;
        }

        if (outcome is GitHubCredentialOutcome.RevokeFailed or GitHubCredentialOutcome.NothingToRevoke)
        {
            // Nothing was withdrawn, so nothing is cleared and no event is appended: a CredentialRevoked for a
            // revoke that did not happen is the bug ADR-0023 names. ADR-0039.
            logger.LogWarning("GitHub could not revoke the installation token of run {RunId}; retrying next pass.", runId);
            return;
        }

        if (outcome is GitHubCredentialOutcome.Unrecoverable)
        {
            // Nobody can withdraw it, so the column is still cleared: retrying can never succeed, and the token
            // lapses at its own expiry. ADR-0039.
            logger.LogWarning("The sealed installation token of run {RunId} cannot be opened; it will lapse at its own expiry.", runId);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var locked = await RowLocks.LockRunAsync(db, runId, cancellationToken);
        if (locked is null || locked.GitHubTokenCiphertext is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        locked.GitHubTokenCiphertext = null;
        locked.GitHubTokenExpiresAt = null;

        var sequence = await AgentEventLog.NextSequenceAsync(db, runId, cancellationToken);
        AgentEventLog.Append(
            db,
            runId,
            sequence,
            AgentEventNames.CredentialRevoked,
            AgentEventSource.Observed,
            now,
            new
            {
                runId,
                scope = CredentialRevocationScopes.GitHub,
            });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static void Save(AgentRunRecord record, AgentRun run)
    {
        record.State = run.State;
        record.Outcome = run.Outcome;
        record.CleanupStatus = run.CleanupStatus;
        record.CleanupCompletedAt = run.CleanupCompletedAt;
        record.Version = run.Version;
        record.LeaseEpoch = run.LeaseEpoch;
        record.StartedAt = run.StartedAt;
        record.FinishedAt = run.FinishedAt;
        record.TerminationReason = run.TerminationReason;
        record.GraceExpiresAt = run.GraceExpiresAt;
    }

    /// <summary>
    /// The events one run's pass appends. The sequence is read once per stream and advanced in memory,
    /// because rows staged in the current transaction are invisible to the query that computes the maximum.
    /// SPEC §16.11, ADR-0023.
    /// </summary>
    private sealed class RunEventStream(ControlPlaneDbContext db, long runId)
    {
        private long? next;

        public async Task AppendAsync(
            string type,
            DateTimeOffset occurredAt,
            object payload,
            CancellationToken cancellationToken)
        {
            next ??= await AgentEventLog.NextSequenceAsync(db, runId, cancellationToken);
            AgentEventLog.Append(db, runId, next.Value, type, AgentEventSource.Observed, occurredAt, payload);
            next++;
        }
    }
}
