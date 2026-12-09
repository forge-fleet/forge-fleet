namespace ForgeFleet.Worker;

/// <summary>
/// How the Worker provisions a per-attempt workspace: the fixed size, storage, quota, and peers its
/// template renders. Every value here is operator configuration, never a request field, so an attempt
/// cannot widen its own quota or weaken its Pod Security (SPEC §17 SEC-02, SEC-03, §16.8).
/// </summary>
/// <remarks>
/// Disabled by default so a developer running the Worker against a Control Plane without a cluster is
/// not forced to have one. When enabled, startup refuses to begin without a resolvable Kubernetes
/// configuration and a cluster that lets this Worker create a namespace; it never falls back to another
/// namespace (<see cref="KubernetesWorkspaceCluster"/>).
/// </remarks>
public sealed class WorkspaceOptions
{
    public const string SectionName = "Worker:Workspace";

    /// <summary>Whether this Worker provisions and deletes attempt workspaces.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The StorageClass the workspace PVC uses. Required when enabled: an unset StorageClass would take a
    /// cluster default whose reclaim policy nobody chose, and the reclaim policy is what the retention
    /// rule depends on. SPEC §16.8.
    /// </summary>
    public string? StorageClass { get; set; }

    /// <summary>
    /// The reclaim policy the configured StorageClass must carry. The PVC does not carry one — it is a
    /// property of the StorageClass in Kubernetes — so the Worker asserts it rather than assuming it.
    /// <c>Delete</c> reclaims the volume with the namespace; <c>Retain</c> preserves it for recovery.
    /// </summary>
    public string ReclaimPolicy { get; set; } = "Delete";

    /// <summary>The workspace PVC's requested size, for example <c>10Gi</c>.</summary>
    public string PvcSize { get; set; } = "10Gi";

    /// <summary>The per-attempt <c>ResourceQuota</c>. Bounded by policy, never by the attempt.</summary>
    public WorkspaceQuotaOptions Quota { get; set; } = new();

    /// <summary>Per-container defaults, so a container that forgets a limit still gets a bounded one.</summary>
    public WorkspaceLimitRangeOptions LimitRange { get; set; } = new();

    /// <summary>The enforcing proxy a workspace may reach, besides DNS and the Gateway.</summary>
    public WorkspaceEgressProxyOptions EgressProxy { get; set; } = new();

    /// <summary>
    /// The LLM Gateway, which an attempt reaches directly for model calls. The Gateway's own ingress
    /// policy admits attempt namespaces in return, so neither side has to be opened to the cluster
    /// (SPEC §6.2, §15, §17 SEC-03).
    /// </summary>
    public WorkspaceGatewayOptions Gateway { get; set; } = new();

    /// <summary>Cluster DNS, which the proxy allow rule and name resolution both need.</summary>
    public WorkspaceDnsOptions Dns { get; set; } = new();

    /// <summary>
    /// The startup rule for an enabled workspace: the storage class, PVC size, Gateway peer, reconcile
    /// interval, and cleanup bound must all be present. Kept here so the host and a test use one predicate
    /// rather than two that can drift.
    /// </summary>
    public static bool SatisfiesEnabledRequirements(WorkspaceOptions workspace) =>
        !workspace.Enabled
        || (!string.IsNullOrWhiteSpace(workspace.StorageClass)
            && !string.IsNullOrWhiteSpace(workspace.PvcSize)
            && !string.IsNullOrWhiteSpace(workspace.Gateway.Namespace)
            && workspace.Gateway.Port is > 0 and <= 65535
            && workspace.ReconcileInterval > TimeSpan.Zero
            && workspace.MaxCleanupPerPass > 0);

    /// <summary>The operator-facing refusal used by startup validation.</summary>
    public const string EnabledRequirementsMessage =
        "Worker:Workspace with Enabled=true requires StorageClass, PvcSize, Gateway:Namespace, a positive Gateway:Port, a positive ReconcileInterval, and MaxCleanupPerPass.";

    /// <summary>How often the reconciler converges a held workspace and drains cleanup work.</summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The most finished runs whose namespaces one pass reclaims, so a backlog drains in bounded steps.</summary>
    public int MaxCleanupPerPass { get; set; } = 10;
}
