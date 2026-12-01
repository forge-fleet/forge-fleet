namespace ForgeFleet.Integrations;

/// <summary>
/// The repository permission names Forge Fleet can request. This is the allowlist expressed as
/// constants, so <see cref="GitHubPermission.AttemptDefaults"/> cannot name a permission the
/// allowlist does not contain. SPEC §17 SEC-05, §18.1.
/// </summary>
public static class GitHubPermissionName
{
    public const string Contents = "contents";

    public const string PullRequests = "pull_requests";

    public const string Issues = "issues";

    public const string Metadata = "metadata";

    public const string Checks = "checks";

    public const string Statuses = "statuses";

    public const string Actions = "actions";
}
