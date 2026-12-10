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

    public async Task InitializeAsync()
    {
        // These tests deliberately rewind or fail the migration. A failed attempt commits the seeded
        // legacy rows but not the migration, so ResetAsync alone would try to apply the binding migration
        // to those rows on the next test. Drop the schema first so every test starts from a clean database.
        await fixture.DropSchemaAsync();
        await fixture.ResetAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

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
            claimAt: "now() - interval '75 minutes'",
            revisions: """
                (1, 1, 'original instruction', 'https://github.com/acme/original.git', 'main', now() - interval '2 hours'),
                (1, 2, 'revised instruction', 'https://github.com/acme/revised.git', 'feature', now() - interval '1 hour')
                """);

        // The migration is applied by the fixture's normal path, so this is the real DDL and not a
        // hand-written copy. The run was claimed before revision 2 existed and never started, so it
        // executed revision 1; pairing it with the highest revision that exists now would invent work.
        await db.Database.MigrateAsync();

        var run = await db.AgentRuns.AsNoTracking().SingleAsync();
        Assert.Equal(1, run.TaskId);
        Assert.Equal(1, run.RequirementsRevision);
        Assert.Equal("original instruction", run.Instruction);
        Assert.Equal("https://github.com/acme/original.git", run.RepositoryUrl);
        Assert.Equal("main", run.Branch);
    }

    [Fact]
    public async Task Up_UsesTheClaimEvent_NotTheCreateOrStartTime_WhenChoosingTheRevision()
    {
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions());
        await db.Database.MigrateAsync(BeforeBinding);

        // The run was created before revision 2, claimed before it, and started after it. The lease it
        // was handed named revision 1, so that is what it executed. CreatedAt is too early to see the
        // claim, and StartedAt is too late: it would select revision 2 from the start transition.
        await SeedLegacyAsync(
            db,
            runCreatedAt: "now() - interval '90 minutes'",
            runStartedAt: "now() - interval '10 minutes'",
            claimAt: "now() - interval '40 minutes'",
            revisions: """
                (1, 1, 'original instruction', 'https://github.com/acme/original.git', 'main', now() - interval '2 hours'),
                (1, 2, 'revised instruction', 'https://github.com/acme/revised.git', 'feature', now() - interval '20 minutes')
                """);

        await db.Database.MigrateAsync();

        var run = await db.AgentRuns.AsNoTracking().SingleAsync();
        Assert.Equal(1, run.RequirementsRevision);
        Assert.Equal("original instruction", run.Instruction);
        Assert.Equal("https://github.com/acme/original.git", run.RepositoryUrl);
        Assert.Equal("main", run.Branch);
    }

    [Fact]
    public async Task Up_RefusesWhenNoRevisionExistedAtTheClaimTime()
    {
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions());
        await db.Database.MigrateAsync(BeforeBinding);

        // The run predates every revision. Binding it to the earliest would invent a snapshot it could
        // not have executed, so the migration must refuse instead.
        await SeedLegacyAsync(
            db,
            runCreatedAt: "now() - interval '2 hours'",
            runStartedAt: "NULL",
            revisions: """
                (1, 1, 'future instruction', 'https://github.com/acme/future.git', 'main', now() - interval '1 hour')
                """);

        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync());

        Assert.Contains("no requirements revision existed at their claim time", error.MessageText, StringComparison.Ordinal);
        Assert.Contains("docs/dev-setup.md#binding-legacy-runs-to-revisions", error.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Up_RefusesWhenARevisionArrivedBetweenCreateAndStartWithoutAClaimEvent()
    {
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions());
        await db.Database.MigrateAsync(BeforeBinding);

        // Without RunLeased, the claim could have happened before or after revision 2. The run started
        // after it, so either revision could be the one it executed; the migration must not guess.
        await SeedLegacyAsync(
            db,
            runCreatedAt: "now() - interval '90 minutes'",
            runStartedAt: "now() - interval '10 minutes'",
            revisions: """
                (1, 1, 'original instruction', 'https://github.com/acme/original.git', 'main', now() - interval '2 hours'),
                (1, 2, 'revised instruction', 'https://github.com/acme/revised.git', 'feature', now() - interval '20 minutes')
                """);

        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync());

        Assert.Contains("no RunLeased event", error.MessageText, StringComparison.Ordinal);
        Assert.Contains("docs/dev-setup.md#binding-legacy-runs-to-revisions", error.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Up_RefusesATaskIdTooLargeForBigint()
    {
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions());
        await db.Database.MigrateAsync(BeforeBinding);

        // A 20-digit TaskId passes a sign-only regex but overflows bigint. The precheck must report it as
        // an unmatchable row instead of letting the cast fail with a raw 22003 before the count is known.
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO control_plane.projects ("ProjectId", "OwnerActorId", "DisplayName", "CreatedAt")
            VALUES (1, 'owner-legacy', 'legacy project', now());

            INSERT INTO control_plane.agent_runs
                ("ProjectId", "TaskId", "AgentId", "AttemptId", "State", "CleanupStatus",
                 "Version", "LeaseEpoch", "Deadline", "CreatedAt")
            VALUES
                (1, '99999999999999999999', 'developer', 'attempt-overflow', 'Pending', 'Pending',
                 0, 0, now() + interval '1 hour', now());
            """);

        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync());

        Assert.Equal(PostgresErrorCodes.RaiseException, error.SqlState);
        Assert.Contains("not a minted task", error.MessageText, StringComparison.Ordinal);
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
        bool secondRun = false,
        string? claimAt = null)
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

        var claimEventSql = claimAt is null
            ? string.Empty
            : $"""
              INSERT INTO control_plane.agent_events
                  ("RunId", "Sequence", "Type", "Source", "OccurredAt")
              SELECT "RunId", 1, 'RunLeased', 'Observed', {claimAt}
              FROM control_plane.agent_runs
              WHERE "AttemptId" = 'attempt-legacy';
              """;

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

             {claimEventSql}
             """;

        await db.Database.ExecuteSqlRawAsync(sql);
    }
}
