using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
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
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseNpgsql(ConnectionString, npgsql => npgsql.MigrationsHistoryTable(
                "__EFMigrationsHistory",
                ControlPlaneDbContext.Schema))
            .Options;

        var db = new ControlPlaneDbContext(options);
        await db.Database.MigrateAsync();
        return db;
    }

    /// <summary>Empties every table so a test starts from a known state without a new container.</summary>
    public async Task ResetAsync()
    {
        await using var db = await CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE control_plane.leases, control_plane.commands, control_plane.outbox, control_plane.agent_runs RESTART IDENTITY CASCADE;");
    }
}
