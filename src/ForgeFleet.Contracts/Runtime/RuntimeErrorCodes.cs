namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// The stable error codes a runtime adapter reports when it refuses work. They travel in
/// <see cref="DeliveryResult.ErrorCode"/> and <see cref="CommandApplication.ErrorCode"/> so a caller branches on a
/// code rather than on prose, and so the platform can tell a refusal that retrying cannot fix from a transport
/// failure that it can. SPEC §16.3, §16.11.
/// </summary>
public static class RuntimeErrorCodes
{
    /// <summary>
    /// The adapter advertises no support for the requested <see cref="Lifecycle.DeliveryMode"/>. The command is
    /// refused explicitly rather than downgraded to another mode. SPEC §16.3, LC-02.
    /// </summary>
    public const string UnsupportedDeliveryMode = nameof(UnsupportedDeliveryMode);

    /// <summary>The adapter does not understand this command type at all. SPEC §16.3.</summary>
    public const string UnsupportedCommand = nameof(UnsupportedCommand);

    /// <summary>
    /// The extension channel was handed a missing or wrong attempt-scoped steer key, so the adapter refused the
    /// instruction before Pi saw it. Retrying with the same session cannot fix a credential mismatch. SPEC §16.3.
    /// </summary>
    public const string SteerKeyRejected = nameof(SteerKeyRejected);

    /// <summary>The adapter could not accept the instruction right now. Retrying may succeed.</summary>
    public const string AdapterUnavailable = nameof(AdapterUnavailable);

    /// <summary>
    /// The codes <see cref="IsPermanent"/> accepts, as a list a store can translate into SQL. Kept beside the
    /// predicate so the two cannot drift: a value added here without being recognized by <see cref="IsPermanent"/>
    /// (or the reverse) would let a permanent refusal be retried forever. SPEC §16.4.
    /// </summary>
    public static IReadOnlyList<string> PermanentCodes { get; } =
        [UnsupportedDeliveryMode, UnsupportedCommand, SteerKeyRejected];

    /// <summary>
    /// Whether a refusal with this code is permanent, so that re-delivering the same command cannot succeed. A
    /// permanent refusal ends the delivery's life; a transient one is retried. SPEC §16.3, §16.4.
    /// </summary>
    public static bool IsPermanent(string? errorCode) => PermanentCodes.Contains(errorCode);
}
