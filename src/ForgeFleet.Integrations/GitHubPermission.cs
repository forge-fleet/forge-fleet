namespace ForgeFleet.Integrations;

/// <summary>
/// Repository permission a token may request, with the level. Least privilege is enforced by an
/// allowlist: a caller cannot ask for <c>administration: write</c> just because GitHub would
/// grant it. SPEC §17 SEC-05.
/// </summary>
public sealed record GitHubPermission
{
    private static readonly HashSet<string> AllowedNames =
    [
        with(StringComparer.Ordinal),
        GitHubPermissionName.Contents,
        GitHubPermissionName.PullRequests,
        GitHubPermissionName.Issues,
        GitHubPermissionName.Metadata,
        GitHubPermissionName.Checks,
        GitHubPermissionName.Statuses,
        GitHubPermissionName.Actions,
    ];

    private static readonly HashSet<string> AllowedLevels =
    [
        with(StringComparer.Ordinal),
        GitHubPermissionLevel.Read,
        GitHubPermissionLevel.Write,
    ];

    public required string Name { get; init; }

    public required string Level { get; init; }

    /// <summary>
    /// The smallest set any Forge Fleet attempt needs: push a branch, open a PR, comment, and
    /// read repository metadata. Anything beyond this is refused rather than downgraded.
    /// SPEC §18.1, §16.3.
    /// </summary>
    public static IReadOnlyList<GitHubPermission> AttemptDefaults { get; } =
    [
        new() { Name = GitHubPermissionName.Metadata, Level = GitHubPermissionLevel.Read },
        new() { Name = GitHubPermissionName.Contents, Level = GitHubPermissionLevel.Write },
        new() { Name = GitHubPermissionName.PullRequests, Level = GitHubPermissionLevel.Write },
        new() { Name = GitHubPermissionName.Issues, Level = GitHubPermissionLevel.Write },
    ];

    public bool IsAllowed() => AllowedNames.Contains(Name) && AllowedLevels.Contains(Level);
}
