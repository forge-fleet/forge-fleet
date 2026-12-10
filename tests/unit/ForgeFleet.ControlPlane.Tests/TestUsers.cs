using ForgeFleet.ControlPlane.Auth;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Builds the real <see cref="UserStore"/> over a test database, with Identity wired the way the host wires it, so a
/// test creates and authenticates users through the same <c>UserManager</c> a sign-in uses. ADR-0047.
/// </summary>
internal static class TestUsers
{
    /// <summary>The host's lockout threshold for a given permit limit, so a test asserts the number the host uses.</summary>
    public static int LockoutThreshold(int permitLimit) => permitLimit + 6;

    public static async Task<UserStore> CreateStoreAsync(PostgresFixture fixture, int? lockoutThreshold = null)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        var db = await fixture.CreateDbContextAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(db);
        services
            .AddIdentityCore<User>()
            .AddEntityFrameworkStores<ControlPlaneDbContext>();
        // The host's password and lockout policy, so a test asserts the rules and the threshold a real deployment
        // enforces rather than Identity's defaults (ADR-0047).
        services.Configure<IdentityOptions>(options =>
        {
            options.Password.RequiredLength = 12;
            options.Password.RequireDigit = false;
            options.Password.RequireLowercase = false;
            options.Password.RequireUppercase = false;
            options.Password.RequireNonAlphanumeric = false;
            options.Lockout.AllowedForNewUsers = true;
            options.Lockout.MaxFailedAccessAttempts = lockoutThreshold ?? LockoutThreshold(permitLimit: 10);
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        });
        services.AddScoped<IUserStore, UserStore>();

        return services.BuildServiceProvider().GetRequiredService<IUserStore>() as UserStore
            ?? throw new InvalidOperationException("The test built a service provider without a UserStore.");
    }
}
