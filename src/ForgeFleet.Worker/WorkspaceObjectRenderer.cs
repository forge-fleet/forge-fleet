using k8s.Models;

namespace ForgeFleet.Worker;

/// <summary>
/// Renders a validated <see cref="WorkspaceDesiredState"/> to Kubernetes objects. Kept separate from the
/// client that applies them, so a test can assert the rendered security properties — restricted labels, no
/// automounted token, default-deny, quota, and the configured allowed peers — without a cluster (SPEC §17,
/// ADR-0028).
/// </summary>
/// <remarks>
/// Every object carries the same label set, which is what lets a cluster-wide query and a namespace-scoped
/// one agree on what belongs to an attempt. The objects are built from the model and nothing else; there is
/// no code here that copies a request field into a manifest.
/// </remarks>
public static class WorkspaceObjectRenderer
{
    private const string ApiVersion = "v1";
    private const string NetworkingApiVersion = "networking.k8s.io/v1";

    /// <summary>The namespace, with its Pod Security labels and owner metadata.</summary>
    public static V1Namespace Namespace(WorkspaceDesiredState desired) => new()
    {
        ApiVersion = ApiVersion,
        Kind = "Namespace",
        Metadata = new V1ObjectMeta
        {
            Name = desired.Namespace,
            Labels = new Dictionary<string, string>(desired.Labels),
        },
    };

    /// <summary>
    /// The <c>default</c> ServiceAccount with automount off. Creating it explicitly overrides the one the
    /// namespace controller would otherwise create with automount on. SPEC §17 SEC-02.
    /// </summary>
    public static V1ServiceAccount ServiceAccount(WorkspaceDesiredState desired) => new()
    {
        ApiVersion = ApiVersion,
        Kind = "ServiceAccount",
        Metadata = new V1ObjectMeta
        {
            Name = desired.ServiceAccount.Name,
            NamespaceProperty = desired.Namespace,
            Labels = LabelsWithComponent(desired, "service-account"),
        },
        AutomountServiceAccountToken = desired.ServiceAccount.AutomountServiceAccountToken,
    };

    /// <summary>The workspace PVC. Not owned by a Job, so its lifecycle is independent of one. SPEC §16.8.</summary>
    public static V1PersistentVolumeClaim WorkspacePvc(WorkspaceDesiredState desired) => new()
    {
        ApiVersion = ApiVersion,
        Kind = "PersistentVolumeClaim",
        Metadata = new V1ObjectMeta
        {
            Name = desired.WorkspacePvc.Name,
            NamespaceProperty = desired.Namespace,
            Labels = LabelsWithComponent(desired, "workspace"),
        },
        Spec = new V1PersistentVolumeClaimSpec
        {
            AccessModes = [desired.WorkspacePvc.AccessMode],
            StorageClassName = desired.WorkspacePvc.StorageClass,
            Resources = new V1VolumeResourceRequirements
            {
                Requests = new Dictionary<string, ResourceQuantity>
                {
                    ["storage"] = new(desired.WorkspacePvc.Size),
                },
            },
        },
    };

    /// <summary>The per-attempt <c>ResourceQuota</c>.</summary>
    public static V1ResourceQuota ResourceQuota(WorkspaceDesiredState desired) => new()
    {
        ApiVersion = ApiVersion,
        Kind = "ResourceQuota",
        Metadata = new V1ObjectMeta
        {
            Name = desired.Quota.Name,
            NamespaceProperty = desired.Namespace,
            Labels = LabelsWithComponent(desired, "quota"),
        },
        Spec = new V1ResourceQuotaSpec
        {
            Hard = new Dictionary<string, ResourceQuantity>
            {
                ["requests.cpu"] = new(desired.Quota.RequestsCpu),
                ["requests.memory"] = new(desired.Quota.RequestsMemory),
                ["limits.cpu"] = new(desired.Quota.LimitsCpu),
                ["limits.memory"] = new(desired.Quota.LimitsMemory),
                ["pods"] = new(desired.Quota.Pods),
                ["persistentvolumeclaims"] = new(desired.Quota.PersistentVolumeClaims),
                ["requests.storage"] = new(desired.Quota.RequestsStorage),
            },
        },
    };

