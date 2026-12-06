namespace ForgeFleet.ControlPlane.Workers;

/// <summary>
/// The stable codes the worker registration surface puts in a problem response's <c>reason</c>
/// extension, so a client branches on a value it can pin instead of on prose. SPEC §12.3, §19.
/// </summary>
public enum WorkerErrorCode
{
    /// <summary>
    /// The worker is registered but may not be offered new work; the extension's <c>readiness</c>
    /// field says whether it is draining, unready, or stale. SPEC §19.
    /// </summary>
    WorkerNotReady,

    /// <summary>
    /// No registration exists for the caller, so the platform cannot vouch for it. A claim or
    /// heartbeat from an unknown worker is this, not a silently served lease. SPEC §19, ADR-0025.
    /// </summary>
    WorkerNotRegistered,

    /// <summary>The registration body named a state a worker is not entitled to set. SPEC §16.3.</summary>
    UnsupportedState,

    /// <summary>A required field was absent, blank, or of the wrong shape. SPEC §12.3.</summary>
    InvalidRequest,

    /// <summary>
    /// The worker id is longer than the stored column accepts, so it is refused at the edge rather than
    /// failing the insert as a <c>500</c>. SPEC §12.3, §16.3.
    /// </summary>
    FieldTooLong,

    /// <summary>
    /// The worker id carries a control character the text column cannot store, refused for the same
    /// reason as <see cref="FieldTooLong"/>. SPEC §16.3.
    /// </summary>
    InvalidCharacter,

    /// <summary>
    /// The worker id has leading or trailing whitespace. The id is the caller's identity and is
    /// compared exactly, so trimming it for storage would make <c>"w"</c> and <c>" w "</c> two
    /// identities addressing one row. SPEC §9.1.
    /// </summary>
    NonCanonicalWorkerId,

    /// <summary>
    /// The caller's token does not carry the <c>workers</c> capability the platform-wide registry read
    /// requires, so it is refused before the handler runs. ADR-0033.
    /// </summary>
    CapabilityRequired,
}
