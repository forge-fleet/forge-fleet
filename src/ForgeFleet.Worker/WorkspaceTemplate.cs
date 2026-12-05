namespace ForgeFleet.Worker;

/// <summary>
/// Renders <see cref="WorkspaceDesiredState"/> from a fixed template. There is no arbitrary PodSpec, Secret,
/// or manifest on this path: every field comes from <see cref="WorkspaceOptions"/> or the attempt's own
/// identifiers, and the shape is closed (SPEC §16.8, §17 SEC-02, SEC-03, ADR-0028).
/// </summary>
/// <remarks>
/// The template is a pure function of the attempt and the operator's configuration, so the same attempt
/// always renders the same desired state. That is what makes a retry converge on what a previous pass
/// created rather than computing a second, different object (ADR-0028).
/// </remarks>
public sealed class WorkspaceTemplate(WorkspaceOptions options)
{
    /// <summary>
    /// The desired state for <paramref name="attemptId"/> on <paramref name="runId"/>, validated before it is
    /// returned so a model that fails a negative control is never rendered or applied.
    /// </summary>
    public WorkspaceDesiredState Render(string runId, string attemptId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(attemptId);

        var labels = WorkspaceLabels.For(runId, attemptId);

        var state = new WorkspaceDesiredState
        {
            Namespace = AttemptWorkspaceNames.Namespace(attemptId),
            Labels = labels.ToDictionary(),
            WorkspacePvc = new WorkspacePvcSpec
            {
                Name = AttemptWorkspaceNames.WorkspacePvc(attemptId),
                Size = Required(options.PvcSize, nameof(options.PvcSize)),
                StorageClass = Required(options.StorageClass, nameof(options.StorageClass)),
                ReclaimPolicy = Required(options.ReclaimPolicy, nameof(options.ReclaimPolicy)),
            },
            Quota = new WorkspaceQuotaSpec
            {
                Name = AttemptWorkspaceNames.ResourceQuota(attemptId),
                RequestsCpu = options.Quota.RequestsCpu,
                RequestsMemory = options.Quota.RequestsMemory,
                LimitsCpu = options.Quota.LimitsCpu,
                LimitsMemory = options.Quota.LimitsMemory,
                Pods = options.Quota.Pods,
                PersistentVolumeClaims = options.Quota.PersistentVolumeClaims,
                RequestsStorage = options.Quota.RequestsStorage,
            },
            LimitRange = new WorkspaceLimitRangeSpec
            {
                Name = AttemptWorkspaceNames.LimitRange(attemptId),
                DefaultRequestCpu = options.LimitRange.DefaultRequestCpu,
                DefaultRequestMemory = options.LimitRange.DefaultRequestMemory,
                DefaultCpu = options.LimitRange.DefaultCpu,
                DefaultMemory = options.LimitRange.DefaultMemory,
            },
            ServiceAccount = new WorkspaceServiceAccountSpec { AutomountServiceAccountToken = false },
            Network = new WorkspaceNetworkSpec
            {
                PolicyTypes = [NetworkPolicyType.Ingress, NetworkPolicyType.Egress],
                DefaultDenyPolicyName = AttemptWorkspaceNames.DefaultDenyPolicy(attemptId),
                AllowPolicyName = AttemptWorkspaceNames.AllowPolicy(attemptId),
                AllowedPeers =
                [
                    new WorkspacePeerSpec { Namespace = options.EgressProxy.Namespace, Port = options.EgressProxy.Port },
                    new WorkspacePeerSpec { Namespace = options.Dns.Namespace, Port = options.Dns.Port },
                ],
            },
        };

        state.Validate();
        return state;
    }

    /// <summary>
    /// A value the template cannot render without. Refusing here is a startup-time-shaped failure promoted to
    /// render time: the Worker's host validates these too, so a blank one is a bug rather than a request.
    /// </summary>
    private static string Required(string? value, string name) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException(
                $"Worker:Workspace:{name} is required to render a workspace template; refusing to provision without it.")
            : value;
}
