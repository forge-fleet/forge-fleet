namespace ForgeFleet.Worker;

/// <summary>
/// The agent Job one attempt runs, as plain values. Every field is operator configuration or the attempt's own
/// identifiers; nothing here comes from a request, so an attempt cannot change its image, its credential, or its
/// privileges (SPEC §16.8, §17 SEC-02, ADR-0028).
/// </summary>
/// <remarks>
/// The shape follows the documented example Pod: non-root uid 10001, no automounted ServiceAccount token, and the
/// image's own entrypoint. The Supervisor and Pi configuration inside the image is the image's business; the Job only
/// says which attempt it is and where its workspace is.
/// </remarks>
public sealed record WorkspaceAgentSpec
{
    /// <summary>The Job's name, derived from the attempt id and lease epoch so a requeue is a different Job.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The lease epoch this Job belongs to. It is the label the reconcile path compares with the live Job, so a Failed Job
    /// from an older epoch is replaced and a Failed Job from the current epoch is left for the Control Plane to fail.
    /// </summary>
    public required long LeaseEpoch { get; init; }

    /// <summary>The agent image, digest-pinned by the operator. A tag alone is refused by the chart's own check.</summary>
    public required string Image { get; init; }

    /// <summary>The entrypoint the image documents. Empty means the image's own <c>ENTRYPOINT</c>.</summary>
    public string Command { get; init; } = "/usr/local/bin/forge-fleet-entrypoint";

    /// <summary>How many times the Job is retried before it is Failed. One retry absorbs a transient image pull.</summary>
    public int BackoffLimit { get; init; } = 1;

    /// <summary>The workspace mount every agent sees. The same path the Supervisor documents.</summary>
    public string WorkspacePath { get; init; } = "/workspace";

    /// <summary>The user and group the container runs as; the image's own uid, so a shared volume has one owner.</summary>
    public long RunAsUser { get; init; } = 10001;

    /// <summary>
    /// The container's limits. They come from the operator's quota, not from a constant in the renderer: a Job asking for
    /// more than the namespace's <see cref="WorkspaceQuotaSpec"/> allows is refused by admission with a 403 that looks
    /// like an authority denial, and the Worker would stop taking work over a value it set itself (SPEC §16.8).
    /// </summary>
    public required WorkspaceAgentResources Resources { get; init; }
}
