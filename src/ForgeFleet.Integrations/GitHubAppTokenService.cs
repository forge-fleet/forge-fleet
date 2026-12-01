namespace ForgeFleet.Integrations;

/// <summary>
/// Issues a short-lived installation token for one attempt. The sequence is fixed: verify the
/// key location, sign an App JWT, exchange it for a narrowed installation token. No step
/// substitutes a broader credential when it fails. SPEC §17 SEC-05, §18.1.
/// </summary>
public sealed class GitHubAppTokenService(
    PrivateKeyGuard keyGuard,
    IGitHubInstallationTokenClient client,
    GitHubAppOptions options,
    TimeProvider time)
{
    /// <summary>
    /// Mints a token scoped to the named repositories and the requested permissions. Permissions
    /// default to the attempt minimum and are re-checked by the client before the network call.
    /// </summary>
    public async Task<InstallationToken> IssueAsync(
        IReadOnlyCollection<string> repositoryNames,
        IReadOnlyCollection<GitHubPermission>? permissions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repositoryNames);

        if (repositoryNames.Count == 0)
        {
            throw new GitHubIntegrationException(
                "An attempt token must name its repositories; an empty scope would cover the whole installation.");
        }

        var scopedPermissions = permissions is { Count: > 0 }
            ? permissions
            : GitHubPermission.AttemptDefaults;

        keyGuard.AssertUsable(options.PrivateKeyPath);

        var pem = await File
            .ReadAllTextAsync(options.PrivateKeyPath!, cancellationToken)
            .ConfigureAwait(false);

        using var signer = GitHubAppJwtSigner.LoadFromPem(pem, options);
        var jwt = signer.CreateJwt(time.GetUtcNow());

        var token = await client
            .CreateInstallationTokenAsync(jwt, repositoryNames, scopedPermissions, cancellationToken)
            .ConfigureAwait(false);

        // GitHub caps installation tokens at one hour; refuse a longer claim rather than trust one.
        var maximum = time.GetUtcNow().AddMinutes(65);
        if (token.ExpiresAt > maximum)
        {
            throw new GitHubIntegrationException(
                "GitHub returned an installation token with an unexpectedly long lifetime.");
        }

        return token;
    }
}
