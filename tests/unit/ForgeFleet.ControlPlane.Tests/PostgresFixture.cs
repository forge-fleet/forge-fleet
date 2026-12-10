using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Testcontainers.PostgreSql;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// A real PostgreSQL instance for the persistence tests. SPEC §20.1 asks for PostgreSQL
/// integration testing rather than a substitute, because the unique indexes and the concurrency
/// token are the guarantees under test.
/// </summary>
/// <remarks>
/// One container per test class collection: starting Postgres is the slow part, and every test
/// that uses this fixture gets a freshly truncated schema instead of a fresh server.
/// </remarks>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container =
        new PostgreSqlBuilder("postgres:18-alpine").Build();

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync() => await _container.StartAsync();

    public async Task DisposeAsync() => await _container.DisposeAsync();

    /// <summary>
    /// Creates the schema from the real migrations, so the tests run against the same DDL that a
    /// deployment applies rather than a model-generated approximation.
    /// </summary>
    public async Task<ControlPlaneDbContext> CreateDbContextAsync()
    {
        var db = new ControlPlaneDbContext(BuildOptions());
        await db.Database.MigrateAsync();
        return db;
    }

    /// <summary>
    /// Options for a second context, so two stores can race against the same database. Optional
    /// interceptors let a test hold both writes at one point; the migration history table stays
    /// schema-scoped exactly as the host configures it.
    /// </summary>
    public DbContextOptions<ControlPlaneDbContext> BuildOptions(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseNpgsql(ConnectionString, npgsql => npgsql.MigrationsHistoryTable(
                "__EFMigrationsHistory",
                ControlPlaneDbContext.Schema));

        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }

        return builder.Options;
    }

    /// <summary>
    /// Drops the schema and its migration history so the next migration starts from nothing. A test
    /// that deliberately rewinds or fails a migration must call this before <see cref="ResetAsync"/>;
    /// truncating cannot repair a schema left at an older migration.
    /// </summary>
    public async Task DropSchemaAsync()
    {
        await using var db = new ControlPlaneDbContext(BuildOptions());
        await db.Database.ExecuteSqlRawAsync("DROP SCHEMA IF EXISTS control_plane CASCADE;");
    }

    /// <summary>Empties every table so a test starts from a known state without a new container.</summary>
    public async Task ResetAsync()
    {
        await using var db = await CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync(
            // Identity's table names are PascalCase, so each is quoted: an unquoted identifier folds to lowercase in
            // PostgreSQL and would name a table that does not exist. ADR-0047.
            "TRUNCATE TABLE control_plane.\"AspNetUserTokens\", control_plane.\"AspNetUserRoles\", control_plane.\"AspNetUserLogins\", control_plane.\"AspNetUserClaims\", control_plane.\"AspNetRoleClaims\", control_plane.\"AspNetRoles\", control_plane.users, control_plane.audit_events, control_plane.agent_events, control_plane.command_deliveries, control_plane.leases, control_plane.workers, control_plane.commands, control_plane.agent_runs, control_plane.task_revisions, control_plane.tasks, control_plane.projects RESTART IDENTITY CASCADE;");
    }
}
