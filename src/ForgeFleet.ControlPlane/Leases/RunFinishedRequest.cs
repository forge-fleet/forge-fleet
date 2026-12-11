using System.Text.Json.Serialization;
using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The Supervisor's claim that the runtime for a run it leases has ended, and why. The lease and epoch are
/// required so the report is fenced; a body that omits either is refused rather than defaulted. The outcome is
/// the Supervisor's claim, while the state change it enables remains the platform's. SPEC §11.2, §11.4, §11.3.
/// </summary>
public sealed class RunFinishedRequest
{
    public long LeaseId { get; init; }
    public long? LeaseEpoch { get; init; }

    /// <summary>
    /// The adapter's terminal result as <c>Completed</c> or <c>Failed</c>. A missing value is refused rather
    /// than treated as a success, because a finish with no outcome would leave a terminal run without one.
    /// SPEC §11.2.
    /// </summary>
    public AgentRunOutcome? Outcome { get; init; }

    /// <summary>Present so a mistyped field is reported rather than ignored. SPEC §16.3.</summary>
    [JsonExtensionData]
    public Dictionary<string, object>? UnknownFields { get; init; }
}
