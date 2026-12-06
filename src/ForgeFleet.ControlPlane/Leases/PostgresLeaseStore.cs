using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// Leases in PostgreSQL. Every operation is one transaction, and a lease transaction locks exactly
/// one run row and then that run's lease row — always in that order — so two instances cannot
/// deadlock and cannot both grant one run. SPEC §11.3, ADR-0011, ADR-0021.
/// </summary>
/// <remarks>
/// There is no sweeper thread. A lease that lapses stops being live by the passage of time, and the
/// next lease operation ends it and returns a run that never left <c>Starting</c> to the queue — the
/// same "expiry is the trigger" shape the Gateway uses for in-flight requests (ADR-0012). The two
/// rules that make that safe:
/// <list type="number">
/// <item>A run is claimable exactly when it is <c>Pending</c> and has no unended lease row.</item>
/// <item>Ending a lease and inserting the next happen in a transaction that holds the run's row, and
/// the filtered unique index on the live lease makes a second one impossible.</item>
/// </list>
/// </remarks>
public sealed class PostgresLeaseStore : ILeaseStore
{
    private readonly ControlPlaneDbContext db;
    private readonly IOptions<LeaseOptions> options;
    private readonly ILogger<PostgresLeaseStore> logger;
    private readonly ILifecycleGatewayClient gateway;

    public PostgresLeaseStore(
        ControlPlaneDbContext db,
        IOptions<LeaseOptions> options,
        ILogger<PostgresLeaseStore> logger)
        : this(db, options, logger, new DisabledLifecycleGatewayClient())
    {
    }

    public PostgresLeaseStore(
        ControlPlaneDbContext db,
        IOptions<LeaseOptions> options,
        ILogger<PostgresLeaseStore> logger,
        ILifecycleGatewayClient gateway)
    {
        this.db = db;
        this.options = options;
        this.logger = logger;
        this.gateway = gateway;
    }
    public async Task<LeaseClaim> ClaimAsync(
        string workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        try
        {
            return await ClaimOnceAsync(workerId, now, cancellationToken);
        }
        catch (DbUpdateException ex) when (AgentEventLog.IsSequenceCollision(ex))
        {
            // The run row lock is taken by every command submission now, so a submission cannot race
            // this claim for the run's sequence. A collision can still come from another lease
            // operation that appends to the run's stream in its own transaction. Losing that race is an
            // ordinary retry (ADR-0023): roll back and claim again, which re-reads the run and takes a
            // fresh sequence. A second collision is surfaced rather than looped on.
            db.ChangeTracker.Clear();
            LogSequenceCollision(ex, workerId);

            return await ClaimOnceAsync(workerId, now, cancellationToken);
        }
    }

    private async Task<LeaseClaim> ClaimOnceAsync(
        string workerId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        await ExpireLapsedLeasesAsync(now, cancellationToken);

        var candidate = await NextClaimableRunAsync(now, cancellationToken);
        if (candidate is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return LeaseClaim.Nothing;
        }

        var run = candidate.ToDomain();

        if (!run.TryTransition(AgentRunState.Starting, now))
        {
            // Pending -> Starting is the only edge this query can produce, so a refusal means the
            // row and the state machine disagree. Rolling back is the only honest answer.
            await transaction.RollbackAsync(cancellationToken);
            throw new InvalidOperationException(
                $"Run '{candidate.RunId}' is stored as Pending but the state machine refused Pending -> Starting. SPEC §11.2.");
        }

        var lease = new LeaseRecord
        {
            RunId = candidate.RunId,
            AttemptId = candidate.AttemptId,
            WorkerId = workerId,
            // The epoch the caller must present from now on. Advancing it under the run's row lock
            // is what makes a write from the previous holder stale. SPEC §11.3.
            LeaseEpoch = run.AdvanceLeaseEpoch(),
            ExpiresAt = now + options.Value.LeaseDuration,
            HeartbeatAt = now,
        };

        candidate.State = run.State;
        candidate.Version = run.Version;
        candidate.LeaseEpoch = lease.LeaseEpoch;

        await SaveLeaseAndAnnounceAsync(candidate, lease, run, workerId, now, transaction, cancellationToken);

        return gateway is DisabledLifecycleGatewayClient
            ? new LeaseClaim.Granted(lease.ToDomain(), candidate.TaskId)
            : await GrantCredentialAsync(candidate, lease, cancellationToken);
    }

