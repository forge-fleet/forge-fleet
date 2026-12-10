namespace ForgeFleet.ControlPlane.Auth;

/// <summary>
/// Who a token is minted for, independent of how it is signed. The console sign-in and the <c>token</c> command both
/// name a subject, a project, and a capability set, so neither can describe a credential the other could not. The
/// project is optional because a worker belongs to no project: it acts on runs, not inside one (SPEC §10, ADR-0030,
/// ADR-0031, ADR-0047).
/// </summary>
public sealed record AccessTokenSubject
{
    /// <summary>The <c>sub</c> claim. For a worker it must equal the worker id the Control Plane is called with.</summary>
    public required string ActorId { get; init; }

    /// <summary>The project claim, or <see langword="null"/> for a caller that is not project-scoped.</summary>
    public long? ProjectId { get; init; }

    /// <summary>The capability claims, in the closed vocabulary of <see cref="Authorization.ControlPlaneCapabilities"/>.</summary>
    public required IReadOnlyCollection<string> Capabilities { get; init; }
}
