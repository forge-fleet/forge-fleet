using ForgeFleet.Contracts.Llm;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.LlmGateway.Persistence;

/// <summary>
/// Writes metered request records to the shared database. The alternative — a bounded queue on a
/// singleton — looks fine with one instance and silently serves incomplete results behind a load
/// balancer, so this is the only implementation. SPEC LLM-05, AGENTS rule 4, ADR-0011.
/// </summary>
public sealed class PostgresUsageRecorder(IDbContextFactory<GrantDbContext> contextFactory) : IUsageRecorder
{
    public async Task RecordAsync(ModelRequestRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        db.Usage.Add(UsageRecord.FromDomain(record));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ModelRequestRecord>> ReadAsync(
        string attemptId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        // Ordering by the identity column keeps records in the order they were metered, which is
        // what a reader comparing two requests on one attempt expects. The index on AttemptId makes
        // this a lookup rather than a scan as the table grows. SPEC LLM-05.
        var rows = await db.Usage
            .AsNoTracking()
            .Where(u => u.AttemptId == attemptId)
            .OrderBy(u => u.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Select(r => r.ToDomain()).ToArray();
    }
}
