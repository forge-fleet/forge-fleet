using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Persistence;

public static class ControlPlaneDatabaseExtensions
{
    /// <summary>
    /// Applies EF Core migrations at startup. Migration is switchable so an integration test can
    /// create its own schema instead.
    /// </summary>
    public static void InitializeDatabase(this WebApplication app)
    {
        if (!app.Configuration.GetValue("ControlPlane:MigrateOnStartup", true))
        {
            return;
        }

        app.Services.InitializeDatabase();
    }

    /// <summary>
    /// The same migration for a caller that has only the container: the <c>users provision</c> command creates the
    /// operator's project, so it needs the schema without starting the host.
    /// </summary>
    public static void InitializeDatabase(this IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        db.Database.Migrate();
    }
}
