namespace ForgeFleet.Contracts.Egress;

/// <summary>
/// A validated catalog of profiles. Construction is the only place the inheritance graph is
/// checked, so every later lookup is total: a caller cannot hold a set containing a cycle or a
/// dangling reference. docs/egress-profiles.md §3.1.
/// </summary>
public sealed class EgressProfileSet
{
    private readonly IReadOnlyDictionary<string, EgressProfile> _profiles;

    private EgressProfileSet(IReadOnlyDictionary<string, EgressProfile> profiles) => _profiles = profiles;

    /// <summary>
    /// Validates names, duplicate entries, unknown inheritance targets, and cycles. Returns the
    /// problems rather than throwing so a reconciler can audit a bad catalog and keep serving the
    /// last known-good policy instead of crashing on reload. docs/egress-profiles.md §3.1, §9.3.
    /// </summary>
    public static EgressPolicySetResult Create(IEnumerable<EgressProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        var errors = new List<string>(capacity: 0);
        var byName = new Dictionary<string, EgressProfile>(StringComparer.Ordinal);

        foreach (var profile in profiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Name))
            {
                errors.Add("A profile has an empty name.");
                continue;
            }

            if (!byName.TryAdd(profile.Name, profile))
            {
                errors.Add($"Duplicate profile '{profile.Name}'.");
            }
        }

        foreach (var profile in byName.Values)
        {
            foreach (var parent in profile.Inherits)
            {
                if (!byName.ContainsKey(parent))
                {
                    errors.Add($"Profile '{profile.Name}' inherits unknown profile '{parent}'.");
                }
            }
        }

        if (errors.Count == 0)
        {
            foreach (var name in byName.Keys)
            {
                if (TryFindCycle(name, byName, out var path))
                {
                    errors.Add($"Profile inheritance cycle: {path}.");
                    break;
                }
            }
        }

        return errors.Count == 0
            ? new EgressPolicySetResult.Success(new EgressProfileSet(byName))
            : new EgressPolicySetResult.Failure(errors);
    }

    /// <summary>The profile by name, or <see langword="null"/> when the catalog has no such entry.</summary>
    public EgressProfile? Find(string name) =>
        _profiles.TryGetValue(name, out var profile) ? profile : null;

    /// <summary>
    /// Expands a set of profile names into the effective policy. Unknown names are an error, not a
    /// silent skip: a typo in an assignment must fail the run rather than start it with less
    /// network access than intended, and certainly not more.
    /// </summary>
    public EgressPolicySetResult<EgressPolicy> Resolve(
        IEnumerable<string> assignedProfiles,
        EgressLimits limits)
    {
        ArgumentNullException.ThrowIfNull(assignedProfiles);
        ArgumentNullException.ThrowIfNull(limits);

        var errors = new List<string>(capacity: 0);
        var exact = new SortedSet<string>(StringComparer.Ordinal);
        var wildcards = new SortedSet<string>(StringComparer.Ordinal);
        var denied = new SortedSet<string>(StringComparer.Ordinal);
        var ports = new SortedSet<int>();
        var visited = new HashSet<string>(StringComparer.Ordinal);

        foreach (var name in assignedProfiles)
        {
            if (Find(name) is null)
            {
                errors.Add($"Unknown egress profile '{name}'.");
                continue;
            }

            Expand(name, exact, wildcards, denied, ports, visited, errors);
        }

        if (errors.Count > 0)
        {
            return new EgressPolicySetResult<EgressPolicy>.Failure(errors);
        }

        foreach (var entry in exact.Concat(wildcards))
        {
            if (limits.IsGloballyDenied(entry))
            {
                errors.Add($"Profile set allows globally denied domain '{entry}'.");
            }
        }

        foreach (var port in ports)
        {
            if (!limits.PermittedPorts.Contains(port))
            {
                errors.Add($"Profile set allows port {port}, outside the installation maximum.");
            }
        }

        if (errors.Count > 0)
        {
            return new EgressPolicySetResult<EgressPolicy>.Failure(errors);
        }

        return new EgressPolicySetResult<EgressPolicy>.Success(new EgressPolicy
        {
            ExactDomains = [.. exact],
            WildcardDomains = [.. wildcards],
            DeniedDomains = [.. denied],
            Ports = [.. ports],
        });
    }

    private void Expand(
        string name,
        SortedSet<string> exact,
        SortedSet<string> wildcards,
        SortedSet<string> denied,
        SortedSet<int> ports,
        HashSet<string> visited,
        List<string> errors)
    {
        // Visited prevents a diamond from being expanded twice; cycles were rejected at Create, so
        // this is a work optimisation rather than the cycle guard.
        if (!visited.Add(name))
        {
            return;
        }

        var profile = Find(name)!;

        foreach (var parent in profile.Inherits)
        {
            Expand(parent, exact, wildcards, denied, ports, visited, errors);
        }

        foreach (var entry in profile.AllowedDomains)
        {
            if (!EgressDomain.TryParseEntry(entry, out var host, out var isWildcard))
            {
                errors.Add($"Profile '{name}' has invalid domain entry '{entry}'.");
                continue;
            }

            if (isWildcard)
            {
                wildcards.Add(host);
            }
            else
            {
                exact.Add(host);
            }
        }

        foreach (var entry in profile.DeniedDomains)
        {
            if (!EgressDomain.TryParseEntry(entry, out var host, out _))
            {
                errors.Add($"Profile '{name}' has invalid denied entry '{entry}'.");
                continue;
            }

            denied.Add(host);
        }

        foreach (var port in profile.AllowedPorts)
        {
            ports.Add(port);
        }
    }

    private static bool TryFindCycle(
        string start,
        IReadOnlyDictionary<string, EgressProfile> byName,
        out string path)
    {
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var trail = new List<string>();

        bool Walk(string name)
        {
            if (!visiting.Add(name))
            {
                trail.Add(name);
                return true;
            }

            trail.Add(name);

            if (byName.TryGetValue(name, out var profile))
            {
                foreach (var parent in profile.Inherits)
                {
                    if (Walk(parent))
                    {
                        return true;
                    }
                }
            }

            visiting.Remove(name);
            trail.RemoveAt(trail.Count - 1);
            return false;
        }

        var found = Walk(start);
        path = found ? string.Join(" -> ", trail) : string.Empty;
        return found;
    }
}