    /// <summary>The per-container <c>LimitRange</c>.</summary>
    public static V1LimitRange LimitRange(WorkspaceDesiredState desired) => new()
    {
        ApiVersion = ApiVersion,
        Kind = "LimitRange",
        Metadata = new V1ObjectMeta
        {
            Name = desired.LimitRange.Name,
            NamespaceProperty = desired.Namespace,
            Labels = LabelsWithComponent(desired, "limits"),
        },
        Spec = new V1LimitRangeSpec
        {
            Limits =
            [
                new V1LimitRangeItem
                {
                    Type = "Container",
                    DefaultProperty = new Dictionary<string, ResourceQuantity>
                    {
                        ["cpu"] = new(desired.LimitRange.DefaultCpu),
                        ["memory"] = new(desired.LimitRange.DefaultMemory),
                    },
                    DefaultRequest = new Dictionary<string, ResourceQuantity>
                    {
                        ["cpu"] = new(desired.LimitRange.DefaultRequestCpu),
                        ["memory"] = new(desired.LimitRange.DefaultRequestMemory),
                    },
                },
            ],
        },
    };

    /// <summary>
    /// The default-deny policy. Both policy types, no rules: without them a pod in the namespace may reach
    /// every peer, which is the opposite of SPEC §17 SEC-03.
    /// </summary>
    public static V1NetworkPolicy DefaultDenyPolicy(WorkspaceDesiredState desired) => new()
    {
        ApiVersion = NetworkingApiVersion,
        Kind = "NetworkPolicy",
        Metadata = new V1ObjectMeta
        {
            Name = desired.Network.DefaultDenyPolicyName,
            NamespaceProperty = desired.Namespace,
            Labels = LabelsWithComponent(desired, "network"),
        },
        Spec = new V1NetworkPolicySpec
        {
            PodSelector = new V1LabelSelector(),
            PolicyTypes = [.. desired.Network.PolicyTypes],
            Ingress = [],
            Egress = [],
        },
    };

    /// <summary>
    /// The allow policy: egress to the configured proxy, LLM Gateway, and DNS only, each selected by the
    /// namespace label every namespace carries. There is no CIDR rule, so a workspace cannot reach the
    /// internet directly; the proxy is the only way out (SPEC §17 SEC-03).
    /// </summary>
    public static V1NetworkPolicy AllowPolicy(WorkspaceDesiredState desired)
    {
        var rules = desired.Network.AllowedPeers
            .Select(peer => new V1NetworkPolicyEgressRule
            {
                To =
                [
                    new V1NetworkPolicyPeer
                    {
                        NamespaceSelector = new V1LabelSelector
                        {
                            MatchLabels = new Dictionary<string, string>
                            {
                                ["kubernetes.io/metadata.name"] = peer.Namespace,
                            },
                        },
                    },
                ],
                Ports = [.. peer.Ports.Select(port => new V1NetworkPolicyPort { Protocol = port.Protocol, Port = port.Port })],
            })
            .ToList();

        return new V1NetworkPolicy
        {
            ApiVersion = NetworkingApiVersion,
            Kind = "NetworkPolicy",
            Metadata = new V1ObjectMeta
            {
                Name = desired.Network.AllowPolicyName,
                NamespaceProperty = desired.Namespace,
                Labels = LabelsWithComponent(desired, "network"),
            },
            Spec = new V1NetworkPolicySpec
            {
                PodSelector = new V1LabelSelector(),
                PolicyTypes = [NetworkPolicyType.Egress],
                Egress = rules,
            },
        };
    }

