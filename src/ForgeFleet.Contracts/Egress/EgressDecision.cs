namespace ForgeFleet.Contracts.Egress;

/// <summary>
/// The answer to "may this workload reach this destination on this port". A closed value so a
/// caller cannot represent "allowed with a denial reason" and the audit code always has an answer.
/// docs/egress-profiles.md §3.1.
/// </summary>
public readonly record struct EgressDecision
{
    private EgressDecision(bool isAllowed, EgressDenialReason reason)
    {
        IsAllowed = isAllowed;
        Reason = reason;
    }

    public bool IsAllowed { get; }

    public EgressDenialReason Reason { get; }

    public static EgressDecision Allow() => new(true, EgressDenialReason.None);

    public static EgressDecision Deny(EgressDenialReason reason) =>
        new(false, reason == EgressDenialReason.None ? EgressDenialReason.DomainNotAllowed : reason);
}
