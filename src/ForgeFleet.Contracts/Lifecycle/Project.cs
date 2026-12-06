namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// A project a run is bound to, as the domain sees it. It is a value rather than a persistence row so a
/// service can report a project without depending on the schema (ADR-0030, SPEC §10).
/// </summary>
public sealed record Project(long ProjectId, string OwnerActorId, string DisplayName, DateTimeOffset CreatedAt);