    /// <summary>
    /// Mints the attempt's ordinary credential and records its metadata on the run, withdrawing any
    /// previous credential first so a re-claim cannot carry two live grants. Every Gateway failure is
    /// answered with the documented 503 and a requeue rather than escaping as a <c>500</c> that would
    /// strand the committed lease. SPEC §15.2, ADR-0026.
    /// </summary>
    private async Task<LeaseClaim> GrantCredentialAsync(
        AgentRunRecord candidate,
        LeaseRecord lease,
        CancellationToken cancellationToken)
    {
        if (candidate.CredentialExpiresAt is not null
            && await WithdrawPreviousCredentialAsync(candidate, lease, cancellationToken) is { } withdrawal)
        {
            return withdrawal;
        }

        MintedCredential? credential;
        try
        {
            credential = await gateway.MintAsync(candidate.AttemptId, GrantScope.Ordinary, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or LifecycleGatewayUnavailableException)
        {
            logger.LogWarning(ex, "Gateway unreachable while minting credential for attempt {AttemptId}.", candidate.AttemptId);
            return await GatewayFailureAsync(candidate, lease, "The LLM Gateway could not mint the attempt credential.", cancellationToken);
        }

        if (credential is null)
        {
            return await GatewayFailureAsync(candidate, lease, "The LLM Gateway refused or failed to mint the attempt credential.", cancellationToken);
        }

        if (await RecordCredentialAsync(candidate, lease, credential, cancellationToken) is { } failure)
        {
            return failure;
        }

        return new LeaseClaim.Granted(
            lease.ToDomain(),
            candidate.TaskId,
            credential.Token,
            credential.ExpiresAt,
            credential.RequestLimit,
            credential.MaxConcurrentRequests,
            credential.InputTokenLimit,
            credential.OutputTokenLimit);
    }

    /// <summary>
    /// Withdraws the credential a previous claim left on the attempt. A Gateway that cannot answer, or an
    /// attempt it no longer knows, is a failure to re-claim: the new grant must not coexist with an old.
    /// </summary>
    /// <returns>The refusal to return, or <see langword="null"/> when the withdrawal succeeded.</returns>
    private async Task<LeaseClaim?> WithdrawPreviousCredentialAsync(
        AgentRunRecord candidate,
        LeaseRecord lease,
        CancellationToken cancellationToken)
    {
        RevocationOutcome withdrawal;
        try
        {
            withdrawal = await gateway.RevokeAttemptAsync(candidate.AttemptId, null, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or LifecycleGatewayUnavailableException)
        {
            logger.LogWarning(ex, "Gateway unreachable while withdrawing credential for attempt {AttemptId}.", candidate.AttemptId);
            return await GatewayFailureAsync(candidate, lease, "The previous credential could not be withdrawn.", cancellationToken);
        }

        // A missing attempt is a failure; a known attempt with nothing live is already withdrawn.
        return withdrawal.AttemptFound
            ? null
            : await GatewayFailureAsync(candidate, lease, "The previous credential could not be withdrawn.", cancellationToken);
    }

    /// <summary>
    /// Persists the minted credential's metadata in its own transaction. A metadata write that fails
    /// withdraws the token it could not record, best effort; if that also fails the credential still
    /// lapses at its TTL and the caller still gets the documented 503 rather than a <c>500</c>.
    /// </summary>
    /// <returns>The refusal to return, or <see langword="null"/> when the metadata was recorded.</returns>
    private async Task<LeaseClaim?> RecordCredentialAsync(
        AgentRunRecord candidate,
        LeaseRecord lease,
        MintedCredential credential,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var credentialTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
            candidate.CredentialExpiresAt = credential.ExpiresAt;
            candidate.CredentialRequestLimit = credential.RequestLimit;
            candidate.CredentialMaxConcurrentRequests = credential.MaxConcurrentRequests;
            candidate.CredentialInputTokenLimit = credential.InputTokenLimit;
            candidate.CredentialOutputTokenLimit = credential.OutputTokenLimit;
            await db.SaveChangesAsync(cancellationToken);
            await credentialTransaction.CommitAsync(cancellationToken);
            return null;
        }
        catch (DbUpdateException ex)
        {
            await WithdrawUnrecordedCredentialAsync(candidate, ex);
            return await GatewayFailureAsync(candidate, lease, "The minted credential could not be persisted.", cancellationToken);
        }
    }

    /// <summary>Best-effort withdrawal of a token whose metadata write failed. A failure is logged, not thrown.</summary>
    private async Task WithdrawUnrecordedCredentialAsync(AgentRunRecord candidate, DbUpdateException cause)
    {
        try
        {
            await gateway.RevokeAttemptAsync(candidate.AttemptId, null, CancellationToken.None);
        }
        catch (Exception gatewayEx) when (gatewayEx is HttpRequestException or TaskCanceledException or LifecycleGatewayUnavailableException)
        {
            logger.LogWarning(gatewayEx, "Could not withdraw the unrecorded credential for attempt {AttemptId}; it will lapse at its TTL.", candidate.AttemptId);
        }

        logger.LogWarning(cause, "Could not persist credential metadata for attempt {AttemptId}; the minted credential was withdrawn.", candidate.AttemptId);
    }

    /// <summary>
    /// The one run this claim may take, locked against a competing claim, or <see langword="null"/> when
    /// none is runnable. A run past its deadline is not offered: the reconciler is about to end it, and a
    /// worker handed an expired run would start work the platform must then stop.
    /// </summary>
    /// <remarks>
    /// <c>SKIP LOCKED</c> is what separates two racing claims: the second skips the run the first holds
    /// and, when that was the only run, finds nothing instead of serving it twice. The query is
    /// materialized rather than composed, because EF wraps a further operator in a subquery and a locking
    /// clause is only legal at the top level of the statement. SPEC §11.3.
    /// </remarks>
    private async Task<AgentRunRecord?> NextClaimableRunAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var candidates = await db.AgentRuns
            .FromSql($"""
                SELECT r.* FROM control_plane.agent_runs r
                WHERE r."State" = {AgentRunState.Pending.ToString()}
                  AND r."Deadline" > {now}
                  AND NOT EXISTS (
                      SELECT 1 FROM control_plane.leases l
                      WHERE l."RunId" = r."RunId" AND l."EndedAt" IS NULL)
                ORDER BY r."CreatedAt", r."RunId"
                LIMIT 1
                FOR UPDATE OF r SKIP LOCKED
                """)
            .ToListAsync(cancellationToken);

        return candidates.Count == 0 ? null : candidates[0];
    }

