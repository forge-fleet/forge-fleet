namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Why a lease stopped being held. A lease row records only <see cref="Lease.EndedAt"/>; the same column
/// carries both an expiry the platform noticed and a release a worker asked for, which are two different
/// operational facts — an expiry means work stopped on its own, a release means it stopped on purpose.
/// SPEC §16.11, §19.2, ADR-0021.
/// </summary>
/// <remarks>
/// A closed vocabulary rather than a lookup table, like every other set in this project: a writer cannot
/// insert a value outside it, and a consumer can switch exhaustively on the name it reads. The stored form
/// is the name, because the reader branches on it in a metric label.
/// </remarks>
public static class LeaseEndReasons
{
    /// <summary>The lease lapsed and the platform closed it at its expiry instant, without being asked.</summary>
    public const string Expired = nameof(Expired);

    /// <summary>The holder handed the lease back, as a worker does on shutdown. SPEC §16.4.</summary>
    public const string Released = nameof(Released);

    /// <summary>
    /// Whether <paramref name="lease"/> ended by expiry rather than release. The store writes
    /// <c>EndedAt = ExpiresAt</c> for an expiry and the release instant for a release, so the two are
    /// distinguishable without a second column — but only for an ended lease.
    /// </summary>
    public static string? Of(Lease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);

        return FromTimestamps(lease.EndedAt, lease.ExpiresAt);
    }

    /// <summary>
    /// The same classification from the two column values, so a caller that projects <c>EndedAt</c> and
    /// <c>ExpiresAt</c> straight out of a query applies the rule here rather than restating its equality in
    /// SQL — one copy of the rule, whichever side of the wire it runs on. ADR-0021, ADR-0037.
    /// </summary>
    public static string? FromTimestamps(DateTimeOffset? endedAt, DateTimeOffset expiresAt)
    {
        if (endedAt is not { } ended)
        {
            return null;
        }

        return ended == expiresAt ? Expired : Released;
    }
}
