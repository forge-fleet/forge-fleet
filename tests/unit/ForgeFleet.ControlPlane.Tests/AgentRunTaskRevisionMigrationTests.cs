using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Applies the revision-binding migration to a database that already has rows, rather than to an empty
/// one. A migration that only works on the empty schema its own tests create would fail in production
/// at the first backfill, which is exactly where an unrecoverable mistake would be made. AGENTS.md.
/// </summary>
public sealed class AgentRunTaskRevisionMigrationTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string BeforeBinding = "20261208171245_AddGitHubInstallationCredential";

    public async Task InitializeAsync() => await fixture.ResetAsync();

    public async Task DisposeAsync()
    {
        // These tests deliberately fail the migration to prove it refuses bad legacy rows. The seed rows
        // are committed before that attempt, so the schema is left at the earlier migration with data
        // that the next test's ResetAsync would try to migrate again. Drop the schema so each test starts
        // from a clean database instead of poisoning the shared container.
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions());
        await db.Database.ExecuteSqlRawAsync("DROP SCHEMA IF EXISTS control_plane CASCADE;");
    }

    [Fact]
    public async Task Up_BackfillsAnExistingRun_FromTheRevisionCurrentWhenItWasClaimed()
    {
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions());

        // Rewind to the schema that still has a text TaskId and no snapshot columns, then write the rows a
        // deployed Control Plane would already hold. The migration must carry them forward, not assume
        // it is running against the empty schema a test usually provides.
        await db.Database.MigrateAsync(BeforeBinding);

        await SeedLegacyAsync(
            db,
            runCreatedAt: "now() - interval '90 minutes'",
            runStartedAt: "NULL",
            revisions: """
                (1, 1, 'original instruction', 'https://github.com/acme/original.git', 'main', now() - interval '2 hours'),
                (1, 2, 'revised instruction', 'https://github.com/acme/revised.git', 'feature', now() - interval '1 hour')
                """);

        // The migration is applied by the fixture's normal path, so this is the real DDL and not a
        // hand-written copy. The run was claimed before revision 2 existed, so it executed revision 1;
        // pairing it with the highest revision that exists now would invent work the run never did.
        await db.Database.MigrateAsync();

        var run = await db.AgentRuns.AsNoTracking().SingleAsync();
        Assert.Equal(1, run.TaskId);
        Assert.Equal(1, run.RequirementsRevision);
        Assert.Equal("original instruction", run.Instruction);
        Assert.Equal("https://github.com/acme/original.git", run.RepositoryUrl);
        Assert.Equal("main", run.Branch);
    }

    [Fact]
    public async Task Up_UsesTheClaimTime_NotTheCreateTime_WhenChoosingTheRevision()
    {
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions());
        await db.Database.MigrateAsync(BeforeBinding);

        // The run was created before revision 2 but claimed after it: StartedAt is the claim, so it
        // executed revision 2. Using CreatedAt would bind the run to the stale revision.
        await SeedLegacyAsync(
            db,
            runCreatedAt: "now() - interval '90 minutes'",
            runStartedAt: "now() - interval '30 minutes'",
            revisions: """
                (1, 1, 'original instruction', 'https://github.com/acme/original.git', 'main', now() - interval '2 hours'),
                (1, 2, 'revised instruction', 'https://github.com/acme/revised.git', 'feature', now() - interval '1 hour')
                """);

        await db.Database.MigrateAsync();

        var run = await db.AgentRuns.AsNoTracking().SingleAsync();
        Assert.Equal(2, run.RequirementsRevision);
        Assert.Equal("revised instruction", run.Instruction);
        Assert.Equal("https://github.com/acme/revised.git", run.RepositoryUrl);
        Assert.Equal("feature", run.Branch);
    }

    [Fact]
    public async Task Up_RefusesToPairTwoLegacyRunsWithOneRevision()
    {
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions());
        await db.Database.MigrateAsync(BeforeBinding);

        await SeedLegacyAsync(
            db,
            runCreatedAt: "now() - interval '30 minutes'",
            runStartedAt: "NULL",
            revisions: """
                (1, 1, 'original instruction', 'https://github.com/acme/original.git', 'main', now() - interval '2 hours')
                """,
            secondRun: true);

        // One revision with two legacy attempts is ordinary data the old API allowed: both runs resolve
        // to revision 1. The new model permits one run per revision; guessing which one "really" ran it
        // would corrupt history.
        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync());

        Assert.Contains("one-run-per-revision", error.MessageText, StringComparison.Ordinal);
        Assert.Contains("docs/dev-setup.md#binding-legacy-runs-to-revisions", error.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Up_RefusesToBindARunToAnotherProjectsTask()
    {
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions());
        await db.Database.MigrateAsync(BeforeBinding);

        // The old text TaskId let a run in project B name project A's task. Binding that run would copy
        // A's instruction, repository, and branch into B, so the migration must count it as unmatchable.
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO control_plane.projects ("ProjectId", "OwnerActorId", "DisplayName", "CreatedAt")
            VALUES
                (1, 'owner-a', 'project a', now()),
                (2, 'owner-b', 'project b', now());

            INSERT INTO control_plane.tasks ("TaskId", "ProjectId", "State", "CreatedAt", "UpdatedAt")
            VALUES (1, 1, 'Proposed', now(), now());

            INSERT INTO control_plane.task_revisions
                ("TaskId", "RequirementsRevision", "Instruction", "RepositoryUrl", "Branch", "CreatedAt")
            VALUES (1, 1, 'project a instruction', 'https://github.com/acme/a.git', 'main', now());

            INSERT INTO control_plane.agent_runs
                ("ProjectId", "TaskId", "AgentId", "AttemptId", "State", "CleanupStatus",
                 "Version", "LeaseEpoch", "Deadline", "CreatedAt")
            VALUES
                (2, '1', 'developer', 'attempt-cross-project', 'Pending', 'Pending',
                 0, 0, now() + interval '1 hour', now());
            """);

        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync());

        Assert.Contains("run's project", error.MessageText, StringComparison.Ordinal);
    }

    private static async Task SeedLegacyAsync(
        ControlPlaneDbContext db,
        string runCreatedAt,
        string runStartedAt,
        string revisions,
        bool secondRun = false)
    {
        var secondRunSql = secondRun
            ? $"""
              INSERT INTO control_plane.agent_runs
                  ("ProjectId", "TaskId", "AgentId", "AttemptId", "State", "CleanupStatus",
                   "Version", "LeaseEpoch", "Deadline", "CreatedAt", "StartedAt")
              VALUES
                  (1, '1', 'developer', 'attempt-legacy-2', 'Pending', 'Pending',
                   0, 0, now() + interval '1 hour', {runCreatedAt}, {runStartedAt});
              """
            : string.Empty;

        // The values are literals from this test, not caller input; a local keeps EF1002 from treating
        // the whole fixture as an injection path.
        var sql =
            $"""
             INSERT INTO control_plane.projects ("ProjectId", "OwnerActorId", "DisplayName", "CreatedAt")
             VALUES (1, 'owner-legacy', 'legacy project', now());

             INSERT INTO control_plane.tasks ("TaskId", "ProjectId", "State", "CreatedAt", "UpdatedAt")
             VALUES (1, 1, 'Proposed', now(), now());

             INSERT INTO control_plane.task_revisions
                 ("TaskId", "RequirementsRevision", "Instruction", "RepositoryUrl", "Branch", "CreatedAt")
             VALUES {revisions};

             INSERT INTO control_plane.agent_runs
                 ("ProjectId", "TaskId", "AgentId", "AttemptId", "State", "CleanupStatus",
                  "Version", "LeaseEpoch", "Deadline", "CreatedAt", "StartedAt")
             VALUES
                 (1, '1', 'developer', 'attempt-legacy', 'Pending', 'Pending',
                  0, 0, now() + interval '1 hour', {runCreatedAt}, {runStartedAt});

             {secondRunSql}
             """;

        await db.Database.ExecuteSqlRawAsync(sql);
    }
}