    /// <summary>
    /// Persists the lease and the transition, then writes the <c>RunLeased</c> event that announces
    /// them, and commits both as one fact. The lease is saved first so the identity column has assigned
    /// <c>LeaseId</c> and the event names the id the worker is actually granted, not EF's pre-insert
    /// placeholder; the transaction stays open across both saves, so the lease and its event remain a
    /// single commit. SPEC §16.4 step 1, ADR-0023.
    /// </summary>
    private async Task SaveLeaseAndAnnounceAsync(
        AgentRunRecord candidate,
        LeaseRecord lease,
        AgentRun run,
        string workerId,
        DateTimeOffset now,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        CancellationToken cancellationToken)
    {
        db.Leases.Add(lease);
        await db.SaveChangesAsync(cancellationToken);

        // The run row is locked here, and command submissions take the same lock, so a submission
        // cannot race this claim for the run's sequence. Another lease operation appending in its own
        // transaction can still collide, so a lost sequence remains an ordinary retry. ADR-0023.
        var eventSequence = await AgentEventLog.NextSequenceAsync(db, candidate.RunId, cancellationToken);
        AgentEventLog.Append(
            db,
            candidate.RunId,
            eventSequence,
            AgentEventNames.RunLeased,
            AgentEventSource.Observed,
            now,
            new
            {
                runId = candidate.RunId,
                attemptId = candidate.AttemptId,
                workerId,
                leaseId = lease.LeaseId,
                leaseEpoch = lease.LeaseEpoch,
                state = run.State.ToString(),
                version = run.Version,
                expiresAt = lease.ExpiresAt,
            });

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
    }

