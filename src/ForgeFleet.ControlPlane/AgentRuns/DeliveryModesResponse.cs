using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The delivery-mode half of the read. <see cref="Modes"/> maps each mode to whether it may be
/// advertised, and <see cref="Status"/> with <see cref="Reason"/> says why the word is <c>unknown</c>.
/// SPEC §16.3, LC-02.
/// </summary>
/// <param name="Status">
/// The word a surface shows: <c>unknown</c> when no adapter has reported, <c>confirmed</c> when one has.
/// It is the explicit answer LC-02 requires instead of a default.
/// </param>
/// <param name="Reason">Why the modes are unknown, or <see langword="null"/> when they are known.</param>
/// <param name="Modes">One entry per delivery mode, each <see langword="null"/> or <see langword="true"/>.</param>
public sealed record DeliveryModesResponse(
    string Status,
    string? Reason,
    IReadOnlyDictionary<DeliveryMode, bool?> Modes)
{
    /// <summary>No adapter has reported, so nothing is advertised. SPEC §16.3, LC-02.</summary>
    public const string UnknownStatus = "unknown";

    /// <summary>An adapter reported its modes, so the map is its answer.</summary>
    public const string ConfirmedStatus = "confirmed";

    /// <summary>
    /// Why nothing is advertised: the honest answer for a platform with no runtime adapter. It is not a
    /// silent substitution to "unsupported" — it says the platform has no answer. SPEC §16.3, LC-02.
    /// </summary>
    public const string NoAdapterReason =
        "No runtime adapter has reported its delivery modes to the Control Plane, so none is advertised as supported. SPEC §16.3, LC-02.";

    /// <summary>Every mode unknown, with <see cref="NoAdapterReason"/>.</summary>
    public static DeliveryModesResponse Unknown { get; } = new(
        UnknownStatus,
        NoAdapterReason,
        Enum.GetValues<DeliveryMode>().ToDictionary(mode => mode, _ => (bool?)null));
}
