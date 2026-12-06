namespace ForgeFleet.ControlPlane.Projects;

/// <summary>
/// A project the endpoint has already validated and given a server-assigned id and owner. It is the
/// store's input, separate from the HTTP request so persistence never sees the wire shape. The owner
/// comes from the authenticated identity rather than the body. SPEC §9.1, §10, ADR-0030.
/// </summary>
public sealed record NewProject
{
    public required string OwnerActorId { get; init; }
    public required string DisplayName { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}
