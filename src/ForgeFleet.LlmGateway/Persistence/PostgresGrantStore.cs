using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.LlmGateway.Persistence;

/// <summary>
/// The production grant store: every read-modify-write runs in one transaction that locks the
/// grant's row, so two Gateway instances cannot both act on a stale view. This is what makes the
/// Gateway safe to run behind a load balancer, and it is why the store interface exists at all.
/// SPEC §15.2, LLM-01.
/// </summary>
/// <remarks>
/// An in-flight request is a row in <c>llm_grant_claims</c> with its own expiry, not a counter on
/// the grant. A counter can only be released by the process that took it, so a crash leaks the
/// slot forever; a lease expires on its own, and the claiming transaction prunes expired rows
/// before it counts, so recovery needs no separate reaper. A live request renews its lease on a
/// heartbeat so an honest long request is never killed. The rule for "how many are live" is
/// <see cref="InFlightLeaseSet"/>, so it is unit-tested without a database. ADR-0012.
/// <para>
/// The same row also records the budget the request reserved, so a reservation has the lifetime of
/// the slot that holds it instead of living on the grant row with no expiry. Every path that frees
/// a slot — settle, end, or prune of an abandoned claim — releases exactly the amount the row still
/// records, in the transaction that already holds the grant lock. ADR-0015.
/// </para>
/// <para>
/// The two lifetimes are not the same length. A lapsed lease frees the concurrency slot at once,
/// because no renewal can revive it, but the reservation is held until <c>LapsedHoldDuration</c>
/// past that expiry: the request behind a lapsed lease may still be running and may still settle,
/// and returning its budget at the lease deadline would drop spend the provider reports. Only a
/// claim that no one settled, charged, or renewed for the whole hold is presumed abandoned and
/// released. ADR-0017.
/// </para>
/// </remarks>
public sealed class PostgresGrantStore(
    IDbContextFactory<GrantDbContext> contextFactory,
    GrantLeaseOptions leaseOptions) : IGrantStore
{
    public async Task RegisterAsync(
        ModelAccessGrant grant,
        RunBudgetState budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grant);

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var ledgerKey = grant.Scope == GrantScope.Finalization
            ? await FindLedgerKeyAsync(db, grant, cancellationToken).ConfigureAwait(false)
            : grant.TokenHash;

        // Attaching to a ledger another credential already opened must not redefine that ledger. The
        // attempt's budget limits and accounting were fixed when it was minted; a finalization
        // credential only brings its own token, its own request allowance, and the right to spend the
        // reserve. Re-upserting here would let a mint that asks for smaller limits shrink them.
        // SPEC §15.2, ADR-0018.
        if (ledgerKey == grant.TokenHash)
        {
            // A repeat registration for the same attempt replaces the row, and doing it as one
            // statement keeps a retried mint from racing itself. `Update` would emit an UPDATE and
            // fail when the row does not exist yet, so this is an explicit upsert. Accounting
            // counters are not reset and live claims are left untouched, so a retried mint cannot
            // free a slot in use.
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO llm_gateway.llm_grants (
                    "TokenHash", "AttemptId", "AllowedModels", "ExpiresAt", "RevokedAt",
                    "RequestLimit", "MaxConcurrentRequests", "RequestsUsed",
                    "InputLimit", "OutputLimit",
                    "ReservedFinalizationInput", "ReservedFinalizationOutput",
                    "ActualInputTokens", "ActualOutputTokens", "ActualRequests",
                    "OutstandingInputReservations", "OutstandingOutputReservations",
                    "OutstandingRequestReservations", "UnknownInputTokens", "UnknownOutputTokens")
                VALUES (
                    {ledgerKey}, {grant.AttemptId}, {string.Join(',', grant.AllowedModels.Order(StringComparer.Ordinal))},
                    {grant.ExpiresAt}, {grant.RevokedAt}, {grant.RequestLimit}, {grant.MaxConcurrentRequests}, 0,
                    {budget.InputLimit}, {budget.OutputLimit},
                    {budget.ReservedFinalizationInput}, {budget.ReservedFinalizationOutput},
                    {budget.ActualInputTokens}, {budget.ActualOutputTokens}, {budget.ActualRequests},
                    {budget.OutstandingInputReservations}, {budget.OutstandingOutputReservations},
                    {budget.OutstandingRequestReservations}, {budget.UnknownInputTokens}, {budget.UnknownOutputTokens})
                ON CONFLICT ("TokenHash") DO UPDATE SET
                    "AttemptId" = EXCLUDED."AttemptId",
                    "AllowedModels" = EXCLUDED."AllowedModels",
                    "ExpiresAt" = EXCLUDED."ExpiresAt",
                    "RevokedAt" = EXCLUDED."RevokedAt",
                    "RequestLimit" = EXCLUDED."RequestLimit",
                    "MaxConcurrentRequests" = EXCLUDED."MaxConcurrentRequests",
                    "InputLimit" = EXCLUDED."InputLimit",
                    "OutputLimit" = EXCLUDED."OutputLimit",
                    "ReservedFinalizationInput" = EXCLUDED."ReservedFinalizationInput",
                    "ReservedFinalizationOutput" = EXCLUDED."ReservedFinalizationOutput"
                """,
                cancellationToken).ConfigureAwait(false);
        }

        // The credential is the presented token, separate from the grant it spends, and it points at
        // the ledger resolved above. Revocation state lives on the grant row, so the credential's own
        // RevokedAt is only a mirror used to find rows to withdraw on the cheap. The request counters
        // are per credential, and a re-registration must not reset what this credential already
        // spent, so the upsert leaves "RequestsUsed" alone. SPEC LLM-04, §15.2, ADR-0018, ADR-0019.
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO llm_gateway.llm_grant_credentials (
                "TokenHash", "TokenHashOfGrant", "Scope", "RequestLimit", "RequestsUsed", "RevokedAt")
            VALUES ({grant.TokenHash}, {ledgerKey}, {grant.Scope.ToString()}, {grant.RequestLimit}, 0, {grant.RevokedAt})
            ON CONFLICT ("TokenHash") DO UPDATE SET
                "TokenHashOfGrant" = EXCLUDED."TokenHashOfGrant",
                "Scope" = EXCLUDED."Scope",
                "RequestLimit" = EXCLUDED."RequestLimit",
                "RevokedAt" = EXCLUDED."RevokedAt"
            """,
            cancellationToken).ConfigureAwait(false);

        // A fresh finalization mint supersedes the attempt's earlier finalization credential: a pull that
        // retries after its delivery commit collided mints again, and two live finalization credentials
        // would each carry an allowance and, summed below, widen the request ceiling. Withdrawing the
        // earlier one first keeps "one live finalization credential per attempt" true, so the pull can
        // re-mint on a retry without compounding the ceiling. SPEC §15.2, §16.4, ADR-0019, ADR-0026.
        if (grant.Scope == GrantScope.Finalization)
        {
            await db.Database.ExecuteSqlAsync(
                $"""
                UPDATE llm_gateway.llm_grant_credentials
                SET "RevokedAt" = {grant.ExpiresAt}
                WHERE "TokenHashOfGrant" = {ledgerKey}
                  AND "Scope" = {GrantScope.Finalization.ToString()}
                  AND "TokenHash" <> {grant.TokenHash}
                  AND "RevokedAt" IS NULL
                """,
                cancellationToken).ConfigureAwait(false);
        }

        // The grant row's RequestLimit is the attempt-wide ceiling on requests: the sum of the live
        // credentials' own allowances, so ordinary plus finalization is still the attempt's limit and
        // neither can exceed it. Summing only live credentials makes a superseded finalization allowance
        // stop counting and a retried mint idempotent. SPEC §15.2, ADR-0019.
        await db.Database.ExecuteSqlAsync(
            $"""
            UPDATE llm_gateway.llm_grants AS g
            SET "RequestLimit" = COALESCE((
                SELECT SUM(c."RequestLimit")
                FROM llm_gateway.llm_grant_credentials c
                WHERE c."TokenHashOfGrant" = g."TokenHash" AND c."RevokedAt" IS NULL), g."RequestLimit")
            WHERE g."TokenHash" = {ledgerKey}
            """,
            cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<GrantSnapshot?> FindAsync(string tokenHash, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var credential = await db.Credentials
            .AsNoTracking()
            .SingleOrDefaultAsync(c => c.TokenHash == tokenHash, cancellationToken)
            .ConfigureAwait(false);

        if (credential is null)
        {
            return null;
        }

        var record = await db.Grants
            .AsNoTracking()
            .SingleOrDefaultAsync(g => g.TokenHash == credential.TokenHashOfGrant, cancellationToken)
            .ConfigureAwait(false);

        if (record is null)
        {
            return null;
        }

        // Expired claims are returned too; they are inert because liveness is decided against the
        // caller's clock. That keeps the store from owning a clock of its own.
        // Claims are keyed by the grant, not by whichever credential is making this call, so a
        // finalization request is counted against the same concurrency cap as ordinary work.
        // SPEC §15.2, ADR-0018.
        var claims = await db.Claims
            .AsNoTracking()
            .Where(c => c.TokenHash == credential.TokenHashOfGrant)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return Snapshot(record, credential, claims);
    }

    public async Task<RequestClaim> TryBeginRequestAsync(
        string tokenHash,
        DateTimeOffset now,
        long inputTokens,
        long outputTokens,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var credential = await LockCredentialAsync(db, tokenHash, cancellationToken).ConfigureAwait(false);
        var record = credential is null
            ? null
            : await LockAsync(db, credential.TokenHashOfGrant, cancellationToken).ConfigureAwait(false);

        if (credential is null || record is null)
        {
            return RequestClaim.Deny(ModelAccessDenial.TokenUnknown);
        }

        // Claims belong to the grant, so both credentials see the same slots. Prune abandoned ones in
        // the same locked transaction that takes the slot. A claim stops counting against the
        // concurrency cap the moment its lease passes; its reservation is returned only once the
        // longer hold past that lease has passed, so a request that is still running can still settle
        // what it reserved. The grant row is already locked, so this is a single atomic
        // read-modify-write rather than a read here and a write elsewhere, with no separate reaper.
        // SPEC §15.2, ADR-0012, ADR-0015, ADR-0017.
        var grantHash = credential.TokenHashOfGrant;
        await PruneAbandonedClaimsAsync(
            db, record, grantHash, now, leaseOptions.LapsedHoldDuration, cancellationToken).ConfigureAwait(false);

        var live = await db.Claims
            .AsNoTracking()
            .Where(c => c.TokenHash == grantHash)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var leases = live.ToLeaseSet();

        // Admission is decided against the credential that presented the request, not the grant row:
        // revocation is per credential, so a finalization token must stay usable after the ordinary
        // one is withdrawn for the transition to finalizing. The request counters are per credential
        // too, which is what lets a finalization credential spend its own allowance after ordinary
        // work has exhausted the ordinary one. The attempt-wide ceiling is still the grant row's, and
        // it is checked below as a second condition. SPEC §15.2, ADR-0018, ADR-0019.
        var decision = record
            .ToGrant()
            .WithCredential(
                credential.TokenHash,
                Enum.Parse<GrantScope>(credential.Scope),
                credential.RequestLimit,
                credential.RevokedAt)
            .EvaluateAnyModel(now, credential.RequestsUsed, leases.LiveCountAt(now));

        if (!decision.IsAllowed)
        {
            // Persist the prune even though this claim is refused: otherwise an abandoned claim's
            // released reservation would be rolled back with the refusal, and the attempt would
            // stay starved until some later claim happened to succeed. SPEC §15.2, ADR-0015.
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return RequestClaim.Deny(decision.Denial);
        }

        // Neither credential may take the attempt past its overall request ceiling, which is the sum
        // of the credentials' allowances. Per-credential counting alone would let ordinary and
        // finalization each spend their own cap and together exceed the attempt. The credential
        // check above reports its own cap; this one is the ceiling both share, which is the same
        // rule the budget counters get from "one ledger, no budget beyond the overall hard limit".
        // SPEC §15.2, ADR-0019.
        if (record.RequestsUsed >= record.RequestLimit)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return RequestClaim.Deny(ModelAccessDenial.RequestLimitReached);
        }

        var claimId = Guid.NewGuid().ToString("n");

        // Reserve in the claiming transaction, not in a separate call afterwards: the claim then
        // owns the reservation from the start and its expiry can return it. A refusal here leaves
        // no claim and no counter behind, so a request that cannot fit costs nothing. Whether the
        // finalization reserve is reachable is decided by the credential's scope, not by the caller,
        // so an ordinary token cannot spend the budget held back for finalization. SPEC §15.2,
        // ADR-0018.
        var budget = record.ToBudget().TryReserve(
            inputTokens, outputTokens, credential.Scope == nameof(GrantScope.Finalization));
        if (!budget.IsAllowed)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return RequestClaim.Deny(ModelAccessDenial.BudgetExhausted);
        }

        record.Apply(budget.Next);
        record.RequestsUsed++;

        // The credential's own counter is what admission checks, so it moves with the claim as well.
        // The claim row is what a later settle or release can attribute spend to, which is why the
        // counter lives on the credential rather than on the request. SPEC §15.2, ADR-0019.
        credential.RequestsUsed++;
        db.Claims.Add(new GrantClaimRecord
        {
            ClaimId = claimId,
            TokenHash = grantHash,
            ExpiresAt = now.Add(leaseOptions.LeaseDuration),
            ReservedInput = inputTokens,
            ReservedOutput = outputTokens,
            ReservedRequests = 1,
        });

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return RequestClaim.Allow(claimId, budget.Next);
    }

    public async Task<bool> RenewRequestAsync(
        string tokenHash,
        string claimId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        // One conditional UPDATE: the claim is extended only if it is still live, so "is it live"
        // and "extend it" are atomic. A renewal that arrives after the lease expired cannot revive
        // a slot another request may already hold. SPEC §15.2, ADR-0012.
        var expiresAt = now.Add(leaseOptions.LeaseDuration);
        var affected = await db.Claims
            .Where(c => c.ClaimId == claimId && c.TokenHash == tokenHash && c.ExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.ExpiresAt, expiresAt), cancellationToken)
            .ConfigureAwait(false);

        return affected > 0;
    }

    public async Task EndRequestAsync(string tokenHash, string claimId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var credential = await LockCredentialAsync(db, tokenHash, cancellationToken).ConfigureAwait(false);
        var record = credential is null
            ? null
            : await LockAsync(db, credential.TokenHashOfGrant, cancellationToken).ConfigureAwait(false);
        var claim = record is null
            ? null
            : await FindClaimAsync(db, credential!.TokenHashOfGrant, claimId, cancellationToken).ConfigureAwait(false);

        // Releasing a claim that is already gone is a no-op, which is what makes this safe on every
        // path, including a cancelled request, a repeated delivery, and after a settle that already
        // consumed the row. When the row is still there it holds a reservation that was never
        // settled, so ending it returns that budget as well as the slot. SPEC §15.2, ADR-0015.
        if (record is not null && claim is not null)
        {
            record.Apply(record.ToBudget().ReleaseReservation(
                claim.ReservedInput,
                claim.ReservedOutput,
                claim.ReservedRequests));
            db.Claims.Remove(claim);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SettleAsync(
        string tokenHash,
        string claimId,
        long? actualInputTokens,
        long? actualOutputTokens,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var credential = await LockCredentialAsync(db, tokenHash, cancellationToken).ConfigureAwait(false);
        var record = credential is null
            ? null
            : await LockAsync(db, credential.TokenHashOfGrant, cancellationToken).ConfigureAwait(false);
        var claim = record is null
            ? null
            : await FindClaimAsync(db, credential!.TokenHashOfGrant, claimId, cancellationToken).ConfigureAwait(false);

        // The amounts reconciled are the ones the claim row recorded, never caller-supplied ones, so
        // settle and expiry release exactly what was reserved. Removing the row here is what stops a
        // later prune from returning budget for a request that really did run. A missing row means
        // the reservation was already returned and there is nothing left to reconcile.
        // SPEC §15.2, LLM-03, ADR-0015.
        if (record is not null && claim is not null)
        {
            record.Apply(record.ToBudget().Settle(
                claim.ReservedInput,
                claim.ReservedOutput,
                claim.ReservedRequests,
                actualInputTokens,
                actualOutputTokens));
            db.Claims.Remove(claim);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ChargeReservedAsync(
        string tokenHash,
        string claimId,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var credential = await LockCredentialAsync(db, tokenHash, cancellationToken).ConfigureAwait(false);
        var record = credential is null
            ? null
            : await LockAsync(db, credential.TokenHashOfGrant, cancellationToken).ConfigureAwait(false);
        var claim = record is null
            ? null
            : await FindClaimAsync(db, credential!.TokenHashOfGrant, claimId, cancellationToken).ConfigureAwait(false);

        // The provider was handed this request, so the reservation it held is the conservative
        // estimate of what was billed and is charged rather than returned. A missing row means the
        // claim was already settled, charged, or pruned as expired, so there is nothing left to
        // charge. SPEC §15.2, LLM-03, LLM-04, ADR-0016.
        if (record is not null && claim is not null)
        {
            record.Apply(record.ToBudget().ChargeReserved(
                claim.ReservedInput,
                claim.ReservedOutput,
                claim.ReservedRequests));
            db.Claims.Remove(claim);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ExtendBudgetAsync(
        string attemptId,
        long inputTokenLimit,
        long outputTokenLimit,
        int requestLimit,
        int maxConcurrentRequests,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var grants = await db.Grants
            .FromSql($"""
                SELECT * FROM llm_gateway.llm_grants
                WHERE "AttemptId" = {attemptId} AND "RevokedAt" IS NULL
                ORDER BY "TokenHash"
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (grants.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        foreach (var grant in grants)
        {
            var budget = grant.ToBudget();
            var committedInput = budget.ActualInputTokens + budget.UnknownInputTokens + budget.OutstandingInputReservations;
            var committedOutput = budget.ActualOutputTokens + budget.UnknownOutputTokens + budget.OutstandingOutputReservations;
            var committedRequests = budget.ActualRequests + budget.OutstandingRequestReservations;

            if (inputTokenLimit < committedInput
                || outputTokenLimit < committedOutput
                || requestLimit < committedRequests)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            grant.InputLimit = inputTokenLimit;
            grant.OutputLimit = outputTokenLimit;
            grant.RequestLimit = requestLimit;
            grant.MaxConcurrentRequests = maxConcurrentRequests;

            var credentials = await db.Credentials
                .Where(c => c.TokenHashOfGrant == grant.TokenHash
                    && c.Scope == GrantScope.Ordinary.ToString())
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var credential in credentials)
            {
                credential.RequestLimit = requestLimit;
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<RevokeOutcome> RevokeAsync(
        string attemptId,
        GrantScope? scope,
        DateTimeOffset revokedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attemptId);

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        // Whether the attempt has any grant row at all, before this call touches anything. An attempt
        // that never minted is "not found"; one that minted and was already fully withdrawn is found
        // with zero live. The caller must not report the second as a failure — "nothing left to revoke"
        // is the desired end state (SPEC §15.2, LLM-04).
        var attemptFound = await db.Grants
            .AnyAsync(g => g.AttemptId == attemptId, cancellationToken)
            .ConfigureAwait(false);

        // Revocation is credential-scoped so the transition to finalizing can withdraw ordinary
        // access while the finalization token remains usable; SPEC §15.2 replaces ordinary access
        // rather than keeping both. A null scope revokes every credential, which is what the hard
        // limit and the operator want. Rows are locked in key order so two revocations cannot
        // deadlock, and a scoped revoke leaves the grant row alone: the ledger, its counters, and any
        // live claim outlive a credential being withdrawn, and the other credential keeps spending
        // them. SPEC LLM-04, ADR-0018.
        var records = await db.Credentials
            .FromSql($"""
                SELECT c.* FROM llm_gateway.llm_grant_credentials c
                JOIN llm_gateway.llm_grants g ON g."TokenHash" = c."TokenHashOfGrant"
                WHERE g."AttemptId" = {attemptId}
                  AND c."RevokedAt" IS NULL
                  AND (CAST({scope?.ToString()} AS character varying(32)) IS NULL
                       OR c."Scope" = {scope?.ToString()})
                ORDER BY c."TokenHash"
                FOR UPDATE OF c
                """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var record in records)
        {
            record.RevokedAt = revokedAt;
        }

        // A revoke that names a scope withdraws only that credential, so the grant row stays live and
        // the other credential keeps working — that is what lets the transition to finalizing end
        // ordinary access without ending the attempt's ability to finalize. A revoke with no scope is
        // the hard limit and the operator withdrawing everything, so the grant row records it too and
        // a later registration cannot resurrect access that was withdrawn. SPEC LLM-04, ADR-0018.
        if (scope is null)
        {
            var grants = await db.Grants
                .FromSql($"""
                    SELECT * FROM llm_gateway.llm_grants
                    WHERE "AttemptId" = {attemptId} AND "RevokedAt" IS NULL
                    ORDER BY "TokenHash"
                    FOR UPDATE
                    """)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var grant in grants)
            {
                grant.RevokedAt = revokedAt;
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return attemptFound
            ? RevokeOutcome.Withdrawn(records.Count)
            : RevokeOutcome.Unknown;
    }

    /// <summary>
    /// The grant row an attempt already spends, so a finalization credential can attach to it rather
    /// than open a second ledger. An ordinary credential is preferred because it is the one minted at
    /// attempt start; if only a finalization credential exists, its own row is reused.
    /// </summary>
    private static async Task<string> FindLedgerKeyAsync(
        GrantDbContext db,
        ModelAccessGrant grant,
        CancellationToken cancellationToken)
    {
        var existing = await db.Grants
            .Where(g => g.AttemptId == grant.AttemptId && g.RevokedAt == null)
            .OrderByDescending(g => g.ExpiresAt)
            .ThenByDescending(g => g.TokenHash)
            .Select(g => g.TokenHash)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return existing ?? grant.TokenHash;
    }

    private static async Task<GrantCredentialRecord?> LockCredentialAsync(
        GrantDbContext db,
        string tokenHash,
        CancellationToken cancellationToken) =>
        await db.Credentials
            .FromSql($"""SELECT * FROM llm_gateway.llm_grant_credentials WHERE "TokenHash" = {tokenHash} FOR UPDATE""")
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    private static async Task<GrantRecord?> LockAsync(
        GrantDbContext db,
        string tokenHash,
        CancellationToken cancellationToken) =>
        await db.Grants
            .FromSql($"""SELECT * FROM llm_gateway.llm_grants WHERE "TokenHash" = {tokenHash} FOR UPDATE""")
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    private static async Task<GrantClaimRecord?> FindClaimAsync(
        GrantDbContext db,
        string tokenHash,
        string claimId,
        CancellationToken cancellationToken) =>
        await db.Claims
            .SingleOrDefaultAsync(c => c.TokenHash == tokenHash && c.ClaimId == claimId, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Deletes claims whose lease lapsed more than the abandonment hold ago and returns the budget
    /// they still held to the grant row. Called only while the grant row is already locked, so the
    /// release and the delete are one atomic step. A claim that settled, was charged, or was ended
    /// removed its own row and is therefore never released twice here.
    /// </summary>
    /// <remarks>
    /// A lapsed lease is deliberately not enough to release a reservation. A claim stops counting
    /// against the concurrency cap the moment <see cref="GrantClaimRecord.ExpiresAt"/> passes, and a
    /// renewal after that point is refused, so the slot is already reclaimed without the row being
    /// deleted — <see cref="InFlightLeaseSet"/> derives liveness from the expiry. But the request
    /// behind a lapsed lease may still be running: a beat can be missed or throw while the provider
    /// is still generating. Its eventual settle or charge must find the reservation before it can be
    /// spent, so the row is left in place, inert, until a second and longer deadline — the lease
    /// expiry plus <see cref="GrantLeaseOptions.LapsedHoldDuration"/>. Only then is it presumed
    /// abandoned and returned. The invariant is that a reservation is released only when nothing can
    /// later report usage for it. SPEC §15.2, ADR-0012, ADR-0015, ADR-0017.
    /// </remarks>
    private static async Task PruneAbandonedClaimsAsync(
        GrantDbContext db,
        GrantRecord record,
        string tokenHash,
        DateTimeOffset now,
        TimeSpan lapsedHold,
        CancellationToken cancellationToken)
    {
        // The hold deadline is computed here rather than in the query: `ExpiresAt.Add(...)` has no
        // SQL translation, and the cutoff is a single instant the row's expiry is compared against.
        var cutoff = now - lapsedHold;
        var abandoned = await db.Claims
            .Where(c => c.TokenHash == tokenHash && c.ExpiresAt <= cutoff)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (abandoned.Count == 0)
        {
            return;
        }

        record.Apply(abandoned.Aggregate(
            record.ToBudget(),
            (state, claim) => state.ReleaseReservation(
                claim.ReservedInput,
                claim.ReservedOutput,
                claim.ReservedRequests)));
        db.Claims.RemoveRange(abandoned);
    }

    private static GrantSnapshot Snapshot(
        GrantRecord record,
        GrantCredentialRecord credential,
        IEnumerable<GrantClaimRecord> claims) => new()
        {
            // The grant carries the scope and request allowance of the credential that presented it,
            // so the caller's admission decision and reservation both see the token it actually used.
            // The hash is this credential's, not the grant row's, which is what keeps two tokens on
            // one ledger distinguishable. SPEC §15.2, ADR-0018, ADR-0019.
            Grant = record.ToGrant().WithCredential(
                credential.TokenHash,
                Enum.Parse<GrantScope>(credential.Scope),
                credential.RequestLimit,
                credential.RevokedAt),
            Budget = record.ToBudget(),
            CredentialRequestsUsed = credential.RequestsUsed,
            RequestsUsed = record.RequestsUsed,
            InFlight = claims.ToLeaseSet(),
        };
}
