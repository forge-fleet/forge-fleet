using System.Collections.Frozen;

namespace ForgeFleet.Worker;

/// <summary>
/// Everything one attempt's workspace must contain, as plain records with no Kubernetes types. The Worker
/// renders this to API objects and a test asserts it directly, so the security properties are checked
/// against the model rather than inferred from a manifest (SPEC §16.8, §17 SEC-02, SEC-03, ADR-0028).
/// </summary>
/// <remarks>
/// An immutable value: the template builds one, the reconciler compares it with what exists. Nothing on the
/// path from a lease to this value takes a size, a label, or a policy from the request, so an attempt cannot
/// widen its own quota or downgrade Pod Security.
/// </remarks>
public sealed record WorkspaceDesiredState
{
    /// <summary>The namespace, derived deterministically from the attempt id.</summary>
    public required string Namespace { get; init; }

    /// <summary>The labels every object carries. Always includes Pod Security <c>restricted</c>.</summary>
    public required FrozenDictionary<string, string> Labels { get; init; }

    public required WorkspacePvcSpec WorkspacePvc { get; init; }
    public required WorkspaceQuotaSpec Quota { get; init; }
    public required WorkspaceLimitRangeSpec LimitRange { get; init; }
    public required WorkspaceServiceAccountSpec ServiceAccount { get; init; }

    /// <summary>Ingress and egress are both denied by default; the allow policy re-opens only configured peers.</summary>
    public required WorkspaceNetworkSpec Network { get; init; }

    /// <summary>
    /// The agent Job this attempt runs, or <see langword="null"/> when the operator has not enabled a runtime. Optional
    /// because the namespace exists before an agent does: the Worker provisions it, records it, and only then has a
    /// run to start (SPEC §16.7, ADR-0028).
    /// </summary>
    public WorkspaceAgentSpec? Agent { get; init; }

    /// <summary>
    /// The attempt Job's fields, in one place so the main check stays readable. Every one of them is copied straight from
    /// configuration by the template, so a bad value is caught here rather than by the API server at apply (SPEC §16.7).
    /// </summary>
    private static void ValidateAgent(WorkspaceAgentSpec? agent)
    {
        if (agent is null)
        {
            return;
        }

        if (!WorkspaceAgentOptions.IsDigestPinned(agent.Image))
        {
            throw new InvalidOperationException(
                $"The attempt Job's image '{agent.Image}' is not digest-pinned; SEC-08 requires name@sha256:<64 hex>.");
        }

        if (agent.RunAsUser <= 0)
        {
            throw new InvalidOperationException("The attempt Job's RunAsUser must be positive.");
        }

        if (string.IsNullOrWhiteSpace(agent.WorkspacePath) || !agent.WorkspacePath.StartsWith('/'))
        {
            throw new InvalidOperationException("The attempt Job's WorkspacePath must be an absolute path.");
        }

        if (agent.BackoffLimit < 0)
        {
            throw new InvalidOperationException("The attempt Job's BackoffLimit must not be negative.");
        }
    }

    private static readonly string[] RequiredPodSecurityLabels =
    [
        "pod-security.kubernetes.io/enforce",
        "pod-security.kubernetes.io/enforce-version",
        "pod-security.kubernetes.io/audit",
        "pod-security.kubernetes.io/audit-version",
        "pod-security.kubernetes.io/warn",
        "pod-security.kubernetes.io/warn-version",
    ];

    /// <summary>
    /// Asserts the model's negative controls before anything is applied: Pod Security is restricted and
    /// complete, both policy types are present, and an allow list exists. The template is fixed, so failing
    /// here is a bug rather than a configuration to work around (SPEC §17 SEC-02, SEC-03).
    /// </summary>
    /// <summary>
    /// Rejects a value the API server would refuse, so a misconfiguration is a startup-shaped failure rather than a
    /// provision that retries forever. The agent branch exists because the Job is the one object whose fields the template
    /// copies straight from configuration (SPEC §16.7, ADR-0028).
    /// </summary>
    public void Validate()
    {
        ValidateAgent(Agent);

        ArgumentException.ThrowIfNullOrWhiteSpace(Namespace);

        foreach (var (key, value) in Labels)
        {
            if (key.StartsWith("pod-security.kubernetes.io/", StringComparison.Ordinal)
                && value is not WorkspaceLabels.PodSecurityLevel and not "latest")
            {
                throw new InvalidOperationException(
                    $"Pod Security label '{key}' is '{value}', not '{WorkspaceLabels.PodSecurityLevel}'. A template may not downgrade Pod Security. SPEC §17 SEC-02.");
            }
        }

        if (RequiredPodSecurityLabels.Any(required => !Labels.ContainsKey(required)))
        {
            throw new InvalidOperationException(
                "A workspace namespace must carry every Pod Security label; a partial set is a silent downgrade. SPEC §17 SEC-02.");
        }

        if (!Network.PolicyTypes.Contains(NetworkPolicyType.Ingress, StringComparer.Ordinal)
            || !Network.PolicyTypes.Contains(NetworkPolicyType.Egress, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                "A workspace namespace must be default-deny for both ingress and egress. SPEC §17 SEC-03.");
        }

        if (ServiceAccount.AutomountServiceAccountToken)
        {
            throw new InvalidOperationException(
                "A workspace ServiceAccount must not automount an API token. SPEC §17 SEC-02.");
        }

        if (Network.AllowedPeers.Count == 0)
        {
            throw new InvalidOperationException(
                "A workspace allow policy must name at least the proxy, Gateway, and DNS peers; an empty allow list would starve the workload. SPEC §17 SEC-03.");
        }

        // A peer namespace becomes a matchLabels value the API server validates, so a value that is not a
        // DNS-1123 label would either widen the selector or be rejected at apply time. A peer with no usable
        // port would render a rule that admits no traffic. Both are negative controls the template must fail
        // before the cluster sees them (SPEC §17 SEC-03).
        if (Network.AllowedPeers.Any(peer =>
                !WorkspacePeerNamespace.IsValid(peer.Namespace)
                || peer.Ports.Count == 0
                || peer.Ports.Any(port => string.IsNullOrWhiteSpace(port.Protocol) || port.Port is <= 0 or > 65535)))
        {
            throw new InvalidOperationException(
                "Every workspace peer needs a DNS-1123 namespace and at least one valid protocol/port; an invalid selector or port would widen the policy, be rejected by the API server, or admit nothing. SPEC §17 SEC-03.");
        }
    }
}
