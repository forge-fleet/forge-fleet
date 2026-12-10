using ForgeFleet.ControlPlane.Auth;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Persistence;

/// <summary>
/// PostgreSQL persistence for the Control Plane's run and command state. It derives from
/// <see cref="IdentityDbContext{TUser}"/> so a console user is created, hashed, and checked by ASP.NET Core Identity's
/// <c>UserManager</c> and <c>PasswordHasher</c> rather than a hand-written implementation. SPEC §10, §9.1.
/// </summary>
public sealed class ControlPlaneDbContext(DbContextOptions<ControlPlaneDbContext> options)
    : IdentityDbContext<User>(options)
{
    public DbSet<ProjectRecord> Projects => Set<ProjectRecord>();
    public DbSet<AgentRunRecord> AgentRuns => Set<AgentRunRecord>();
    public DbSet<CommandRecord> Commands => Set<CommandRecord>();
    public DbSet<CommandDeliveryRecord> CommandDeliveries => Set<CommandDeliveryRecord>();
    public DbSet<LeaseRecord> Leases => Set<LeaseRecord>();
    public DbSet<AgentEventRecord> AgentEvents => Set<AgentEventRecord>();
    public DbSet<WorkerRecord> Workers => Set<WorkerRecord>();
    public DbSet<AuditEventRecord> AuditEvents => Set<AuditEventRecord>();
    public DbSet<TaskRecord> Tasks => Set<TaskRecord>();
    public DbSet<TaskRevisionRecord> TaskRevisions => Set<TaskRevisionRecord>();

    /// <summary>
    /// Schema For this service's tables and its own migration history. Every service owns a
    /// schema in one shared database, so two contexts never write the same history table — the
    /// collision would otherwise let one service's rollback see another's rows. SPEC §10.
    /// </summary>
    public const string Schema = "control_plane";

    /// <summary>
    /// The longest identifier the Control Plane accepts for a task, agent, attempt, or idempotency
    /// key. Matched to the Gateway's <c>AttemptId</c> column so the two services agree on what an
    /// attempt id is, and small enough that a btree index row cannot overflow on a unique index.
    /// SPEC §10, §15.1.
    /// </summary>
    public const int MaxIdentifierLength = 200;

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.HasDefaultSchema(Schema);
        // Identity maps its own tables (users, roles, claims, logins, tokens) in this base call. The default schema
        // above applies to them too, so they land in control_plane beside the rest of this service's tables.
        base.OnModelCreating(builder);

        // Identity's passkey support (added in .NET 10) maps a keyless helper type this API never uses; there is no
        // WebAuthn surface here, so it stays out of the model rather than gaining a table nobody reads. ADR-0047.
        builder.Ignore<Microsoft.AspNetCore.Identity.IdentityPasskeyData>();

        // Keep this service's migration history inside its own schema. Without this, two contexts
        // in one database would share public."__EFMigrationsHistory" and each would see the
        // other's rows — a rollback by one service would then reason about the other's history.
        builder.Entity<ProjectRecord>(project =>
        {
            project.ToTable("projects");
            project.HasKey(p => p.ProjectId);
            // A database-generated identity: the id is opaque to callers and only ever compared, never
            // parsed. SPEC §10, ADR-0030.
            project.Property(p => p.ProjectId).UseIdentityByDefaultColumn();
            project.Property(p => p.OwnerActorId).HasMaxLength(MaxIdentifierLength);
            project.Property(p => p.DisplayName).HasMaxLength(MaxIdentifierLength);

            // Membership is the owner lookup, so the index serves "which projects does this actor own"
            // without a scan once a person can own more than one. SPEC §9.1, ADR-0030.
            project.HasIndex(p => p.OwnerActorId);
        });

        // Identity maps its own tables and its own password-hash and normalized-username columns; only the claims a
        // token needs are ours. The username is Identity's UserName, unique through its normalized index. The actor
        // and project are claims the endpoints still prove ownership of, and a project cannot be deleted out from
        // under a credential that names it. SPEC §9.1, ADR-0030, ADR-0047.
        builder.Entity<User>(user =>
        {
            user.ToTable("users");
            user.Property(u => u.ActorId).HasMaxLength(MaxIdentifierLength).IsRequired();
            // A primitive collection, not a scalar mapped to text[]: EF then treats it as the set it is, so a query
            // and a change to it behave like any other collection. SPEC §10.
            user.PrimitiveCollection(u => u.Capabilities);

            user.HasOne<ProjectRecord>()
                .WithMany()
                .HasForeignKey(u => u.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<TaskRecord>(task =>
        {
            task.ToTable("tasks");
            task.HasKey(t => t.TaskId);
            // An intake API mints the id, so it is an integer key rather than an external text identity.
            // SPEC §10, §11.1.
            task.Property(t => t.TaskId).UseIdentityByDefaultColumn();
            task.Property(t => t.State).HasConversion<string>().HasMaxLength(32);
            task.Property(t => t.ProjectId).IsRequired();

            // Every operator read filters on the project and lists newest first, so the index is the
            // project predicate followed by the cursor column in the query's order. SPEC §12.3, ADR-0032.
            task.HasIndex(t => new { t.ProjectId, t.TaskId });

            task.HasOne<ProjectRecord>()
                .WithMany()
                .HasForeignKey(t => t.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<TaskRevisionRecord>(revision =>
        {
            revision.ToTable("task_revisions");
            // A revision is identified by its task and its number, so the composite key makes
            // "revision 1 is one row" a database guarantee: revising inserts the next number rather than
            // overwriting. SPEC §10, §11.1.
            revision.HasKey(r => new { r.TaskId, r.RequirementsRevision });

            // An instruction is untrusted text of arbitrary length and must not be truncated, so it is an
            // unbounded column. SPEC §11.4.
            revision.Property(r => r.Instruction).IsRequired();
            // The URL and branch are bounded identifiers, so they are bounded columns like every other
            // identifier this service stores; a value outside the bound is refused at the edge. SPEC §10.
            revision.Property(r => r.RepositoryUrl).IsRequired().HasMaxLength(MaxIdentifierLength);
            revision.Property(r => r.Branch).IsRequired().HasMaxLength(MaxIdentifierLength);

            // A revision cannot outlive its task.
            revision.HasOne<TaskRecord>()
                .WithMany()
                .HasForeignKey(r => r.TaskId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<AgentRunRecord>(run =>
        {
            run.ToTable("agent_runs");
            run.HasKey(r => r.RunId);
            // A database-generated identity: a run id is ours to mint and only ever compared, so it is a
            // key rather than a name. AttemptId and AgentId stay text because they are external identities
            // this service does not mint. TaskId is a minted key bound to the task revision the run
            // executes, so it is a bigint foreign key just like ProjectId. SPEC §10, ADR-0030.
            run.Property(r => r.RunId).UseIdentityByDefaultColumn();
            run.Property(r => r.State).HasConversion<string>().HasMaxLength(32);
            run.Property(r => r.Outcome).HasConversion<string>().HasMaxLength(32);
            run.Property(r => r.CleanupStatus).HasConversion<string>().HasMaxLength(32);
            run.Property(r => r.TerminationReason).HasConversion<string>().HasMaxLength(48);

            // The concurrency token is a plain long the applier already treats as authoritative,
            // so we guard writes explicitly rather than adding a second, invisible token.
            run.Property(r => r.Version).IsConcurrencyToken();

            // The identifiers are bounded to the same 200 characters the Gateway uses for
            // AttemptId, so an id the Control Plane accepts is one the Gateway can mint a token
            // for, and so a long value is refused by the endpoint rather than failing deep in a
            // btree insert. SPEC §10, §15.1.
            run.Property(r => r.AgentId).HasMaxLength(MaxIdentifierLength);
            run.Property(r => r.AttemptId).HasMaxLength(MaxIdentifierLength);
            run.Property(r => r.CreateIdempotencyKey).HasMaxLength(MaxIdentifierLength);

            // The sealed installation token is base64 of a 12-byte nonce, a 16-byte tag, and the token, plus
            // the format prefix. A GitHub installation token is under 100 characters today, but the format is
            // not ours and its length may change, so the column is generous and bounded rather than exact.
            // The expiry is indexed because the reconciler selects rows whose token may no longer be used.
            // ADR-0039.
            run.Property(r => r.GitHubTokenCiphertext).HasMaxLength(1024);
            run.HasIndex(r => r.GitHubTokenExpiresAt).HasFilter("\"GitHubTokenExpiresAt\" IS NOT NULL");

            // A second create for the same attempt must fail in the database, not race in the
            // endpoint: a run is one attempt's execution, so at most one run exists per attempt.
            run.HasIndex(r => r.AttemptId).IsUnique();

            // A run's instruction, branch, and repository are the revision snapshot it was created from,
            // never a live read of the task. They are required because every run is now bound to a
            // revision; the migration backfills them before tightening. SPEC §11.1, §11.4.
            run.Property(r => r.RepositoryUrl).IsRequired().HasMaxLength(MaxIdentifierLength);
            run.Property(r => r.Branch).IsRequired().HasMaxLength(MaxIdentifierLength);
            run.Property(r => r.Instruction).IsRequired();

            // A revision is executed at most once, and the run's foreign key must target an existing
            // revision. The composite unique index is both the concurrency guarantee and the index the
            // foreign key needs; it also serves the "second run for this revision" check. SPEC §11.1.
            run.HasIndex(r => new { r.TaskId, r.RequirementsRevision }).IsUnique();
            run.HasOne<TaskRevisionRecord>()
                .WithMany()
                .HasForeignKey(r => new { r.TaskId, r.RequirementsRevision })
                .OnDelete(DeleteBehavior.Restrict);

            // Every run belongs to a project and every operator read filters on it, so the column is
            // required and indexed rather than nullable and scanned. SPEC §10, ADR-0030.
            run.Property(r => r.ProjectId).IsRequired();

            // The list reads the newest runs of one project, so the index is the project predicate
            // followed by the cursor column in the order the query sorts on: a range scan descends
            // "RunId" within one project with no sort step. A single-column ProjectId index would
            // satisfy the filter and then sort every matching row, which is exactly what paging must
            // not do. SPEC §12.3, ADR-0032.
            run.HasIndex(r => new { r.ProjectId, r.RunId });

            // The metrics read predicates these columns. Each is partial, so the index covers only the rows
            // the aggregate counts (a Pending run's queue age, a finished run's cleanup) and stays a fraction
            // of a table that is never deleted. SPEC §16.11, §19.2, ADR-0037.
            run.HasIndex(r => r.CreatedAt).HasFilter("\"State\" = 'Pending'");

            // The runs family groups the whole table by State and the cleanup family filters Finished then
            // groups by CleanupStatus, so one composite index serves both: the leading column is the filter
            // and the group key the runs family needs, and the pair is the cleanup family's group key.
            // SPEC §16.11, §19.2, ADR-0037.
            run.HasIndex(r => new { r.State, r.CleanupStatus });
            run.HasIndex(r => new { r.FinishedAt, r.CleanupCompletedAt })
                .HasFilter("\"CleanupCompletedAt\" IS NOT NULL");

            // Retention selects finished runs by FinishedAt alone. The existing composite index starts
            // with the same column but is filtered to completed cleanup, so the sweep needs its own
            // partial index to find every expired run without scanning the table. SPEC §19, ADR-0042.
            run.HasIndex(r => r.FinishedAt).HasFilter("\"FinishedAt\" IS NOT NULL");
            run.HasOne<ProjectRecord>()
                .WithMany()
                .HasForeignKey(r => r.ProjectId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CommandRecord>(command =>
        {
            command.ToTable("commands");
            command.HasKey(c => c.CommandId);
            // A command id is minted by this service, so it is a surrogate key drawn on insert.
            command.Property(c => c.CommandId).UseIdentityByDefaultColumn();
            command.Property(c => c.Type).HasConversion<string>().HasMaxLength(32);
            command.Property(c => c.Mode).HasConversion<string>().HasMaxLength(32);
            command.Property(c => c.Status).HasConversion<string>().HasMaxLength(32);
            command.Property(c => c.ConflictReason).HasConversion<string>().HasMaxLength(48);
            command.Property(c => c.RejectionReason).HasConversion<string>().HasMaxLength(48);
            command.Property(c => c.ResultingState).HasConversion<string>().HasMaxLength(32);

            // The budget extension is part of the instruction: a reused idempotency key with different
            // limits must not replay the original decision. SPEC §16.4.
            command.Property(c => c.ExtensionInputTokenLimit);
            command.Property(c => c.ExtensionOutputTokenLimit);
            command.Property(c => c.ExtensionRequestLimit);
            command.Property(c => c.ExtensionMaxConcurrentRequests);

            // The sequence is a per-run stream, so it is unique within a run, not globally.
            command.HasIndex(c => new { c.RunId, c.Sequence }).IsUnique();

            // This index is the concurrent-duplicate guard: two racing deliveries of one
            // idempotency key cannot both insert. SPEC §16.4.
            command.HasIndex(c => new { c.RunId, c.IdempotencyKey }).IsUnique();

            // A command belongs to one run and is deleted with it.
            command
                .HasOne<AgentRunRecord>()
                .WithMany()
                .HasForeignKey(c => c.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<CommandDeliveryRecord>(delivery =>
        {
            delivery.ToTable("command_deliveries");
            // A delivery is keyed by the command and the claiming epoch, because one command may be
            // handed to successive holders and each grant is its own row. The composite key is also
            // what makes a redelivery inside one epoch find this row instead of inserting another,
            // which is the lost-acknowledgement case. SPEC §10, §16.4, ADR-0022.
            delivery.HasKey(d => new { d.CommandId, d.LeaseEpoch });

            // A delivery cannot outlive the command it hands over, so the child carries the parent's
            // key as a real foreign key. SPEC §10, §16.4.
            delivery
                .HasOne<CommandRecord>()
                .WithMany()
                .HasForeignKey(d => d.CommandId)
                .OnDelete(DeleteBehavior.Cascade);
            delivery.Property(d => d.Status).HasConversion<string>().HasMaxLength(32);

            // The pull reads a run's undelivered commands for the current epoch, so it filters on
            // both; the run and epoch are how a worker-scoped batch is selected.
            delivery.HasIndex(d => new { d.RunId, d.LeaseEpoch });

            delivery
                .HasOne<AgentRunRecord>()
                .WithMany()
                .HasForeignKey(d => d.RunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<AgentEventRecord>(events =>
        {
            events.ToTable("agent_events");
            events.HasKey(e => e.EventId);
            // A per-run history row cannot outlive its run; this is the key that enforces it.
            events
                .HasOne<AgentRunRecord>()
                .WithMany()
                .HasForeignKey(e => e.RunId)
                .OnDelete(DeleteBehavior.Cascade);
            events.Property(e => e.Type).HasMaxLength(64);
            events.Property(e => e.Source).HasConversion<string>().HasMaxLength(32);

            // The sequence is a per-run stream, so it is unique within a run, not globally. This is
            // the constraint that makes two writers computing the same next number collide in the
            // database instead of silently interleaving. SPEC §10, §16.11, ADR-0023.
            events.HasIndex(e => new { e.RunId, e.Sequence }).IsUnique();
        });

        builder.Entity<WorkerRecord>(worker =>
        {
            worker.ToTable("workers");
            worker.HasKey(w => w.WorkerId);
            worker.Property(w => w.WorkerId).HasMaxLength(MaxIdentifierLength);
            worker.Property(w => w.State).HasConversion<string>().HasMaxLength(32);

            // A capability is a short, fixed advertisement, and PostgreSQL matches the whole array, so
            // this is the shape a future "which worker can run this" query wants. A primitive collection keeps it a
            // set EF can query, rather than a scalar it cannot. SPEC §16.7, §10.
            worker.PrimitiveCollection(w => w.Capabilities);
        });

        builder.Entity<AuditEventRecord>(audit =>
        {
            audit.ToTable("audit_events");
            audit.HasKey(e => e.AuditEventId);
            // An audit id is minted by this service and only ever compared, so it is an integer key
            // rather than a name. SPEC §10.
            audit.Property(e => e.AuditEventId).UseIdentityByDefaultColumn();
            audit.Property(e => e.ActorId).HasMaxLength(MaxIdentifierLength);
            audit.Property(e => e.Capability).HasMaxLength(32);
            audit.Property(e => e.AttemptId).HasMaxLength(MaxIdentifierLength);
            // A closed vocabulary lives in code, so the column is a bounded string, not a lookup key.
            // SPEC §9.1, §10, §27.
            audit.Property(e => e.Reason).HasMaxLength(48);
            audit.Property(e => e.Decision).HasConversion<string>().HasMaxLength(16);

            // A project's page reads newest first under the project predicate, so the index leads with
            // ProjectId and trails with the cursor column the query orders on. ProjectId is nullable
            // because a caller whose token names no project still gets its refusal recorded.
            // SPEC §12.3, ADR-0032.
            audit.HasIndex(e => new { e.ProjectId, e.AuditEventId });

            // No foreign key on RunId: a refusal may name a run in another project (so it would violate
            // the project's own visibility), and an audit row must outlive the run it records. SPEC §10.
        });

        builder.Entity<LeaseRecord>(lease =>
        {
            lease.ToTable("leases");
            lease.HasKey(l => l.LeaseId);
            // A lease is a grant over one run and must not outlive it. SPEC §10, §11.3.
            lease
                .HasOne<AgentRunRecord>()
                .WithMany()
                .HasForeignKey(l => l.RunId)
                .OnDelete(DeleteBehavior.Cascade);
            // A lease id is minted by this service and only ever compared, so it is a key rather than
            // a name. Same rule as RunId (SPEC §10, ADR-0030).
            lease.Property(l => l.LeaseId).UseIdentityByDefaultColumn();
            lease.Property(l => l.WorkerId).HasMaxLength(MaxIdentifierLength);
            lease.Property(l => l.AttemptId).HasMaxLength(MaxIdentifierLength);

            // A run has at most one lease in force. Filtering on the live rows is what makes the
            // rule the database's: ending the previous lease and inserting the next are then one
            // unavoidable pair, and two racing claims cannot both win. SPEC §11.3, ADR-0021.
            lease.HasIndex(l => l.RunId).IsUnique().HasFilter("\"EndedAt\" IS NULL");

            // Finding "the run's live lease" is the read every claim, heartbeat, and release makes.
            lease.HasIndex(l => new { l.RunId, l.EndedAt });
            lease.HasIndex(l => l.WorkerId);

            // The lease-ends metric counts only ended rows, so the partial index keeps that scan over the
            // history rather than the live leases too. SPEC §19.2, ADR-0037.
            lease.HasIndex(l => l.EndedAt).HasFilter("\"EndedAt\" IS NOT NULL");
        });
    }
}
