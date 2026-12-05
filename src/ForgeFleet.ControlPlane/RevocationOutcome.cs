namespace ForgeFleet.ControlPlane;

/// <summary>
/// The Gateway's answer to a revoke, as the Control Plane needs it. <see cref="AttemptFound"/> is false
/// only when the Gateway holds no grant for the attempt at all; <see cref="RevokedCount"/> is the number
/// of credentials withdrawn, so zero on a known attempt means "nothing was live", which is success for
/// a Kill that must not be refused merely because Finalizing revoked the ordinary scope already.
/// SPEC §16.2, §15.2, ADR-0026.
/// </summary>
public sealed record RevocationOutcome(bool AttemptFound, int RevokedCount)
{
    public static RevocationOutcome Unknown { get; } = new(AttemptFound: false, RevokedCount: 0);

    public static RevocationOutcome Withdrawn(int revokedCount) => new(AttemptFound: true, revokedCount);
}
