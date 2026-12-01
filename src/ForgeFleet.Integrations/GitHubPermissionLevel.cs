namespace ForgeFleet.Integrations;

/// <summary>
/// The permission levels GitHub accepts, and the only two Forge Fleet will ever request.
/// Written once so the allowlist and the defaults cannot drift apart: a level spelled
/// differently in one place would otherwise only fail at the network. SPEC §17 SEC-05.
/// </summary>
public static class GitHubPermissionLevel
{
    public const string Read = "read";

    public const string Write = "write";
}
