using ForgeFleet.ControlPlane.Projects;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// Writes the configured bootstrap user into <c>control_plane.users</c> when it is absent, so a fresh database
/// has a first sign-in without a hand-run SQL insert. It never changes an existing row's password — the seed exists for
/// the first start, and a restart must not rotate a credential out from under whoever is signed in. ADR-0047.
/// </summary>
public static class UserSeeding
{
    public static async Task SeedUserAsync(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var bootstrap = app.Services.GetRequiredService<IOptions<LoginBootstrapOptions>>().Value;
        if (string.IsNullOrWhiteSpace(bootstrap.Username))
        {
            return;
        }

        using var scope = app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IUserStore>();
        var projects = scope.ServiceProvider.GetRequiredService<IProjectStore>();
        var actorId = string.IsNullOrWhiteSpace(bootstrap.ActorId) ? bootstrap.Username : bootstrap.ActorId;
        var projectId = await EnsureProjectAsync(projects, bootstrap.ProjectId, actorId);

        await store.EnsureAsync(
            new NewUser
            {
                Username = bootstrap.Username,
                Password = bootstrap.Password ?? string.Empty,
                ActorId = actorId,
                ProjectId = projectId,
                Capabilities = bootstrap.Capabilities is { Count: > 0 } capabilities
                    ? capabilities
                    : UserRules.DefaultCapabilities,
                CreatedAt = bootstrap.CreatedAt == default ? DateTimeOffset.UtcNow : bootstrap.CreatedAt,
            },
            CancellationToken.None);
    }

    /// <summary>
    /// The seeded user must own the project its token names (§ADR-0030), and a fresh database has no projects. So the
    /// configured id is either an existing project this actor owns or the id the first project gets; it is never a
    /// claim the row makes without the project existing.
    /// </summary>
    private static async Task<long> EnsureProjectAsync(IProjectStore projects, long configuredProjectId, string actorId)
    {
        if (configuredProjectId > 0
            && await projects.FindOwnedAsync(configuredProjectId, actorId, CancellationToken.None) is { } owned)
        {
            return owned.ProjectId;
        }

        var created = await projects.CreateAsync(
            new NewProject
            {
                OwnerActorId = actorId,
                DisplayName = "local",
                CreatedAt = DateTimeOffset.UtcNow,
            },
            CancellationToken.None);
        return created.ProjectId;
    }
}
