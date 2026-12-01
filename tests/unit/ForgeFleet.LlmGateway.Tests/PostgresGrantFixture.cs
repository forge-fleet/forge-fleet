using ForgeFleet.LlmGateway.Persistence;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;

namespace ForgeFleet.LlmGateway.Tests;

/// <summary>
/// A real PostgreSQL for the store tests. The properties under test are transaction behavior —
/// row locks, and two connections contending for one row — so a substitute would test nothing.
/// SPEC §20.1.
/// </summary>
public sealed class PostgresGrantFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container =
        new PostgreSqlBuilder("postgres:18-alpine").Build();

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync() => await _container.StartAsync();

    public async Task DisposeAsync() => await _container.DisposeAsync();

    /// <summary>Applies the real migration, so the tests run against the DDL a deployment applies.</summary>
    public async Task InitializeSchemaAsync()
    {
        await using var db = CreateContext();
        await db.Database.MigrateAsync();
    }

    public GrantDbContext CreateContext() => new(OptionsFor(ConnectionString));

    /// <summary>
    /// One place that knows how a context is configured, so the fixture and the store it hands out
    /// cannot drift. The history table is named because each service owns a schema.
    /// </summary>
    private static DbContextOptions<GrantDbContext> OptionsFor(string connectionString) =>
        new DbContextOptionsBuilder<GrantDbContext>()
            .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable(
                "__EFMigrationsHistory",
                GrantDbContext.Schema))
            .Options;

    /// <summary>A store whose contexts all point at this database, standing in for one Gateway instance.</summary>
    public PostgresGrantStore CreateStore() =>
        new(new PooledContextFactory(ConnectionString), new GrantLeaseOptions());

    /// <summary>The real usage recorder, so a test reads back what a deployment would.</summary>
    public PostgresUsageRecorder CreateUsageRecorder() => new(new PooledContextFactory(ConnectionString));

    public async Task ResetAsync()
    {
        await using var db = CreateContext();
        // Claims cascade from grants, but truncating both with CASCADE keeps the reset independent
        // of foreign-key ordering. Usage has no foreign key to the grant, so it is truncated too.
        await db.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE llm_gateway.llm_usage_records, llm_gateway.llm_grant_claims, llm_gateway.llm_grants CASCADE;");
    }

    /// <summary>
    /// Adapts the fixture to <see cref="IDbContextFactory{TContext}"/> so the real store can be
    /// constructed. <c>CreateDbContext</c> is required by that interface, not dead code.
    /// </summary>
    private sealed class PooledContextFactory(string connectionString) : IDbContextFactory<GrantDbContext>
    {
        public GrantDbContext CreateDbContext() => new(OptionsFor(connectionString));
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresGrantCollection : ICollectionFixture<PostgresGrantFixture>
{
    public const string Name = "postgres-grant";
}
