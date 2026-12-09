using System.Net;
using System.Net.Http.Headers;
using ForgeFleet.Shared;

namespace ForgeFleet.Integrations;

/// <summary>
/// HTTPS client for GitHub's installation-token revoke. The endpoint authenticates the request with the
/// installation token itself rather than the App JWT, because a token is revoked by its own holder.
/// SPEC §18.1, ADR-0039.
/// </summary>
public sealed class GitHubTokenRevokeClient(HttpClient httpClient, GitHubAppOptions options)
    : IGitHubTokenRevoker
{
    /// <summary>
    /// The revoke path, under the configured API root. A literal for the same reason the mint path is:
    /// the URL is deployment configuration plus this fixed suffix, so no caller picks a host or a route.
    /// </summary>
    [SuppressMessage(
        "Minor Code Smell",
        "S1075:URIs should not be hardcoded",
        Justification = "A fixed endpoint path under the configured root is the security property: the URL must not come from a caller.")]
    private const string RevokePath = "installation/token";

    public async Task<InstallationTokenRevocation> RevokeAsync(
        string token,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            EndpointUrl.Resolve(options.ApiBaseUrl, RevokePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

        try
        {
            using var response = await httpClient
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            // 204 is the documented success. 401 is GitHub saying the token is already not usable, which is
            // the end state a revoke wants; treating it as a failure would make an expired token
            // unrevocable forever. Every other status is a failure to revoke.
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return new InstallationTokenRevocation.Revoked();
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
            {
                return new InstallationTokenRevocation.AlreadyInvalid();
            }

            return new InstallationTokenRevocation.Unavailable(
                $"GitHub answered {(int)response.StatusCode} to an installation token revoke.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new InstallationTokenRevocation.Unavailable(
                "GitHub could not be reached to revoke an installation token.");
        }
    }
}