    /// <summary>
    /// The agent Job. One container, the operator's image, the attempt's workspace PVC mounted at the documented path,
    /// and the same hardened context the namespace enforces: non-root at the image's uid, no privilege escalation, every
    /// capability dropped, the runtime seccomp profile — and no ServiceAccount token, because an agent has no reason to
    /// talk to the API server and a token it cannot use is only a credential to steal (SPEC §17 SEC-02).
    /// </summary>
    /// <remarks>
    /// The environment is deliberately empty: the agent's credentials are the image's own concern (a mounted Secret, an
    /// attempt token the Supervisor presents), and a Worker that injected one here would be a second place they are kept.
    /// The Job is never restarted after success and never retried past its operator-set budget.
    /// </remarks>
    public static V1Job AgentJob(WorkspaceDesiredState desired)
    {
        ArgumentNullException.ThrowIfNull(desired);

        var agent = desired.Agent
            ?? throw new InvalidOperationException("The desired state carries no agent Job to render.");

        var container = new V1Container
        {
            Name = "agent",
            Image = agent.Image,
            ImagePullPolicy = "IfNotPresent",
            SecurityContext = new V1SecurityContext
            {
                RunAsNonRoot = true,
                RunAsUser = agent.RunAsUser,
                RunAsGroup = agent.RunAsUser,
                AllowPrivilegeEscalation = false,
                ReadOnlyRootFilesystem = false,
                Capabilities = new V1Capabilities { Drop = ["ALL"] },
            },
            // The LimitRange's per-container defaults, which the workspace's startup validation has already checked fit
            // inside the quota. A constant here was a value the operator could not see, and a Job asking for more than the
            // namespace allows is refused by admission rather than scheduled (SPEC §16.8).
            Resources = new V1ResourceRequirements
            {
                Requests = new Dictionary<string, ResourceQuantity>
                {
                    ["cpu"] = new(agent.Resources.RequestsCpu),
                    ["memory"] = new(agent.Resources.RequestsMemory),
                },
                Limits = new Dictionary<string, ResourceQuantity>
                {
                    ["cpu"] = new(agent.Resources.LimitsCpu),
                    ["memory"] = new(agent.Resources.LimitsMemory),
                },
            },
            VolumeMounts =
            [
                new V1VolumeMount { Name = "workspace", MountPath = agent.WorkspacePath },
            ],
        };

        if (!string.IsNullOrWhiteSpace(agent.Command))
        {
            container.Command = [agent.Command];
        }

        return new V1Job
        {
            ApiVersion = "batch/v1",
            Kind = "Job",
            Metadata = new V1ObjectMeta
            {
                Name = agent.Name,
                NamespaceProperty = desired.Namespace,
                Labels = LabelsWith(desired, "agent", agent.LeaseEpoch),
            },
            Spec = new V1JobSpec
            {
                BackoffLimit = agent.BackoffLimit,
                Template = new V1PodTemplateSpec
                {
                    Metadata = new V1ObjectMeta
                    {
                        Labels = LabelsWith(desired, "agent", agent.LeaseEpoch),
                    },
                    Spec = new V1PodSpec
                    {
                        RestartPolicy = "Never",
                        // No API access for the workload, which is the whole point of a token-less ServiceAccount.
                        AutomountServiceAccountToken = false,
                        SecurityContext = new V1PodSecurityContext
                        {
                            RunAsNonRoot = true,
                            RunAsUser = agent.RunAsUser,
                            RunAsGroup = agent.RunAsUser,
                            FsGroup = agent.RunAsUser,
                            SeccompProfile = new V1SeccompProfile { Type = "RuntimeDefault" },
                        },
                        Containers = [container],
                        Volumes =
                        [
                            new V1Volume
                            {
                                Name = "workspace",
                                PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource
                                {
                                    ClaimName = desired.WorkspacePvc.Name,
                                },
                            },
                        ],
                    },
                },
            },
        };
    }

    /// <summary>
    /// The base labels, a component, and the lease epoch the object belongs to. The epoch is a label so a reader can tell
    /// two attempts at the same work apart without parsing the name (SPEC §11.3).
    /// </summary>
    private static Dictionary<string, string> LabelsWith(WorkspaceDesiredState desired, string component, long leaseEpoch)
    {
        var labels = LabelsWithComponent(desired, component);
        labels["forgefleet.io/lease-epoch"] = leaseEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return labels;
    }

    /// <summary>The base labels plus a component, so a query can tell the PVC from the quota without a name match.</summary>
    private static Dictionary<string, string> LabelsWithComponent(WorkspaceDesiredState desired, string component)
    {
        var labels = new Dictionary<string, string>(desired.Labels)
        {
            ["app.kubernetes.io/component"] = component,
        };

        return labels;
    }
}
