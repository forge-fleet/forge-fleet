namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The project-scoping knobs a <see cref="ControlPlaneFactory"/> needs: which project its token names,
/// who owns it, whether the host seeds it, and any extra <c>project</c> claims that make the token
/// ambiguous. Grouped because they are one concern — a test either exercises project scoping or does
/// not — and because a constructor with each as its own parameter is the shape Sonar S107 flags.
/// ADR-0030.
/// </summary>
public sealed record ProjectScopingOptions
{
    /// <summary>
    /// The project the token names. <see langword="null"/> means the token carries no primary claim;
    /// pair it with <see cref="ExtraClaims"/> to model a token that names only other projects.
    /// </summary>
    public long? Project { get; init; }

    /// <summary>The owner of the seeded project, defaulting to the token's subject.</summary>
    public string? Owner { get; init; }

    /// <summary>Whether the host creates the project row before the first request.</summary>
    public bool Seed { get; init; } = true;

    /// <summary>Additional <c>project</c> claims, so a test can build an ambiguous token.</summary>
    public IReadOnlyList<string> ExtraClaims { get; init; } = [];

    public static ProjectScopingOptions Default { get; } = new();

    /// <summary>A token with no project claim at all.</summary>
    public static ProjectScopingOptions NoClaim { get; } = new() { Project = null, Seed = false };

    /// <summary>A token that names <paramref name="project"/> and does not seed it.</summary>
    public static ProjectScopingOptions For(long project) => new() { Project = project, Seed = false };

    /// <summary>A token owned by <paramref name="owner"/> that names <paramref name="project"/>.</summary>
    public static ProjectScopingOptions For(long project, string owner) => new()
    {
        Project = project,
        Owner = owner,
        Seed = false,
    };
}