    private async Task<LeaseClaim.GatewayFailure> GatewayFailureAsync(
        AgentRunRecord candidate,
        LeaseRecord lease,
        string detail,
        CancellationToken cancellationToken)
    {
        await using var failureTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        lease.EndedAt = lease.ExpiresAt;

        var run = candidate.ToDomain();
        if (run.TryTransition(AgentRunState.Pending, lease.ExpiresAt))
        {
            candidate.State = run.State;
            candidate.Version = run.Version;
            candidate.LeaseEpoch = run.LeaseEpoch;
        }

        await db.SaveChangesAsync(cancellationToken);
        await failureTransaction.CommitAsync(cancellationToken);
        return new LeaseClaim.GatewayFailure(detail);
    }

    public async Task<LeaseHeartbeatResult> HeartbeatAsync(
        string workerId,
        long leaseId,
        long leaseEpoch,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leaseId);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var runId = await FindRunIdAsync(leaseId, cancellationToken);
        if (runId is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return LeaseHeartbeatResult.Refused(LeaseFence.Lapsed);
        }

        var run = await LockRunAsync(runId.Value, cancellationToken);
        var leaseRecord = await LockLeaseAsync(leaseId, cancellationToken);
        if (run is null || leaseRecord is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return LeaseHeartbeatResult.Refused(LeaseFence.Lapsed);
        }

        var fence = leaseRecord.ToDomain().CheckWrite(run.LeaseEpoch, workerId, leaseEpoch, now);
        if (fence != LeaseFence.Accepted)
        {
            // A refused beat never extends anything: that is what would let a partitioned worker
            // keep a run it no longer owns. A lapsed lease is closed here so its run becomes
            // claimable without waiting for the next claim's sweep. SPEC §11.3.
            if (fence == LeaseFence.Lapsed && leaseRecord.EndedAt is null)
            {
                leaseRecord.EndedAt = leaseRecord.ExpiresAt;
                RequeueIfNeverStarted(run, now);
                await db.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return LeaseHeartbeatResult.Refused(fence);
        }

        var renewed = leaseRecord.ToDomain().Renew(now, options.Value.LeaseDuration);
        leaseRecord.ExpiresAt = renewed.ExpiresAt;
        leaseRecord.HeartbeatAt = renewed.HeartbeatAt;

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return LeaseHeartbeatResult.Renewed(renewed);
    }

    public async Task<LeaseReleaseResult> ReleaseAsync(
        string workerId,
        long leaseId,
        long leaseEpoch,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leaseId);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var runId = await FindRunIdAsync(leaseId, cancellationToken);
        if (runId is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new LeaseReleaseResult(LeaseReleaseOutcome.LeaseNotFound, null);
        }

        var run = await LockRunAsync(runId.Value, cancellationToken);
        var leaseRecord = await LockLeaseAsync(leaseId, cancellationToken);
        if (run is null || leaseRecord is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new LeaseReleaseResult(LeaseReleaseOutcome.LeaseNotFound, null);
        }

        // Ownership is judged before liveness so a stranger learns nothing about the run, and a
        // stale epoch is refused rather than treated as a release it did not make. SPEC §11.3.
        if (leaseRecord.WorkerId != workerId)
        {
            await transaction.CommitAsync(cancellationToken);
            return new LeaseReleaseResult(LeaseReleaseOutcome.WrongWorker, leaseRecord.ToDomain());
        }

        if (leaseEpoch != run.LeaseEpoch || leaseRecord.LeaseEpoch != run.LeaseEpoch)
        {
            await transaction.CommitAsync(cancellationToken);
            return new LeaseReleaseResult(LeaseReleaseOutcome.StaleEpoch, leaseRecord.ToDomain());
        }

        if (leaseRecord.EndedAt is not null)
        {
            // Releasing twice is the same intent, so a shutdown that cannot know whether it already
            // released is not an error. SPEC §16.4.
            await transaction.CommitAsync(cancellationToken);
            return new LeaseReleaseResult(LeaseReleaseOutcome.AlreadyEnded, leaseRecord.ToDomain());
        }

