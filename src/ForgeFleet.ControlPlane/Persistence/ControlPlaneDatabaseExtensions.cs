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

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        db.Database.Migrate();
    }
}
