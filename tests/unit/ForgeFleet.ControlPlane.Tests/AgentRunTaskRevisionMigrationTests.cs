using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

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

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Up_BackfillsAnExistingRun_FromItsTaskRevision_BeforeTighteningTheColumn()
    {
        await using var db = new ControlPlaneDbContext(fixture.BuildOptions());

        // Rewind to the schema that still has a text TaskId and no snapshot columns, then write the rows a
        // deployed Control Plane would already hold. The migration must carry them forward, not assume
        // it is running against the empty schema a test usually provides.
        await db.Database.MigrateAsync(BeforeBinding);

        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO control_plane.projects ("ProjectId", "OwnerActorId", "DisplayName", "CreatedAt")
            VALUES (1, 'owner-legacy', 'legacy project', now());

            INSERT INTO control_plane.tasks ("TaskId", "ProjectId", "State", "CreatedAt", "UpdatedAt")
            VALUES (1, 1, 'Proposed', now(), now());

            INSERT INTO control_plane.task_revisions
                ("TaskId", "RequirementsRevision", "Instruction", "RepositoryUrl", "Branch", "CreatedAt")
            VALUES
                (1, 1, 'original instruction', 'https://github.com/acme/original.git', 'main', now()),
                (1, 2, 'revised instruction', 'https://github.com/acme/revised.git', 'feature', now());

            INSERT INTO control_plane.agent_runs
                ("ProjectId", "TaskId", "AgentId", "AttemptId", "State", "CleanupStatus",
                 "Version", "LeaseEpoch", "Deadline", "CreatedAt")
            VALUES
                (1, '1', 'developer', 'attempt-legacy', 'Pending', 'Pending',
                 0, 0, now() + interval '1 hour', now());
            """);

        // The migration is applied by the fixture's normal path, so this is the real DDL and not a
        // hand-written copy. The run predates revisions in the row, so the backfill pairs it with the
        // earliest revision rather than inventing a snapshot.
        await db.Database.MigrateAsync();

        var run = await db.AgentRuns.AsNoTracking().SingleAsync();
        Assert.Equal(1, run.TaskId);
        Assert.Equal(1, run.RequirementsRevision);
        Assert.Equal("original instruction", run.Instruction);
        Assert.Equal("https://github.com/acme/original.git", run.RepositoryUrl);
        Assert.Equal("main", run.Branch);
    }
}
