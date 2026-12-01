namespace ForgeFleet.Integrations.Tests;

public sealed class FakeInstallationTokenClient : IGitHubInstallationTokenClient
{
    public List<(string Jwt, IReadOnlyCollection<string> Repos, IReadOnlyCollection<GitHubPermission> Permissions)> Calls { get; } = [];

    public bool Refuse { get; set; }

    public Task<InstallationToken> CreateInstallationTokenAsync(
        string appJwt,
        IReadOnlyCollection<string> repositoryNames,
        IReadOnlyCollection<GitHubPermission> permissions,
        CancellationToken cancellationToken)
    {
        Calls.Add((appJwt, repositoryNames, permissions));

        if (Refuse)
        {
            throw new GitHubIntegrationException("GitHub refused the installation token request with status 403.");
        }

        return Task.FromResult(new InstallationToken
        {
            Token = "ghs_fake",
            ExpiresAt = DateTimeOffset.UnixEpoch.AddHours(2),
            RepositoryNames = repositoryNames,
            Permissions = permissions,
        });
    }
}
