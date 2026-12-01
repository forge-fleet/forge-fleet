using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace ForgeFleet.LlmGateway.Persistence;

/// <summary>
/// The Gateway's storage: one table of issued grants and their accounting. Kept deliberately small
/// — request state belongs here, not in the process, because any instance may serve the next call.
/// SPEC §15.2.
/// </summary>
public sealed class GrantDbContext(DbContextOptions<GrantDbContext> options) : DbContext(options)
{
    public DbSet<GrantRecord> Grants => Set<GrantRecord>();

    /// <summary>
    /// Schema For this service's tables and its own migration history. Every service owns a
    /// schema in one shared database, so two contexts never write the same history table — the
    /// collision would otherwise let one service's rollback see another's rows. SPEC §10.
    /// </summary>
    public const string Schema = "llm_gateway";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        var grant = modelBuilder.Entity<GrantRecord>();
        grant.ToTable("llm_grants");
        grant.HasKey(g => g.TokenHash);
        grant.Property(g => g.TokenHash).HasMaxLength(64);
        grant.Property(g => g.AttemptId).HasMaxLength(200).IsRequired();
        grant.Property(g => g.AllowedModels).HasMaxLength(1_000).IsRequired();

        // Revocation and expiry sweeps look rows up by attempt, not by token.
        grant.HasIndex(g => g.AttemptId);
    }
}
