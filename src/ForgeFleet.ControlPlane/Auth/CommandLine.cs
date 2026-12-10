namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// Reads <c>--name value</c> pairs and switches out of an argument list. A small parser rather than a command-line
/// package: the surface is a handful of flags, and a package would be a dependency for a host command.
/// </summary>
/// <remarks>
/// Unknown options are refused, not ignored. A typo such as <c>--capability kill</c> would otherwise fall back to the
/// default capabilities, which include <c>kill</c> and <c>finalize</c>: a mistyped flag that grants more authority than the
/// operator asked for is worse than a command that stops. ADR-0047.
/// </remarks>
public sealed class CommandLine
{
    /// <summary>
    /// Whether <paramref name="args"/> invoke <paramref name="verb"/>. The verb is the first argument, not any argument:
    /// `Array.IndexOf` made `users create --username migrate` look like a `migrate` invocation, and `migrate` is dispatched
    /// before `users`, so that command printed "migrations applied" and did nothing. A leading `--` is skipped because the
    /// .NET host may pass it before the verb. ADR-0003, ADR-0047.
    /// </summary>
    public static bool IsVerb(string[] args, string verb)
    {
        ArgumentNullException.ThrowIfNull(args);
        var index = args.Length > 0 && args[0] == "--" ? 1 : 0;
        return args.Length > index && string.Equals(args[index], verb, StringComparison.Ordinal);
    }

    private readonly List<KeyValuePair<string, string>> _pairs;

    private CommandLine(List<KeyValuePair<string, string>> pairs) => _pairs = pairs;

    public static CommandLine? Parse(
        string[] args,
        string[] valueOptions,
        string[] switches,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(valueOptions);
        ArgumentNullException.ThrowIfNull(switches);

        var pairs = new List<KeyValuePair<string, string>>();
        var index = 0;
        while (index < args.Length)
        {
            var name = args[index];
            if (switches.Contains(name, StringComparer.Ordinal))
            {
                pairs.Add(new(name, string.Empty));
                index++;
                continue;
            }

            if (!valueOptions.Contains(name, StringComparer.Ordinal))
            {
                error = $"Unknown option '{name}'. Known options: {string.Join(", ", [.. valueOptions, .. switches])}.";
                return null;
            }

            if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                error = $"Option '{name}' needs a value.";
                return null;
            }

            pairs.Add(new(name, args[index + 1]));
            index += 2;
        }

        error = null;
        return new CommandLine(pairs);
    }

    public string? Value(string name) =>
        _pairs.LastOrDefault(pair => string.Equals(pair.Key, name, StringComparison.Ordinal)).Value is { Length: > 0 } value
            ? value
            : null;

    /// <summary>Every value a repeatable option was given, in order.</summary>
    public IReadOnlyList<string> Values(string name) =>
        _pairs.Where(pair => string.Equals(pair.Key, name, StringComparison.Ordinal))
            .Select(pair => pair.Value)
            .Where(value => value.Length > 0)
            .ToList();

    public bool Bool(string name) =>
        _pairs.Exists(pair => string.Equals(pair.Key, name, StringComparison.Ordinal));

    /// <summary>
    /// A numeric option, or <see langword="null"/> when it is absent. A value that is present but not a number is an
    /// error, not a fallback: <c>--project-id abc</c> must not silently become project 1. ADR-0047.
    /// </summary>
    public long? Long(string name, out string? error)
    {
        error = null;
        var text = Value(name);
        if (text is null)
        {
            return null;
        }

        if (long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            return parsed;
        }

        error = $"Option '{name}' must be a positive integer, got '{text}'.";
        return null;
    }
}
