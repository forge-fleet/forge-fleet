namespace ForgeFleet.Contracts.Runtime;

using ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// A steering instruction handed to the adapter. The mode is explicit so an unsupported
/// mode fails rather than degrading. The optional steer key is the attempt credential the Supervisor already holds;
/// carrying it here lets the adapter refuse a missing or mismatched key before any channel request. SPEC §16.3.
/// </summary>
public sealed record AgentInstruction(
    string Message,
    DeliveryMode Mode,
    string ActorId,
    string? SteerKey = null)
{
    /// <summary>Never renders the attempt credential. SPEC §16.3, ADR-0043.</summary>
    public override string ToString() =>
        $"AgentInstruction(actorId={ActorId}, mode={Mode}, steerKey={(SteerKey is null ? "none" : "present")})";
}
