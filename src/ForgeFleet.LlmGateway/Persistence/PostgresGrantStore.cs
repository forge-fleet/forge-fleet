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

        // Prune expired claims and count the rest in the same locked transaction that takes the
        // slot. A claim whose process died therefore stops counting the moment its lease passes,
        // with no separate reaper. SPEC §15.2, ADR-0012.
        await db.Claims
            .Where(c => c.TokenHash == tokenHash && c.ExpiresAt <= now)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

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
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return RequestClaim.Deny(decision.Denial);
        }

        var claimId = Guid.NewGuid().ToString("n");
        db.Claims.Add(new GrantClaimRecord
        {
            ClaimId = claimId,
            TokenHash = tokenHash,
            ExpiresAt = now.Add(leaseOptions.LeaseDuration),
        });
        record.RequestsUsed++;

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return RequestClaim.Allow(claimId);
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

        // Deleting a claim that is already gone is a no-op, which is what makes release safe on
        // every path, including a cancelled request and a repeated delivery. SPEC §15.2.
        await db.Claims
            .Where(c => c.ClaimId == claimId && c.TokenHash == tokenHash)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<BudgetDecision> TryReserveAsync(
        string tokenHash,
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
            return new BudgetDecision(false, new RunBudgetState());
        }

        var decision = record.ToBudget().TryReserve(inputTokens, outputTokens);
        if (decision.IsAllowed)
        {
            record.Apply(decision.Next);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return decision;
    }

    public async Task SettleAsync(
        string tokenHash,
        long reservedInputTokens,
        long reservedOutputTokens,
        long? actualInputTokens,
        long? actualOutputTokens,
        CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var record = await LockAsync(db, tokenHash, cancellationToken).ConfigureAwait(false);
        if (record is not null)
        {
            record.Apply(record.ToBudget().Settle(
                reservedInputTokens,
                reservedOutputTokens,
                actualInputTokens,
                actualOutputTokens));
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

    private static GrantSnapshot Snapshot(GrantRecord record, IEnumerable<GrantClaimRecord> claims) => new()
    {
        Grant = record.ToGrant(),
        Budget = record.ToBudget(),
        RequestsUsed = record.RequestsUsed,
        InFlight = claims.ToLeaseSet(),
    };
}
