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
    /// The startup rule for an enabled workspace: the storage class, PVC size, reclaim policy, every
    /// rendered peer, the reconcile interval, and the cleanup bound must all be present. Kept here so the
    /// host and a test use one predicate rather than two that can drift.
    /// </summary>
    /// <remarks>
    /// Every required value the template renders is checked, not just the Gateway: the peer namespaces and
    /// ports, and the reclaim policy. <see cref="WorkspaceDesiredState.Validate"/> rejects a namespace that is
    /// not a DNS-1123 label or an out-of-range port on <em>any</em> peer, and <see cref="WorkspaceTemplate"/>
    /// rejects a blank reclaim policy; neither exception is a provision outcome the loop retries, so a value
    /// this predicate accepted but the template refused would let the Worker register, claim a run, and then
    /// fault the hosted service on a configuration the startup gate called valid (SPEC §17 SEC-03, §19).
    /// </remarks>
    public static bool SatisfiesEnabledRequirements(WorkspaceOptions workspace) =>
        !workspace.Enabled
        || (!string.IsNullOrWhiteSpace(workspace.StorageClass)
            && !string.IsNullOrWhiteSpace(workspace.PvcSize)
            && !string.IsNullOrWhiteSpace(workspace.ReclaimPolicy)
            && IsUsablePeer(workspace.EgressProxy.Namespace, workspace.EgressProxy.Port)
            && IsUsablePeer(workspace.Gateway.Namespace, workspace.Gateway.Port)
            && IsUsablePeer(workspace.Dns.Namespace, workspace.Dns.Port)
            && workspace.ReconcileInterval > TimeSpan.Zero
            && workspace.MaxCleanupPerPass > 0
            && LimitRangeFitsQuota(workspace));

    /// <summary>
    /// A peer is usable when it names a namespace the renderer can select and a port a NetworkPolicy can
    /// express. The namespace check is the same DNS-1123 rule <see cref="WorkspaceDesiredState.Validate"/>
    /// applies, so the startup gate and the template cannot accept different values.
    /// </summary>
    private static bool IsUsablePeer(string? peerNamespace, int port) =>
        WorkspacePeerNamespace.IsValid(peerNamespace) && port is > 0 and <= 65535;

    /// <summary>
    /// Whether one container's LimitRange defaults fit inside the namespace quota. The agent Job takes both its requests
    /// and its limits from the LimitRange, so a default above either quota total is a Job that admission refuses — and the
    /// refusal arrives after the Worker has passed its authority probe, which makes it a provisioning failure that retries
    /// rather than a startup one. All four pairs are compared: requests against the quota's request totals and limits
    /// against its limit totals, because the quota tracks them separately. A value this cannot parse is treated as fitting,
    /// so the check never refuses a configuration it does not understand (SPEC §16.8).
    /// </summary>
    private static bool LimitRangeFitsQuota(WorkspaceOptions workspace)
    {
        static bool Fits(string? perContainer, string? total) =>
            !TryParseQuantity(perContainer, out var small)
            || !TryParseQuantity(total, out var large)
            || small <= large;

        return Fits(workspace.LimitRange.DefaultRequestCpu, workspace.Quota.RequestsCpu)
            && Fits(workspace.LimitRange.DefaultRequestMemory, workspace.Quota.RequestsMemory)
            && Fits(workspace.LimitRange.DefaultCpu, workspace.Quota.LimitsCpu)
            && Fits(workspace.LimitRange.DefaultMemory, workspace.Quota.LimitsMemory);
    }

    /// <summary>
    /// A Kubernetes quantity as a comparable number, in the unit the value is expressed in. Only the forms the template
    /// documents are understood — a plain number, `m`, `Mi`, `Gi` — and anything else returns <see langword="false"/> so the
    /// caller can decline to judge it.
    /// </summary>
    private static bool TryParseQuantity(string? value, out double quantity)
    {
        quantity = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();
        var multiplier = 1d;
        foreach (var (suffix, factor) in (ReadOnlySpan<(string, double)>)[("Gi", 1024d * 1024 * 1024), ("Mi", 1024d * 1024), ("m", 0.001d)])
        {
            if (!text.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            multiplier = factor;
            text = text[..^suffix.Length];
            break;
        }

        if (!double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        quantity = parsed * multiplier;
        return quantity >= 0;
    }

    /// <summary>The operator-facing refusal used by startup validation.</summary>
    public const string EnabledRequirementsMessage =
        "Worker:Workspace with Enabled=true requires StorageClass, PvcSize, ReclaimPolicy, a DNS-1123 namespace and a 1..65535 port for EgressProxy, Gateway, and Dns, a positive ReconcileInterval, MaxCleanupPerPass, and a LimitRange whose per-container requests and limits fit inside the quota.";

    /// <summary>How often the reconciler converges a held workspace and drains cleanup work.</summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The most finished runs whose namespaces one pass reclaims, so a backlog drains in bounded steps.</summary>
    public int MaxCleanupPerPass { get; set; } = 10;
}
