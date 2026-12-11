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
public sealed class WorkspaceTemplate(WorkspaceOptions options, WorkspaceAgentOptions agent)
{
    /// <summary>
    /// The desired state for <paramref name="attemptId"/> on <paramref name="runId"/>, validated before it is
    /// returned so a model that fails a negative control is never rendered or applied.
    /// </summary>
    public WorkspaceDesiredState Render(long runId, string attemptId, long leaseEpoch = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(runId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(leaseEpoch);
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
                    // The proxy is reached over TCP only: it is an HTTP CONNECT proxy, not a DNS server.
                    new WorkspacePeerSpec
                    {
                        Namespace = options.EgressProxy.Namespace,
                        Ports = [new WorkspacePeerPort("TCP", options.EgressProxy.Port)],
                    },
                    // The LLM Gateway is a direct peer, not a destination through the proxy: the attempt token
                    // is the credential and the Gateway enforces budget and model policy itself (SPEC §6.2,
                    // §15). Its namespace is required because an omitted peer would let the workspace render
                    // and then fail its first model request (SPEC §17 SEC-03).
                    new WorkspacePeerSpec
                    {
                        Namespace = Required(options.Gateway.Namespace, $"{nameof(options.Gateway)}:{nameof(options.Gateway.Namespace)}"),
                        Ports = [new WorkspacePeerPort("TCP", options.Gateway.Port)],
                    },
                    // DNS answers on UDP 53 and, for truncated responses, TCP 53. Resolvers query UDP first, so
                    // a policy that allowed only TCP would drop name resolution inside the workspace.
                    new WorkspacePeerSpec
                    {
                        Namespace = options.Dns.Namespace,
                        Ports = [new WorkspacePeerPort("UDP", options.Dns.Port), new WorkspacePeerPort("TCP", options.Dns.Port)],
                    },
                ],
            },
        };

        if (agent.Enabled)
        {
            state = state with
            {
                Agent = new WorkspaceAgentSpec
                {
                    // The epoch is part of the name, so a run requeued at a higher epoch starts a new Job rather than
                    // reading the dead one. A same-epoch pass renders the same name, so convergence is a read.
                    Name = AttemptWorkspaceNames.AgentJob(attemptId, leaseEpoch),
                    LeaseEpoch = leaseEpoch,
                    Image = Required(agent.Image, "Agent:Image"),
                    Command = agent.Command,
                    BackoffLimit = agent.BackoffLimit,
                    WorkspacePath = agent.WorkspacePath,
                    RunAsUser = agent.RunAsUser,
                    // The LimitRange's per-container defaults, not the quota's namespace totals: one agent consuming the
                    // whole namespace budget would leave nothing for a sidecar, and a hard-coded constant could exceed a
                    // lowered quota and be refused by admission (SPEC §16.8).
                    Resources = new WorkspaceAgentResources
                    {
                        RequestsCpu = options.LimitRange.DefaultRequestCpu,
                        RequestsMemory = options.LimitRange.DefaultRequestMemory,
                        LimitsCpu = options.LimitRange.DefaultCpu,
                        LimitsMemory = options.LimitRange.DefaultMemory,
                    },
                },
            };
        }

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
