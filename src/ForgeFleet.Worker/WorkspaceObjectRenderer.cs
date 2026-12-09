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
