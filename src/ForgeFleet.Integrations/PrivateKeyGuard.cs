namespace ForgeFleet.Integrations;

/// <summary>
/// Refuses to load the App private key from a location an agent workload could read. The
/// repository checkout and any configured workspace root are off limits, so a key cannot be
/// committed by accident and cannot be mounted into an agent Pod that shares a checkout.
/// SPEC §17 SEC-05, §18.1.
/// </summary>
/// <remarks>
/// Both the key path and the forbidden roots are compared after canonicalization, because
/// comparing the paths as typed is not the same question as asking whether the file is inside
/// the directory. A symlink can name a file inside the checkout while living outside it, and on
/// macOS <c>/tmp</c> is itself a link. See <see cref="CanonicalPath"/>.
/// </remarks>
public sealed class PrivateKeyGuard(IReadOnlyCollection<string> forbiddenRoots)
{
    private readonly string[] _forbiddenRoots = [.. forbiddenRoots
        .Where(root => !string.IsNullOrWhiteSpace(root))
        .Select(CanonicalPath.Resolve)];

    /// <summary>
    /// Throws when the key path is missing, inside a forbidden root, or readable by everyone.
    /// A failure is loud: running without a valid key must not degrade into a broader credential.
    /// </summary>
    public void AssertUsable(string? privateKeyPath)
    {
        if (string.IsNullOrWhiteSpace(privateKeyPath))
        {
            throw new PrivateKeyRejectedException("No GitHub App private key path is configured.");
        }

        var keyPath = CanonicalPath.Resolve(privateKeyPath);

        if (!File.Exists(keyPath))
        {
            throw new PrivateKeyRejectedException("The configured GitHub App private key does not exist.");
        }

        // The refusal is the point, not a selection, so this is Any() rather than a filter that
        // collects matches. Any() also stops at the first hit, which is what a guard wants.
        if (_forbiddenRoots.Any(root => IsWithin(keyPath, root)))
        {
            throw new PrivateKeyRejectedException(
                "The GitHub App private key is inside a repository or workspace root; it must live outside source control and off the agent filesystem.");
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var mode = File.GetUnixFileMode(keyPath);
            if (mode.HasFlag(UnixFileMode.OtherRead) || mode.HasFlag(UnixFileMode.GroupRead))
            {
                throw new PrivateKeyRejectedException(
                    "The GitHub App private key is readable by other users; restrict it to 0600.");
            }
        }
    }

    private static bool IsWithin(string candidate, string root)
    {
        var comparison = CanonicalPath.Comparison;

        if (string.Equals(candidate, root, comparison))
        {
            return true;
        }

        // Compare directory prefixes with the separator attached, so /repo-other is not treated
        // as being inside /repo.
        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;

        return candidate.StartsWith(prefix, comparison);
    }
}
