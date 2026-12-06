namespace ForgeFleet.Contracts.Audit;

/// <summary>
/// The verdict an authorization decision reached. Both halves are audited — an allow as well as a
/// refusal — because the question "why was this permitted" is as much an audit question as "why was
/// it refused". SPEC §9.1, §10, LC-08.
/// </summary>
public enum AuditDecision
{
    /// <summary>The caller held the capability the action needed.</summary>
    Allowed,

    /// <summary>The caller did not hold the capability, so the action did not run.</summary>
    Refused,
}
