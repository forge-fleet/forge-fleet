using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The body of <c>GET /v1/agent-runs/{runId}/command-permissions</c>: what a surface may offer on a run
/// right now. SPEC §16.10.
/// </summary>
/// <param name="RunId">The run the answer is about.</param>
/// <param name="State">The run's state at the read instant, which the verdicts are computed from.</param>
/// <param name="Commands">Every command type, each with its verdict and confirmation requirement.</param>
/// <param name="DeliveryModes">
/// The answer the platform can justify about each delivery mode. Nothing carries a runtime adapter's
/// <c>RuntimeCapabilities</c> to the Control Plane yet (§27), so every entry is unknown with a reason —
/// never a default of "supported". SPEC §16.3, LC-02.
/// </param>
public sealed record CommandPermissionsResponse(
    long RunId,
    AgentRunState State,
    IReadOnlyList<CommandPermissionResponse> Commands,
    DeliveryModesResponse DeliveryModes);
