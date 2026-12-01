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
/// The row lock is <c>SELECT … FOR UPDATE</c> on the grant, which serializes exactly the calls that
/// contend for the same attempt and nothing else. The arithmetic itself is <see cref="RunBudgetState"/>
/// and <see cref="ModelAccessGrant"/>, so the rules are the same ones the unit tests exercise.
/// </remarks>
public sealed class PostgresGrantStore(IDbContextFactory<GrantDbContext> contextFactory) : IGrantStore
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
        // row does not exist yet, so this is an explicit upsert.
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO llm_gateway.llm_grants (
                "TokenHash", "AttemptId", "AllowedModels", "ExpiresAt", "RevokedAt",
                "RequestLimit", "MaxConcurrentRequests", "RequestsUsed", "InFlight",
                "InputLimit", "OutputLimit",
                "ReservedFinalizationInput", "ReservedFinalizationOutput",
                "ActualInputTokens", "ActualOutputTokens", "ActualRequests",
                "OutstandingInputReservations", "OutstandingOutputReservations",
                "OutstandingRequestReservations", "UnknownInputTokens", "UnknownOutputTokens")
            VALUES (
                {grant.TokenHash}, {grant.AttemptId}, {string.Join(',', grant.AllowedModels.Order(StringComparer.Ordinal))},
                {grant.ExpiresAt}, {grant.RevokedAt}, {grant.RequestLimit}, {grant.MaxConcurrentRequests}, 0, 0,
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

        return record is null ? null : Snapshot(record);
    }

    public async Task<ModelAccessDecision> TryBeginRequestAsync(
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
            return ModelAccessDecision.Deny(ModelAccessDenial.TokenUnknown);
        }

        var decision = record.ToGrant().EvaluateAnyModel(now, record.RequestsUsed, record.InFlight);
        if (decision.IsAllowed)
        {
            record.RequestsUsed++;
            record.InFlight++;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return decision;
    }

    public async Task EndRequestAsync(string tokenHash, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database
            .BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var record = await LockAsync(db, tokenHash, cancellationToken).ConfigureAwait(false);
        if (record is not null)
        {
            record.InFlight = Math.Max(0, record.InFlight - 1);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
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

    private static GrantSnapshot Snapshot(GrantRecord record) => new()
    {
        Grant = record.ToGrant(),
        Budget = record.ToBudget(),
        RequestsUsed = record.RequestsUsed,
        InFlight = record.InFlight,
    };
}
