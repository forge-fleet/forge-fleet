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

        // A repeat registration for the same hash replaces the row, and doing it as one statement
        // keeps a retried mint from racing itself. `Update` would emit an UPDATE and fail when the
        // row does not exist yet, so this is an explicit upsert. Accounting counters are not reset
        // and live claims are left untouched, so a retried mint cannot free a slot in use.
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
                {grant.TokenHash}, {grant.AttemptId}, {string.Join(',', grant.AllowedModels.Order(StringComparer.Ordinal))},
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

    public async Task<GrantSnapshot?> FindAsync(string tokenHash, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var record = await db.Grants
            .AsNoTracking()
            .SingleOrDefaultAsync(g => g.TokenHash == tokenHash, cancellationToken)
            .ConfigureAwait(false);

        if (record is null)
        {
            return null;
        }

        // Expired claims are returned too; they are inert because liveness is decided against the
        // caller's clock. That keeps the store from owning a clock of its own.
        var claims = await db.Claims
            .AsNoTracking()
            .Where(c => c.TokenHash == tokenHash)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return Snapshot(record, claims);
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

        var record = await LockAsync(db, tokenHash, cancellationToken).ConfigureAwait(false);
        if (record is null)
        {
            return RequestClaim.Deny(ModelAccessDenial.TokenUnknown);
        }

        // Prune abandoned claims, in the same locked transaction that takes the slot. A claim stops
        // counting against the concurrency cap the moment its lease passes; its reservation is
        // returned only once the longer hold past that lease has passed, so a request that is still
        // running can still settle what it reserved. The grant row is already locked, so this is a
        // single atomic read-modify-write rather than a read here and a write elsewhere, with no
        // separate reaper. SPEC §15.2, ADR-0012, ADR-0015, ADR-0017.
        await PruneAbandonedClaimsAsync(
            db, record, tokenHash, now, leaseOptions.LapsedHoldDuration, cancellationToken).ConfigureAwait(false);

        var live = await db.Claims
            .AsNoTracking()
            .Where(c => c.TokenHash == tokenHash)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var leases = live.ToLeaseSet();
        var decision = record
            .ToGrant()
            .EvaluateAnyModel(now, record.RequestsUsed, leases.LiveCountAt(now));

        if (!decision.IsAllowed)
        {
            // Persist the prune even though this claim is refused: otherwise an abandoned claim's
            // released reservation would be rolled back with the refusal, and the attempt would
            // stay starved until some later claim happened to succeed. SPEC §15.2, ADR-0015.
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return RequestClaim.Deny(decision.Denial);
        }

        var claimId = Guid.NewGuid().ToString("n");

        // Reserve in the claiming transaction, not in a separate call afterwards: the claim then
        // owns the reservation from the start and its expiry can return it. A refusal here leaves
        // no claim and no counter behind, so a request that cannot fit costs nothing. SPEC §15.2.
        var budget = record.ToBudget().TryReserve(inputTokens, outputTokens);
        if (!budget.IsAllowed)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return RequestClaim.Deny(ModelAccessDenial.BudgetExhausted);
        }

        record.Apply(budget.Next);
        record.RequestsUsed++;
        db.Claims.Add(new GrantClaimRecord
        {
            ClaimId = claimId,
            TokenHash = tokenHash,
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

        var record = await LockAsync(db, tokenHash, cancellationToken).ConfigureAwait(false);
        var claim = record is null
            ? null
            : await FindClaimAsync(db, tokenHash, claimId, cancellationToken).ConfigureAwait(false);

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

        var record = await LockAsync(db, tokenHash, cancellationToken).ConfigureAwait(false);
        var claim = record is null
            ? null
            : await FindClaimAsync(db, tokenHash, claimId, cancellationToken).ConfigureAwait(false);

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

        var record = await LockAsync(db, tokenHash, cancellationToken).ConfigureAwait(false);
        var claim = record is null
            ? null
            : await FindClaimAsync(db, tokenHash, claimId, cancellationToken).ConfigureAwait(false);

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

    public async Task<bool> RevokeAsync(
        string attemptId,
        DateTimeOffset revokedAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attemptId);

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        // Lock every live row for the attempt so a request cannot claim a slot between the scan
        // and the write. Ordering by key also prevents two concurrent revocations deadlocking.
        var records = await db.Grants
            .FromSql($"""
                SELECT * FROM llm_gateway.llm_grants
                WHERE "AttemptId" = {attemptId} AND "RevokedAt" IS NULL
                ORDER BY "TokenHash"
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var record in records)
        {
            record.RevokedAt = revokedAt;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return records.Count > 0;
    }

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

    private static GrantSnapshot Snapshot(GrantRecord record, IEnumerable<GrantClaimRecord> claims) => new()
    {
        Grant = record.ToGrant(),
        Budget = record.ToBudget(),
        RequestsUsed = record.RequestsUsed,
        InFlight = claims.ToLeaseSet(),
    };
}
