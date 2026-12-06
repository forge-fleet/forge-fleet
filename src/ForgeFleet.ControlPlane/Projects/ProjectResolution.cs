using Microsoft.AspNetCore.Http;

namespace ForgeFleet.ControlPlane.Projects;

/// <summary>
/// The outcome of deriving a project from a token: either a resolved project id or the refusal to
/// return. It is a closed result rather than a record with two nullable members, so a caller reads the
/// id only after the refusal case is excluded and needs no null-forgiving operator to do it.
/// </summary>
public abstract record ProjectResolution
{
    private ProjectResolution()
    {
    }

    /// <summary>The project the caller may act in.</summary>
    public sealed record Resolved(long ProjectId) : ProjectResolution;

    /// <summary>The refusal to return to the caller.</summary>
    public sealed record Refused(IResult Refusal) : ProjectResolution;

    public static ProjectResolution Resolve(long projectId) => new Resolved(projectId);

    public static ProjectResolution Reject(IResult refusal) => new Refused(refusal);
}
