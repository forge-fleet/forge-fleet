using k8s.Models;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// Asserts the objects the Worker actually sends to Kubernetes, not just the model: the namespace is
/// <c>restricted</c>, the ServiceAccount has automount off, the default-deny policy carries both types and no
/// rules, the allow policy reaches only the configured proxy, Gateway, and DNS peers, and the PVC and quota
/// exist. Each assertion removes a property and is meant to fail if the renderer stops setting it (SPEC §17
/// SEC-02, SEC-03, ADR-0028).
/// </summary>
public sealed class WorkspaceObjectRendererTests
{
    private static WorkspaceDesiredState Desired() =>
        new WorkspaceTemplate(new WorkspaceOptions
        {
            Enabled = true,
            StorageClass = "local-path",
            EgressProxy = new WorkspaceEgressProxyOptions { Namespace = "platform", Port = 3128 },
            Gateway = new WorkspaceGatewayOptions { Namespace = "llm-gateway", Port = 8080 },
            Dns = new WorkspaceDnsOptions { Namespace = "kube-system", Port = 53 },
        }, new WorkspaceAgentOptions()).Render(1, "attempt-1");

    [Fact]
    public void TheNamespaceCarriesEveryRestrictedPodSecurityLabel()
    {
        var ns = WorkspaceObjectRenderer.Namespace(Desired());

        Assert.Equal(AttemptWorkspaceNames.Namespace("attempt-1"), ns.Metadata.Name);
        Assert.Equal("restricted", ns.Metadata.Labels["pod-security.kubernetes.io/enforce"]);
        Assert.Equal("restricted", ns.Metadata.Labels["pod-security.kubernetes.io/audit"]);
        Assert.Equal("restricted", ns.Metadata.Labels["pod-security.kubernetes.io/warn"]);
    }

    [Fact]
    public void TheServiceAccount_ExplicitlyDisablesAutomount()
    {
        var serviceAccount = WorkspaceObjectRenderer.ServiceAccount(Desired());

        Assert.False(serviceAccount.AutomountServiceAccountToken);
    }

    [Fact]
    public void TheDefaultDenyPolicy_HasBothTypesAndNoRules()
    {
        var policy = WorkspaceObjectRenderer.DefaultDenyPolicy(Desired());

        Assert.Equal(["Ingress", "Egress"], policy.Spec.PolicyTypes);
        Assert.Empty(policy.Spec.Ingress);
        Assert.Empty(policy.Spec.Egress);
    }

    [Fact]
    public void TheAllowPolicy_ReachesExactlyTheConfiguredProxyGatewayAndDns_WithNoCidr()
    {
        var policy = WorkspaceObjectRenderer.AllowPolicy(Desired());

        Assert.Equal(["Egress"], policy.Spec.PolicyTypes);
        Assert.Equal(3, policy.Spec.Egress.Count);

        // The peer set is exactly what the operator configured: proxy, Gateway, and DNS. No fourth peer and no
        // duplicate — an unconfigured namespace would be a rule nobody asked for. SPEC §17 SEC-03.
        var selectedNamespaces = policy.Spec.Egress
            .SelectMany(rule => rule.To)
            .Select(peer => peer.NamespaceSelector.MatchLabels["kubernetes.io/metadata.name"])
            .ToList();

        Assert.Equal(["platform", "llm-gateway", "kube-system"], selectedNamespaces);

        // No IPBlock anywhere: a CIDR rule is how a workspace would reach the internet without the proxy. An
        // empty namespace label map would select every namespace, so every peer must carry exactly the one
        // name label the API server sets. SPEC §17 SEC-03.
        foreach (var peer in policy.Spec.Egress.SelectMany(rule => rule.To))
        {
            Assert.Null(peer.IpBlock);
            Assert.Null(peer.PodSelector);
            Assert.NotNull(peer.NamespaceSelector);
            Assert.Equal(
                ["kubernetes.io/metadata.name"],
                peer.NamespaceSelector.MatchLabels.Keys.ToList());
            Assert.False(string.IsNullOrWhiteSpace(peer.NamespaceSelector.MatchLabels["kubernetes.io/metadata.name"]));
        }

        // DNS answers UDP and TCP on 53; admitting only TCP would drop name resolution in the workspace.
        var dnsPorts = policy.Spec.Egress
            .SelectMany(rule => rule.To.Select(peer => (Peer: peer, Ports: rule.Ports)))
            .Where(pair => pair.Peer.NamespaceSelector.MatchLabels["kubernetes.io/metadata.name"] == "kube-system")
            .SelectMany(pair => pair.Ports)
            .Select(port => $"{port.Protocol}/{port.Port}")
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(["TCP/53", "UDP/53"], dnsPorts);
    }

    [Fact]
    public void TheAllowPolicy_AdmitsTheConfiguredGatewayPort_OnTcpOnly()
    {
        var policy = WorkspaceObjectRenderer.AllowPolicy(Desired());

        var gateway = policy.Spec.Egress
            .Single(rule => rule.To.Single().NamespaceSelector.MatchLabels["kubernetes.io/metadata.name"] == "llm-gateway");

        var port = Assert.Single(gateway.Ports);
        Assert.Equal("TCP", port.Protocol);
        Assert.Equal("8080", port.Port.ToString());
    }

