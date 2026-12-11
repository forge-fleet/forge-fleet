using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The <c>migrate</c> verb and the claim that a fresh database and one that already holds rows both end at the same schema.
/// The verb is what a deployment would run as an ordered step, and the property that makes it safe to run twice — that EF
/// applies only what the history table does not hold — is asserted against a real PostgreSQL rather than described
/// (SPEC §10, ADR-0004).
/// </summary>
[Collection(ConsoleAuthCollection.Name)]
public sealed class MigrateCommandTests(PostgresFixture fixture)
{
    [Fact]
    public async Task MigratingTwiceIsIdempotentAndLeavesTheSchemaCurrent()
    {
        // A fresh migration, then a second run over the schema it just created. The second must be a no-op, which is what
        // makes "a fresh install and an install over an existing database both succeed" true.
        await fixture.ResetAsync();

        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            extraSettings: new Dictionary<string, string?>
            {
                ["ControlPlane:MigrateOnStartup"] = "false",
            });

        using var client = factory.CreateClient();

        Assert.Equal(0, MigrateCommand.Run(factory.Services));
        Assert.Equal(0, MigrateCommand.Run(factory.Services));

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
    }
}
