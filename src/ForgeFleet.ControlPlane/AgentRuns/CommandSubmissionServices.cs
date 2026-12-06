using ForgeFleet.ControlPlane.Projects;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// The per-request services one command submission resolves, grouped so the endpoint signature stays
/// inside the analyzer's parameter budget without a nullable default for any of them. It has no
/// behaviour and no lifetime of its own — it is a scoped tuple over the container, not a domain
/// concept. SPEC §12.3.
/// </summary>
public sealed record CommandSubmissionServices(
    IAgentRunStore Store,
    IProjectStore Projects,
    TimeProvider TimeProvider);
