namespace ForgeFleet.Shared;

/// <summary>
/// Combines a configured base URL with a fixed endpoint path.
/// </summary>
/// <remarks>
/// The separator between them is not cosmetic. <see cref="Uri"/>'s relative resolution follows
/// RFC 3986 §5.3, where a base without a trailing slash replaces its last segment:
/// <c>https://ollama.com/v1</c> combined with <c>chat/completions</c> resolves to
/// <c>https://ollama.com/chat/completions</c> and the <c>/v1</c> segment disappears. Appending the
/// slash first makes the base a "directory", so the path is added rather than substituted. This is
/// one shared function because two copies of the rule would eventually disagree, and the failure
/// is a silent call to the wrong endpoint rather than a loud error.
/// </remarks>
/// <remarks>
/// Compiled into the trusted hosts by path, like <see cref="LocalSettingsFileExtensions"/>: it is
/// not domain vocabulary, so it does not belong in Contracts. See
/// <a href="../../docs/adr/0001-dotnet-modular-monolith.md">ADR-0001</a>.
/// </remarks>
public static class EndpointUrl
{
    /// <summary>
    /// The absolute URL of <paramref name="relativePath"/> under <paramref name="baseUrl"/>.
    /// A malformed base throws <see cref="UriFormatException"/> at startup or first use rather than
    /// producing a plausible-looking wrong URL.
    /// </summary>
    public static Uri Resolve(string baseUrl, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        // A trailing separator turns the base into a directory so the relative path is appended.
        // Without it, RFC 3986 resolution would drop the base's final segment.
        var separator = Path.AltDirectorySeparatorChar;
        var container = new Uri($"{baseUrl.TrimEnd(separator)}{separator}", UriKind.Absolute);
        return new Uri(container, relativePath);
    }
}
