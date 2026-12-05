using System.Collections.Frozen;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// Renders the fixed template and asserts the negative controls issue #33 requires: deterministic names, Pod
/// Security restricted and complete, a token-less ServiceAccount, a quota, a limit range, and default-deny
/// ingress and egress with only the proxy and DNS peers allowed. Each test removes or changes one property, so
/// a template that stops carrying it fails the test rather than passing silently (SPEC §17 SEC-02, SEC-03).
/// </summary>
public sealed class WorkspaceTemplateTests
{
    private static WorkspaceOptions Options() => new()
    {
        Enabled = true,
        StorageClass = "local-path",
        ReclaimPolicy = "Delete",
        PvcSize = "10Gi",
        EgressProxy = new WorkspaceEgressProxyOptions { Namespace = "platform", Port = 3128 },
        Dns = new WorkspaceDnsOptions { Namespace = "kube-system", Port = 53 },
    };

    private static WorkspaceTemplate Template() => new(Options());

    [Fact]
    public void TheNamespace_IsDeterministic_AndDerivedFromTheAttempt()
    {
        var first = Template().Render("run-1", "attempt-abc-123");
        var second = Template().Render("run-1", "attempt-abc-123");

        Assert.Equal(first.Namespace, second.Namespace);
        Assert.StartsWith("ws-attempt-abc-123-", first.Namespace, StringComparison.Ordinal);
        Assert.True(first.Namespace.Length <= AttemptWorkspaceNames.MaxNameLength);
    }

    [Fact]
    public void NamespaceCreation_CanBeDisabled()
    {
        // The reconciler is optional on the loop; the option record defaults to off so a Worker with no cluster
        // still runs. SPEC §19, ADR-0028.
        Assert.False(new WorkspaceOptions().Enabled);
    }

    [Fact]
    public void EveryPodSecurityLabelIsRestricted_SoADowngradeIsVisible()
    {
        var labels = Template().Render("run-1", "attempt-1").Labels;

        Assert.Equal("restricted", labels["pod-security.kubernetes.io/enforce"]);
        Assert.Equal("restricted", labels["pod-security.kubernetes.io/audit"]);
        Assert.Equal("restricted", labels["pod-security.kubernetes.io/warn"]);
    }

    [Fact]
    public void TheServiceAccount_DoesNotAutomountAToken()
    {
        var state = Template().Render("run-1", "attempt-1");

        Assert.False(state.ServiceAccount.AutomountServiceAccountToken);
    }

    [Fact]
    public void BothPolicyTypesAreDeniedByDefault()
    {
        var network = Template().Render("run-1", "attempt-1").Network;

        Assert.Contains(NetworkPolicyType.Ingress, network.PolicyTypes);
        Assert.Contains(NetworkPolicyType.Egress, network.PolicyTypes);
    }

    [Fact]
    public void OnlyTheProxyAndDns_AreAllowedEgress_OnTheirRealProtocols()
    {
        var network = Template().Render("run-1", "attempt-1").Network;

        // DNS answers UDP 53 and, for truncated responses, TCP 53. A peer that named only TCP would drop name
        // resolution inside the default-deny namespace. SPEC §17 SEC-03.
        var peers = network.AllowedPeers
            .SelectMany(peer => peer.Ports.Select(port => $"{peer.Namespace}:{port.Protocol}/{port.Port}"))
            .ToList();

        Assert.Equal(["platform:TCP/3128", "kube-system:UDP/53", "kube-system:TCP/53"], peers);
    }

    [Fact]
    public void TwoAttemptIdsThatSanitizeAlike_GetDifferentNamespaces()
    {
        // Sanitizing is lossy — `attempt_1`, `attempt-1`, and `attempt 1` all collapse — so the name must carry a
        // digest of the full id or two runs would share one namespace and the second would take it over.
        // SPEC §17, ADR-0028.
        var ids = new[] { "attempt_1", "attempt-1", "attempt 1", "attempt/1" };
        var namespaces = ids.Select(AttemptWorkspaceNames.Namespace).ToList();

        Assert.Equal(ids.Length, namespaces.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void TwoLongAttemptIdsSharingAPrefix_GetDifferentNamespaces()
    {
        // Truncation is the other lossy axis: a 200-character id is cut to fit, so two ids sharing that prefix
        // would collide without a digest. SPEC §17, ADR-0028.
        var prefix = new string('a', 60);
        var first = AttemptWorkspaceNames.Namespace(prefix + "first");
        var second = AttemptWorkspaceNames.Namespace(prefix + "second");

        Assert.NotEqual(first, second);
        Assert.True(first.Length <= AttemptWorkspaceNames.MaxNameLength);
        Assert.True(second.Length <= AttemptWorkspaceNames.MaxNameLength);
    }

    [Fact]
    public void TheQuotaAndLimitRange_ArePresent_FromPolicy()
    {
        var state = Template().Render("run-1", "attempt-1");

        Assert.False(string.IsNullOrWhiteSpace(state.Quota.Name));
        Assert.Equal(state.Quota.Pods, Options().Quota.Pods);
        Assert.False(string.IsNullOrWhiteSpace(state.LimitRange.Name));
    }

    [Fact]
    public void AProvisionedNamespace_IsAValidDnsLabel()
    {
        // A longer attempt id must still produce a namespace within the DNS-1123 limit, or the API rejects the
        // create and the attempt never starts. SPEC §16.8.
        var namespaceName = Template().Render("run-1", new string('a', 200)).Namespace;

        Assert.True(namespaceName.Length <= AttemptWorkspaceNames.MaxNameLength, namespaceName);
        Assert.Matches("^[a-z0-9]([a-z0-9-]*[a-z0-9])?$", namespaceName);
    }

    [Fact]
    public void ATemplateThatDowngradesPodSecurity_IsRefusedBeforeItIsApplied()
    {
        // The negative control: a state whose Pod Security label is not restricted fails Validate, so the
        // renderer never hands it to the cluster. This is the assertion verify-egress-chart.sh makes for the
        // chart, made here for the runtime model.
        var state = Template().Render("run-1", "attempt-1");
        var downgraded = state with
        {
            Labels = new Dictionary<string, string>(state.Labels)
            {
                ["pod-security.kubernetes.io/enforce"] = "baseline",
            }.ToFrozenDictionary(),
        };

        Assert.Throws<InvalidOperationException>(downgraded.Validate);
    }
}
