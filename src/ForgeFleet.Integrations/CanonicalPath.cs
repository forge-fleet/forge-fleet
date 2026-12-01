namespace ForgeFleet.Integrations;

/// <summary>
/// Resolves a path to the file it actually names, following symbolic links in every component.
/// </summary>
/// <remarks>
/// <see cref="Path.GetFullPath(string)"/> only makes a path absolute; it neither follows links nor
/// folds case. That is not enough to decide whether a file is inside a forbidden directory: a
/// symlink outside the checkout can point at a key inside it, and on macOS <c>/var</c> and
/// <c>/tmp</c> are themselves links, so a user-typed path never matches the canonical root.
/// SPEC §17 SEC-05.
/// </remarks>
public static class CanonicalPath
{
    /// <summary>
    /// A link chain longer than this is treated as a loop. Real paths are far shorter; the limit
    /// exists so a hostile filesystem cannot spin here.
    /// </summary>
    private const int MaxLinkDepth = 32;

    /// <summary>
    /// The real, absolute path of <paramref name="path"/>. Components that do not exist are left
    /// as written, so this is safe for a path that is about to be rejected for not existing.
    /// </summary>
    public static string Resolve(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return ResolveAbsolute(Path.GetFullPath(path), depth: 0);
    }

    /// <summary>
    /// True when the two paths name the same file or directory. Case is folded on the platforms
    /// whose default filesystem is case-insensitive, because a case variant would otherwise be
    /// read as a different location. Erring towards "same" only ever causes a refusal, which is
    /// the safe direction for a security check; erring the other way would be a bypass.
    /// </summary>
    public static StringComparison Comparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <summary>
    /// Walks the components; on the first link it finds, restarts from the link's target with the
    /// remaining components re-attached. Restarting is what makes the result fully canonical: a
    /// link target can itself contain un-normalized components such as macOS <c>/var</c>.
    /// </summary>
    private static string ResolveAbsolute(string absolute, int depth)
    {
        if (depth > MaxLinkDepth)
        {
            throw new IOException($"Too many levels of symbolic links: '{absolute}'.");
        }

        var root = Path.GetPathRoot(absolute);
        if (string.IsNullOrEmpty(root))
        {
            return absolute;
        }

        var segments = absolute[root.Length..]
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

        var current = root;
        for (var index = 0; index < segments.Length; index++)
        {
            var candidate = Path.Combine(current, segments[index]);

            if (ResolveLink(candidate) is not { } target)
            {
                current = candidate;
                continue;
            }

            var remainder = string.Join(Path.DirectorySeparatorChar, segments[(index + 1)..]);
            var combined = remainder.Length == 0 ? target : Path.Combine(target, remainder);

            return ResolveAbsolute(Path.GetFullPath(combined), depth + 1);
        }

        return current;
    }

    /// <summary>
    /// The final target of <paramref name="path"/> if it is a link, otherwise null. A missing path
    /// has no target rather than throwing, because the caller is about to reject it anyway.
    /// </summary>
    private static string? ResolveLink(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path)
                ? new DirectoryInfo(path)
                : new FileInfo(path);

            return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
        }
        catch (IOException)
        {
            // The component does not exist (or is not reachable). Leave it as written; the caller
            // still has to establish that the file exists.
            return null;
        }
    }
}
