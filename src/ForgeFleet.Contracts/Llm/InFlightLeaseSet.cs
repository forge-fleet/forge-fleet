namespace ForgeFleet.Contracts.Llm;

/// <summary>
/// The in-flight claims of one grant, each carrying its own lease expiry. Every question it answers
/// is a pure function over an immutable snapshot, so the rule that decides how many requests are
/// live is unit-tested without a database and the store only reads and persists it. SPEC §15.2.
/// </summary>
/// <remarks>
/// The count is derived from expiries rather than trusted as a stored counter. A stored counter can
/// only be decremented by the process that incremented it, so a process that dies between claiming
/// and releasing leaves the attempt refused; a lease is released by the passage of time instead.
/// See ADR-0012.
/// </remarks>
public sealed record InFlightLeaseSet
{
    public static InFlightLeaseSet Empty { get; } = new([]);

    private readonly IReadOnlyList<InFlightLease> _leases;

    public InFlightLeaseSet(IEnumerable<InFlightLease> leases)
    {
        ArgumentNullException.ThrowIfNull(leases);
        _leases = [.. leases];
    }

    public IReadOnlyList<InFlightLease> Leases => _leases;

    /// <summary>The claims that still hold a slot. An expired claim holds nothing.</summary>
    public IReadOnlyList<InFlightLease> LiveAt(DateTimeOffset now) =>
        [.. _leases.Where(lease => lease.IsLiveAt(now))];

    /// <summary>
    /// How many slots count against the concurrency cap. An expired lease is not counted, which is
    /// how a claim whose process died stops blocking the attempt. SPEC §15.2.
    /// </summary>
    public int LiveCountAt(DateTimeOffset now) => _leases.Count(lease => lease.IsLiveAt(now));

}
