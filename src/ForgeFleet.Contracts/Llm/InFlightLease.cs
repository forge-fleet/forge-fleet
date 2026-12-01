namespace ForgeFleet.Contracts.Llm;

/// <summary>
/// One claimed request slot and the instant its owner must have renewed it by. A lease is the
/// only record of an in-flight request that survives the claim transaction, so it is what a
/// crashed process leaves behind. SPEC §15.2.
/// </summary>
public readonly record struct InFlightLease(string ClaimId, DateTimeOffset ExpiresAt)
{
    public bool IsLiveAt(DateTimeOffset now) => now < ExpiresAt;
}
