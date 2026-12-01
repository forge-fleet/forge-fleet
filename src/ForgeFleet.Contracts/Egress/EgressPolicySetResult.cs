namespace ForgeFleet.Contracts.Egress;

/// <summary>
/// The outcome of validating a catalog or resolving an assignment: either a value or the list of
/// problems. Returned rather than thrown so a reconciler can log a bad catalog and keep the last
/// known-good policy, which is the fail-closed behaviour docs/egress-profiles.md §9.3 requires.
/// </summary>
public abstract record EgressPolicySetResult
{
    private EgressPolicySetResult()
    {
    }

    public sealed record Success(EgressProfileSet Profiles) : EgressPolicySetResult;

    public sealed record Failure(IReadOnlyList<string> Errors) : EgressPolicySetResult;
}

/// <summary>
/// The same outcome for a resolved value. Separate type because C# does not allow two records with
/// the same name in one scope, and one type per file keeps the two result shapes obvious.
/// </summary>
public abstract record EgressPolicySetResult<T>
{
    private EgressPolicySetResult()
    {
    }

    public sealed record Success(T Value) : EgressPolicySetResult<T>;

    public sealed record Failure(IReadOnlyList<string> Errors) : EgressPolicySetResult<T>;
}