        leaseRecord.EndedAt = now;
        RequeueIfNeverStarted(run, now);

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new LeaseReleaseResult(LeaseReleaseOutcome.Released, leaseRecord.ToDomain());
    }

    /// <summary>
    /// Ends every lease whose expiry has passed and returns a run that never left <c>Starting</c> to
    /// the queue. Locks are taken run-then-lease, the order every other operation uses, and a row
    /// another transaction already holds is skipped — that transaction is doing this same work.
    /// ADR-0021.
    /// </summary>
    private async Task ExpireLapsedLeasesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The candidate ids are read without locks first. Locking the lease rows up front would let
        // this transaction hold a lease lock while waiting for a run lock the other holder is
        // waiting on, which is the deadlock the fixed ordering exists to avoid.
        var lapsed = await db.Leases
            .AsNoTracking()
            .Where(l => l.EndedAt == null && l.ExpiresAt <= now)
            .OrderBy(l => l.RunId)
            .ThenBy(l => l.LeaseId)
            .Select(l => new LeasePair(l.LeaseId, l.RunId))
            .ToListAsync(cancellationToken);

        var expired = 0;

        foreach (var candidate in lapsed)
        {
            var run = await LockRunAsync(candidate.RunId, cancellationToken);
            await LockLeaseAsync(candidate.LeaseId, cancellationToken);

            // Re-read after locking: another transaction may have renewed or ended it meanwhile.
            var lease = await db.Leases.FirstOrDefaultAsync(l => l.LeaseId == candidate.LeaseId, cancellationToken);
            if (run is null || lease is null || lease.EndedAt is not null || lease.ExpiresAt > now)
            {
                continue;
            }

            // The lease lapsed at its expiry, not at the moment this sweep noticed, so the record
            // says when it actually stopped being held.
            lease.EndedAt = lease.ExpiresAt;
            RequeueIfNeverStarted(run, now);
            expired++;
        }

        if (expired == 0)
        {
            return;
        }

        await db.SaveChangesAsync(cancellationToken);

        // Guarded because this logs on every claim that swept something, and the argument would
        // otherwise be boxed into a params array even when Information is filtered out.
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Expired {Count} lapsed lease(s) and returned any run that never started to the queue.",
                expired);
        }
    }

    /// <summary>
    /// Returns a run to <c>Pending</c> when its lease ends before the worker ever left
    /// <c>Starting</c>. Nothing was provisioned, so the next claim reuses the same run at a higher
    /// epoch rather than spending the attempt on a run that never ran. A run past <c>Starting</c> is
    /// left alone: it may have done work, so only the reconciler may end it, and no component
    /// produces one yet. SPEC §11.3, ADR-0021.
    /// </summary>
    /// <remarks>
    /// This is the one state change in this service that writes no event: the vocabulary
    /// (<see cref="AgentEventNames"/>) has no name for a requeue, and inventing one is a SPEC change.
    /// It is recorded as a deliberate gap in ADR-0023 and §27 rather than emitted under a name that
    /// does not exist (SPEC §16.3). SPEC §11.3, ADR-0021, ADR-0023.
    /// </remarks>
    private static void RequeueIfNeverStarted(AgentRunRecord runRecord, DateTimeOffset now)
    {
        if (runRecord.State != AgentRunState.Starting)
        {
            return;
        }

        var run = runRecord.ToDomain();
        if (!run.TryTransition(AgentRunState.Pending, now))
        {
            return;
        }

        runRecord.State = run.State;
        runRecord.Version = run.Version;
    }

    private async Task<long?> FindRunIdAsync(long leaseId, CancellationToken cancellationToken) =>
        await db.Leases
            .AsNoTracking()
            .Where(l => l.LeaseId == leaseId)
            .Select(l => l.RunId)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<AgentRunRecord?> LockRunAsync(long runId, CancellationToken cancellationToken)
    {
        var rows = await db.AgentRuns
            .FromSql($"""SELECT * FROM control_plane.agent_runs WHERE "RunId" = {runId} FOR UPDATE""")
            .ToListAsync(cancellationToken);

        return rows.Count == 0 ? null : rows[0];
    }

    private async Task<LeaseRecord?> LockLeaseAsync(long leaseId, CancellationToken cancellationToken)
    {
        var rows = await db.Leases
            .FromSql($"""SELECT * FROM control_plane.leases WHERE "LeaseId" = {leaseId} FOR UPDATE""")
            .ToListAsync(cancellationToken);

        return rows.Count == 0 ? null : rows[0];
    }

    private void LogSequenceCollision(DbUpdateException exception, string workerId)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(exception, "Retrying a lease claim for worker {WorkerId} after an event sequence collision.", workerId);
        }
    }
}
