using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;
using ForgeFleet.Shared;

namespace ForgeFleet.Integrations;

/// <summary>
/// HTTPS client for GitHub's installation-token endpoint. It never sends the App private key;
/// it sends the short-lived App JWT as a bearer credential and receives a narrowed token in
/// return. SPEC §18.1.
/// </summary>
public sealed class GitHubInstallationTokenClient(HttpClient httpClient, GitHubAppOptions options)
    : IGitHubInstallationTokenClient
{
    /// <summary>
    /// The endpoint path, under the configured API root. It is a literal on purpose: the client
    /// builds the URL from deployment configuration plus this fixed suffix, so no caller-supplied
    /// value can choose a host or an endpoint. SPEC §18.1.
    /// </summary>
    /// <remarks>
    /// Suppresses S1075 ("remove this hardcoded path"), which is about keeping a URL in one place
    /// rather than inlined; the path is here and nowhere else, and it must not become caller
    /// input. The installation id is validated separately so it cannot traverse out of it.
    /// </remarks>
    [SuppressMessage(
        "Minor Code Smell",
        "S1075:URIs should not be hardcoded",
        Justification = "A fixed endpoint path under the configured root is the security property: the URL must not come from a caller.")]
    private const string TokenPathFormat = "app/installations/{0}/access_tokens";

    public async Task<InstallationToken> CreateInstallationTokenAsync(
        string appJwt,
        IReadOnlyCollection<string> repositoryNames,
        IReadOnlyCollection<GitHubPermission> permissions,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appJwt);
        ArgumentNullException.ThrowIfNull(repositoryNames);
        ArgumentNullException.ThrowIfNull(permissions);

        // Refuse a request GitHub would honour but the platform forbids. This is the last
        // checkpoint before the network, so it is where least privilege is enforced.
        var forbidden = permissions.Where(p => !p.IsAllowed()).ToArray();
        if (forbidden.Length > 0)
        {
            throw new GitHubIntegrationException(
                $"Refused permission(s) outside the platform allowlist: {string.Join(", ", forbidden.Select(p => $"{p.Name}:{p.Level}"))}.");
        }

        if (repositoryNames.Count == 0)
        {
            throw new ArgumentException("At least one repository must be named; an empty list would grant every installed repository.", nameof(repositoryNames));
        }

        var body = new Dictionary<string, object>
        {
            ["repositories"] = repositoryNames.ToArray(),
            ["permissions"] = permissions.ToDictionary(p => p.Name, p => p.Level, StringComparer.Ordinal),
        };

        var installationId = ValidatedInstallationId();

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            EndpointUrl.Resolve(
                options.ApiBaseUrl,
                string.Format(CultureInfo.InvariantCulture, TokenPathFormat, installationId)))
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", appJwt);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

        using var response = await httpClient
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            // The status is safe to surface; the body may echo request metadata, so it is not.
            throw new GitHubIntegrationException(
                $"GitHub refused the installation token request with status {(int)response.StatusCode}.");
        }

        var payload = await response.Content
            .ReadFromJsonAsync<TokenPayload>(cancellationToken)
            .ConfigureAwait(false)
            ?? throw new GitHubIntegrationException("GitHub returned an empty installation token response.");

        if (string.IsNullOrWhiteSpace(payload.Token))
        {
            throw new GitHubIntegrationException("GitHub returned an installation token response without a token.");
        }

        return new InstallationToken
        {
            Token = payload.Token,
            ExpiresAt = payload.ExpiresAt,
            RepositoryNames = repositoryNames,
            Permissions = permissions,
        };
    }

    /// <summary>
    /// Checks the installation id before it is spliced into the path. It is deployment
    /// configuration, but a value with path separators or <c>..</c> would let URI resolution
    /// climb out of the fixed endpoint and reach a different GitHub API route, so it is refused
    /// rather than escaped. SPEC §16.3, §18.1.
    /// </summary>
    private string ValidatedInstallationId()
    {
        var id = options.InstallationId;

        if (string.IsNullOrWhiteSpace(id))
        {
            throw new GitHubIntegrationException("No GitHub App installation id is configured.");
        }

        if (!id.All(char.IsAsciiDigit))
        {
            throw new GitHubIntegrationException(
                "The GitHub App installation id must be numeric.");
        }

        return id;
    }

    private sealed record TokenPayload
    {
        [JsonPropertyName("token")]
        public string? Token { get; init; }

        [JsonPropertyName("expires_at")]
        public DateTimeOffset ExpiresAt { get; init; }
    }
}
