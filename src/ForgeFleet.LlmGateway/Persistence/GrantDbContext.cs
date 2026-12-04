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
    /// The issued credentials for each grant. Two credentials over one grant row is how an attempt
    /// has an ordinary token and a finalization token that share one ledger. SPEC §15.2, ADR-0018.
    /// </summary>
    public DbSet<GrantCredentialRecord> Credentials => Set<GrantCredentialRecord>();

    public DbSet<GrantClaimRecord> Claims => Set<GrantClaimRecord>();

    public DbSet<UsageRecord> Usage => Set<UsageRecord>();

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

        // Credentials are looked up by the presented token's hash, which is the only thing a request
        // carries. The row holds the scope so one attempt can have an ordinary credential and a
        // finalization credential that share the grant's budget. Cascading from the grant keeps a
        // credential from outliving the ledger it spends. SPEC §15.2, ADR-0018.
        var credential = modelBuilder.Entity<GrantCredentialRecord>();
        credential.ToTable("llm_grant_credentials");
        credential.HasKey(c => c.TokenHash);
        credential.Property(c => c.TokenHash).HasMaxLength(64);
        credential.Property(c => c.TokenHashOfGrant).HasMaxLength(64).IsRequired();
        credential.Property(c => c.Scope).HasConversion<string>().HasMaxLength(32);
        credential.HasIndex(c => c.TokenHashOfGrant);
        credential
            .HasOne<GrantRecord>()
            .WithMany()
            .HasForeignKey(c => c.TokenHashOfGrant)
            .OnDelete(DeleteBehavior.Cascade);

        // Live request slots, one row per claim. A row disappearing means the slot is free, so a
        // claim whose owner dies is cleaned up by deleting expired rows rather than by decrementing
        // a counter the owner no longer exists to decrement. The index on expiry is what the sweep
        // and the per-claim lookup both use. ADR-0012.
        var claim = modelBuilder.Entity<GrantClaimRecord>();
        claim.ToTable("llm_grant_claims");
        claim.HasKey(c => c.ClaimId);
        claim.Property(c => c.ClaimId).HasMaxLength(64);
        claim.Property(c => c.TokenHash).HasMaxLength(64).IsRequired();
        claim.Property(c => c.ExpiresAt).IsRequired();
        claim.HasIndex(c => new { c.TokenHash, c.ExpiresAt });
        claim
            .HasOne<GrantRecord>()
            .WithMany()
            .HasForeignKey(c => c.TokenHash)
            .OnDelete(DeleteBehavior.Cascade);

        // Metering evidence outlives the grant it came from, so this table has no foreign key to
        // the grant and is retained independently of revocation or token expiry. The index is what
        // turns "usage for this attempt" into a lookup. SPEC LLM-05.
        var usage = modelBuilder.Entity<UsageRecord>();
        usage.ToTable("llm_usage_records");
        usage.HasKey(u => u.Id);
        usage.Property(u => u.Id).UseIdentityAlwaysColumn();
        usage.Property(u => u.AttemptId).HasMaxLength(200).IsRequired();
        usage.Property(u => u.RequestId).HasMaxLength(64).IsRequired();
        usage.Property(u => u.Model).HasMaxLength(200).IsRequired();
        usage.Property(u => u.Status).HasConversion<string>().HasMaxLength(32);
        usage.HasIndex(u => new { u.AttemptId, u.Id });
    }
}