    [Fact]
    public void AGatewayInNamespaceA_LeavesNamespaceBWithNoRule()
    {
        // The negative control: configure the Gateway in namespace A, then ask whether a request to B has a
        // rule. It must not, even though B is a real namespace. A policy that admitted every namespace would
        // pass a positive-only test. SPEC §17 SEC-03.
        var policy = WorkspaceObjectRenderer.AllowPolicy(Desired());

        static bool Admits(V1NetworkPolicy rendered, string ns) => rendered.Spec.Egress
            .SelectMany(rule => rule.To)
            .Any(peer => peer.NamespaceSelector?.MatchLabels is { } labels
                && labels.TryGetValue("kubernetes.io/metadata.name", out var name)
                && name == ns);

        Assert.True(Admits(policy, "llm-gateway"));
        Assert.False(Admits(policy, "some-other-namespace"));
    }

    [Fact]
    public void APeerWithoutANamespaceOrPort_IsRefusedBeforeItIsRendered()
    {
        // The model's own negative control for an empty selector or a zero port: neither reaches the cluster.
        // SPEC §17 SEC-03.
        var state = Desired();
        var blankNamespace = state with
        {
            Network = state.Network with
            {
                AllowedPeers =
                [
                    .. state.Network.AllowedPeers,
                    new WorkspacePeerSpec { Namespace = " ", Ports = [new WorkspacePeerPort("TCP", 8080)] },
                ],
            },
        };
        Assert.Throws<InvalidOperationException>(blankNamespace.Validate);

        var zeroPort = state with
        {
            Network = state.Network with
            {
                AllowedPeers = [new WorkspacePeerSpec { Namespace = "gateway", Ports = [new WorkspacePeerPort("TCP", 0)] }],
            },
        };
        Assert.Throws<InvalidOperationException>(zeroPort.Validate);

        // A namespace the API server would reject is not a usable selector either: the renderer writes it into
        // matchLabels, so the model must fail before rendering rather than let the apply discover it.
        var invalidNamespace = state with
        {
            Network = state.Network with
            {
                AllowedPeers = [new WorkspacePeerSpec { Namespace = "Bad Namespace!", Ports = [new WorkspacePeerPort("TCP", 8080)] }],
            },
        };
        Assert.Throws<InvalidOperationException>(invalidNamespace.Validate);
    }

    [Fact]
    public void TheQuotaCarriesEveryBound()
    {
        var quota = WorkspaceObjectRenderer.ResourceQuota(Desired());

        Assert.Equal(AttemptWorkspaceNames.ResourceQuota("attempt-1"), quota.Metadata.Name);
        Assert.Contains("requests.cpu", quota.Spec.Hard.Keys);
        Assert.Contains("limits.memory", quota.Spec.Hard.Keys);
        Assert.Contains("pods", quota.Spec.Hard.Keys);
        Assert.Contains("persistentvolumeclaims", quota.Spec.Hard.Keys);
    }

    [Fact]
    public void TheWorkspacePvc_UsesTheConfiguredStorageClassAndSize()
    {
        var pvc = WorkspaceObjectRenderer.WorkspacePvc(Desired());

        Assert.Equal(AttemptWorkspaceNames.WorkspacePvc("attempt-1"), pvc.Metadata.Name);
        Assert.Equal("local-path", pvc.Spec.StorageClassName);
        Assert.Equal("10Gi", pvc.Spec.Resources.Requests["storage"].ToString());
    }

    [Fact]
    public void ANamespaceWithCorrectLabels_NeedsNoCorrection_AndOneThatLostPodSecurity_Does()
    {
        var state = Desired();

        // The convergence decision: a namespace whose labels already match the template is left alone; one that
        // lost or downgraded a Pod Security label is corrected. SPEC §16.8, §17 SEC-02.
        Assert.False(WorkspaceLabelsDiffer.From(state, state.Labels.ToDictionary(p => p.Key, p => p.Value)).NeedsCorrection);

        var downgraded = state.Labels
            .ToDictionary(p => p.Key, p => p.Key == "pod-security.kubernetes.io/enforce" ? "baseline" : p.Value);
        Assert.True(WorkspaceLabelsDiffer.From(state, downgraded).NeedsCorrection);

        Assert.True(WorkspaceLabelsDiffer.From(state, existingLabels: null).NeedsCorrection);
    }

    [Fact]
    public void NoRenderedObject_UsesAHostPathOrPrivilegedContainer()
    {
        // The positive statement of the negative control: none of the objects this renderer produces — a
        // namespace, a ServiceAccount, a PVC, a quota, a limit range, two policies — can introduce a hostPath,
        // a host network, or a privileged container, because none of them is a Pod template at all. A future
        // change that added a PodSpec here would have to add a test that this stays true.
        var state = Desired();

        Assert.IsType<V1Namespace>(WorkspaceObjectRenderer.Namespace(state));
        Assert.IsType<V1ServiceAccount>(WorkspaceObjectRenderer.ServiceAccount(state));
        Assert.IsType<V1PersistentVolumeClaim>(WorkspaceObjectRenderer.WorkspacePvc(state));
        Assert.IsType<V1ResourceQuota>(WorkspaceObjectRenderer.ResourceQuota(state));
        Assert.IsType<V1LimitRange>(WorkspaceObjectRenderer.LimitRange(state));
        Assert.IsType<V1NetworkPolicy>(WorkspaceObjectRenderer.DefaultDenyPolicy(state));
        Assert.IsType<V1NetworkPolicy>(WorkspaceObjectRenderer.AllowPolicy(state));
    }
}
