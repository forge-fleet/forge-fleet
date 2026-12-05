namespace ForgeFleet.LlmGateway;

/// <summary>
/// The answer to a revoke. A null count means the Gateway holds no grant for the attempt at all, which
/// is distinct from a grant that exists with nothing left live to withdraw (count zero). The distinction
/// matters: "nothing live" is the desired end state and must not be reported as a failure, while an
/// unknown attempt is an operator or reconciliation fault the caller should surface. SPEC §15.2, LLM-04.
/// </summary>
public sealed record RevokeOutcome(bool AttemptFound, int RevokedCount)
{
    public static RevokeOutcome Unknown { get; } = new(AttemptFound: false, RevokedCount: 0);

    public static RevokeOutcome Withdrawn(int revokedCount) => new(AttemptFound: true, revokedCount);
}
