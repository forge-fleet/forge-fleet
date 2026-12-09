namespace ForgeFleet.Integrations;

/// <summary>
/// A repository a token may be scoped to, parsed from the task revision's URL. The installation token API
/// takes repository *names*, so the owner is validated and dropped: the configured installation already
/// selects the owner, and keeping an owner in the request would imply a scope the API does not have.
/// SPEC §18.1.
/// </summary>
/// <remarks>
/// The parse is a refusal, not a normalisation. A URL this type does not understand — a non-https scheme, a
/// path without exactly an owner and a name, a query, a fragment — returns <see langword="null"/> so the caller
/// refuses the claim instead of guessing at a name GitHub would then treat as a different repository. The host
/// is deliberately not checked against the configured API host: a GitHub Enterprise deployment serves a
/// different host, and the installation itself already bounds which repositories a token can reach. A
/// mismatched host therefore surfaces as GitHub's own refusal, not as a silent grant.
/// </remarks>
public sealed record GitHubRepositoryReference
{
    private GitHubRepositoryReference(string name) => Name = name;

    /// <summary>The repository name alone, which is what the installation token request carries.</summary>
    public string Name { get; }

    /// <summary>
    /// The repository named by <paramref name="repositoryUrl"/>, or <see langword="null"/> when the value is
    /// not a canonical <c>https://&lt;host&gt;/&lt;owner&gt;/&lt;name&gt;</c> reference. A trailing
    /// <c>.git</c> is accepted because a clone URL and a browse URL name the same repository.
    /// </summary>
    public static GitHubRepositoryReference? Parse(string? repositoryUrl)
    {
        if (string.IsNullOrWhiteSpace(repositoryUrl)
            || !Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2)
        {
            return null;
        }

        var owner = segments[0];
        var name = segments[1];

        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        // A dot is legal in a repository name, so only the traversal segments RFC 3986 resolves specially are
        // refused: by the time a ".." is split out it is a path that climbed rather than the name it looked
        // like. Length and character bounds are the caller's column.
        if (IsTraversal(owner) || IsTraversal(name))
        {
            return null;
        }

        return new GitHubRepositoryReference(name);
    }

    private static bool IsTraversal(string segment) =>
        segment is "." or "..";
}
