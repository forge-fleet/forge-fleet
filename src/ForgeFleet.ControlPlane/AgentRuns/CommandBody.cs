using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The outcome of validating a submitted command body: either the values the command is built from, or
/// the refusal to return. A closed result rather than <c>out</c> parameters, so validation decides and
/// construction receives, and the handler reads a value only after excluding the refusal — the same
/// shape <see cref="Projects.ProjectResolution"/> uses. SPEC §9.1, §12.3.
/// </summary>
public abstract record CommandBody
{
    /// <summary>A body whose type and (for an extension) limits are usable.</summary>
    public sealed record Valid(AgentCommandType Type, BudgetExtension? BudgetExtension) : CommandBody;

    /// <summary>The refusal to return to the caller.</summary>
    public sealed record Refused(IResult Refusal) : CommandBody;
}
