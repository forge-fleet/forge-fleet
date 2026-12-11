using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The <c>migrate</c> verb and the property that makes it safe to run more than once: EF applies only what the history
/// table does not hold. Asserted against a real PostgreSQL rather than described (SPEC §10, ADR-0004).
/// </summary>
[Collection(ConsoleAuthCollection.Name)]
public sealed class MigrateCommandTests(PostgresFixture fixture)
{
    [Fact]
    public async Task MigratingTwiceIsIdempotentAndLeavesTheSchemaCurrent()
    {
        // A fresh migration, a row written into the schema it created, then a second migration. The second must be a no-op
        // and must not disturb the row, which is the "install over an existing database" case.
        await fixture.ResetAsync();

        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            extraSettings: new Dictionary<string, string?>
            {
                ["ControlPlane:MigrateOnStartup"] = "false",
            });

        using var client = factory.CreateClient();

        Assert.Equal(0, MigrateCommand.Run(factory.Services));

        long projectId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            projectId = await TestProjects.SeedAsync(scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>());
        }

        Assert.Equal(0, MigrateCommand.Run(factory.Services));

        await using var after = factory.Services.CreateAsyncScope();
        var db = after.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.True(await db.Projects.AnyAsync(project => project.ProjectId == projectId));
    }
}
