namespace ForgeFleet.Worker;

/// <summary>
/// The operator's choice of agent runtime and the Job shape it runs in. It is a separate section from the workspace
/// template because an attempt namespace can exist without an agent — the Worker's own tests do that — while starting an
/// agent needs an image and means the run is now executing (SPEC §16.7, §16.8).
/// </summary>
public sealed class WorkspaceAgentOptions
{
    public const string SectionName = "Worker:Workspace:Agent";

    /// <summary>
    /// Whether the Worker creates the attempt Job. Off by default: a Worker that provisions a namespace but starts no
    /// agent is what the existing tests and a Control-Plane-only setup expect, and starting an image is a decision an
    /// operator makes explicitly.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The agent image, pinned by digest. Required when enabled: the local install's gate refuses a tag-only reference,
    /// and a re-pointed tag would change what an attempt runs without a change in Git (SEC-08).
    /// </summary>
    public string? Image { get; set; }

    /// <summary>The entrypoint the image documents. Empty keeps the image's own <c>ENTRYPOINT</c>.</summary>
    public string Command { get; set; } = "/usr/local/bin/forge-fleet-entrypoint";

    /// <summary>The workspace mount inside the agent container.</summary>
    public string WorkspacePath { get; set; } = "/workspace";

    /// <summary>Retries before the Job is Failed.</summary>
    public int BackoffLimit { get; set; } = 1;

    /// <summary>The uid the agent runs as; the image's own, so the shared workspace has one owner.</summary>
    public long RunAsUser { get; set; } = 10001;

    /// <summary>
    /// The startup rule for an enabled agent: an image is required and it must be digest-pinned. Kept here so the host
    /// and a test use one predicate, and so a tag-only image is a startup failure rather than an attempt that runs
    /// something nobody pinned (SEC-08, SPEC §19).
    /// </summary>
    public static bool SatisfiesEnabledRequirements(WorkspaceAgentOptions agent) =>
        !agent.Enabled
        || (!string.IsNullOrWhiteSpace(agent.Image) && agent.Image.Contains("@sha256:", StringComparison.Ordinal));
}
