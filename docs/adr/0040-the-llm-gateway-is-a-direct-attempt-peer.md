# ADR-0040: The LLM Gateway is a direct attempt peer, and its chart owns both halves of its policy

|                  |                                                                                                                                                                                                                                                                                                                                                                                                        |
| ---------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC)                                                                                                                                                                                                                                                                                                                                                                                           |
| **Date**         | 2026-12-09                                                                                                                                                                                                                                                                                                                                                                                               |
| **Spec**         | [§6.2 What talks to what](../../SPEC.md#62-what-talks-to-what) · [§15 LLM Gateway](../../SPEC.md#15-llm-gateway-and-budget-accounting) · [§17 SEC-03](../../SPEC.md#17-security-and-managed-egress) · [§19 Reliability](../../SPEC.md#19-reliability-data-and-operations) · [§25 Open decisions](../../SPEC.md#25-open-decisions-and-adr-backlog)                                                       |
| **Related**      | [ADR-0028](0028-worker-workspace-reconciler.md) the attempt namespace template this amends (in part) · [ADR-0024](0024-egress-proxy-chart-and-single-policy.md) one chart per policy · [ADR-0008](0008-attempt-scoped-llm-tokens.md) the attempt token that authenticates the call · [ADR-0011](0011-stateless-services-and-grant-persistence.md) budget state in PostgreSQL                              |
| **Verification** | [WorkspaceTemplateTests](../../tests/unit/ForgeFleet.Worker.Tests/WorkspaceTemplateTests.cs) · [WorkspaceObjectRendererTests](../../tests/unit/ForgeFleet.Worker.Tests/WorkspaceObjectRendererTests.cs) · [verify-gateway-chart.sh](../../scripts/gateway/verify-gateway-chart.sh) · [charts/forgefleet-gateway](../../charts/forgefleet-gateway/README.md)                                        |

## Context

An attempt cannot do anything without a model call, and [§6.2](../../SPEC.md#62-what-talks-to-what) path 7 says
the agent pod reaches the LLM Gateway itself, with the attempt-scoped token as its credential. Until this
change the Worker rendered a namespace whose allow policy named exactly two peers — the egress proxy and DNS —
so the first model request from every attempt would have been dropped by default-deny. Issue
[#88](https://github.com/forge-fleet/forge-fleet/issues/88) is that gap.

Three questions had no answer:

1. **Is the Gateway a peer, a proxy destination, or a hostname in the template?**
2. **Who owns the Gateway's own network rules?** [§17](../../SPEC.md#17-security-and-managed-egress) requires
   default-deny in the platform namespace, and
   [infrastructure management §9.1](../architecture/infrastructure-management.md#91-what-the-chart-owns) gives
   each peer's allow rules to the chart that owns the peer. Nothing owned the Gateway's.
3. **Where does the Gateway process run?** [§6.1](../../SPEC.md#61-what-runs-where) and
   [§6.3](../../SPEC.md#63-components) put it on the cloud host; a namespace-and-port peer only makes sense for a
   Gateway inside the cluster.

## Decision

**The Gateway is a peer of the attempt namespace, named by configuration.** `Worker:Workspace:Gateway`
carries a `Namespace` and a `Port`; the template renders one `NetworkPolicy` allow rule from a
`namespaceSelector` on that namespace, on that TCP port. No hostname, no address, and no CIDR appears in code,
so moving the Gateway is a configuration change rather than a template change. The peer list stays closed: the
proxy, the Gateway, and DNS, nothing else.

**Not through the proxy.** The alternative — send model traffic to the proxy's `CONNECT` on 443 with a hostname
allowlist entry — was rejected. The proxy exists to be the *only* path to the internet
([§17](../../SPEC.md#17-security-and-managed-egress)), and adding the Gateway to its allowlist would make the
proxy a second policy owner on the model path: the Gateway's budget and model policy
([§15](../../SPEC.md#15-llm-gateway-and-budget-accounting)) would then sit behind another allowlist that has to
be kept in step with it. The attempt token already authenticates the call and the Gateway already enforces
budget independently of the Control Plane, so the direct peer adds no authority the Gateway does not already
hold. A CIDR peer was rejected too: an `ipBlock` does not survive the Gateway moving, and it admits a range
where a namespace selector admits a namespace.

**Startup refuses a workspace whose peers cannot be rendered.** `WorkspaceDesiredState.Validate` rejects a
namespace that is not a DNS-1123 label or an out-of-range port on any peer, and that `InvalidOperationException`
is not a provision outcome the loop retries. So the startup predicate
`WorkspaceOptions.SatisfiesEnabledRequirements` must cover every peer the template renders — proxy, Gateway, DNS —
not just the Gateway, and the template's other required values such as `ReclaimPolicy`. A gate that is narrower
than the template lets the Worker register, claim a run, and then fault the hosted service on configuration the
gate called valid, which is the drift the "one predicate" comment exists to prevent.

**The Gateway's chart owns its ingress *and* its egress.** `charts/forgefleet-gateway` renders up to three
policies: attempt namespaces in, cluster DNS out, and a single provider policy with one rule per
operator-stated destination. This is the point of
[§17](../../SPEC.md#17-security-and-managed-egress)'s default-deny: the platform namespace is denied in both
directions, so [§6.2](../../SPEC.md#62-what-talks-to-what)'s "the Gateway's own upstream call" exception is not
optional — a Gateway that admits attempts but cannot resolve its provider is not a peer. Leaving the egress rule
to "a separate policy" left it owned by nobody, which is a rule that never exists.

An empty `egress.providerDestinations` renders no provider rule rather than a wildcard, and a destination
without a `cidr`, or whose `cidr` or `except` entry is not a valid IPv4 or IPv6 CIDR of one family, is a render
failure. The CIDR check covers full, compressed, and IPv4-embedded IPv6 forms with strict IPv4 octets. Every
label value in `gateway.podLabels`, `attemptNamespaces.matchLabels`, and `commonLabels` must be a string, because
Kubernetes decodes label maps as `map[string]string`; a numeric or boolean value is a render failure, not a
coercion. Whether an `except` range lies inside its `cidr` is left to the API server: the chart has no
IP-address parser.
NetworkPolicy cannot express a hostname, so the operator states the provider's addresses; a wrong address is a
configuration error the chart cannot detect, which is recorded below rather than papered over with `0.0.0.0/0`.

**Process placement is left as it is, and recorded as open.** The policies assume a Gateway in a cluster
namespace; [§6.1](../../SPEC.md#61-what-runs-where)/[§6.3](../../SPEC.md#63-components) place the process on the
cloud host, where no `NetworkPolicy` applies and the chart is simply not installed. This ADR does not move the
Gateway: doing so would put its PostgreSQL budget state ([ADR-0011](0011-stateless-services-and-grant-persistence.md))
behind a new cluster-to-cloud database path, which [§6.1](../../SPEC.md#61-what-runs-where)'s "the only
inter-host path is the worker's outbound control connection" does not allow. The gap is now written down in
[§25](../../SPEC.md#25-open-decisions-and-adr-backlog) instead of being implied by two documents that disagree.

## Consequences

- The attempt's allow policy names three peers. A workspace that cannot reach the Gateway fails visibly at its
  first model call instead of silently at an empty allow list.
- The Gateway must be installed in a namespace whose name the Worker is configured with. That is one more
  coordinate in `Worker:Workspace`, and a mismatch is a `NetworkPolicy` that admits nothing — the failure mode
  the startup gate narrows but cannot eliminate.
- Installing the chart in a namespace that is not default-deny adds rules that are redundant, not harmful.
  Installing it where the Gateway does not run leaves the Gateway mute; the chart cannot tell.
- The provider destinations are a trust assumption of the install: an over-broad `cidr` is a permitted route the
  chart faithfully renders. The negative controls reject an unconfigured wildcard, not a careless one.
- The `CONNECT` port allowance in `charts/forgefleet-egress/files/squid.conf` stays 443-only and is unchanged by
  this decision, because model traffic no longer passes the proxy at all.
- [ADR-0028](0028-worker-workspace-reconciler.md)'s peer list is superseded in part; its template, naming, and
  lifecycle decisions stand.

## Verification

`dotnet test ForgeFleet.sln`, and `make gateway-chart-check` through
[verify-gateway-chart.sh](../../scripts/gateway/verify-gateway-chart.sh):

- `WorkspaceTemplateTests.AnEnabledWorkspaceWithoutAGatewayPeer_IsRefusedAtStartup` and
  `AnEnabledWorkspaceWithAnUnusablePeer_IsRefusedAtStartup` — the startup predicate and
  `WorkspaceDesiredState.Validate` refuse the same proxy, Gateway, and DNS configuration, so a peer the gate
  accepted cannot throw from inside the loop.
- `WorkspaceObjectRendererTests` — the rendered `NetworkPolicy` reaches the Gateway's namespace and port, and
  only that.
- The chart script asserts the exact policy set on every render, the ingress source set and port, DNS and
  provider namespaces and ports, the DNS egress rule, and one provider rule per configured destination with its
  `except` list. It exercises full, compressed, and IPv4-embedded IPv6 CIDRs, then breaks each property in turn
  (empty selector, `ipBlock` on ingress, a second namespace, a malformed or numeric namespace, a non-string
  label value, a boolean or fractional port, a leading-zero IPv4 octet, a wrong port, a provider allow nobody
  configured, an extra permissive policy, including one conditional on the IPv4-embedded IPv6 render) and
  requires the assertion to reject it.

What this does not prove: that a real attempt reaches a real Gateway through a real CNI's `NetworkPolicy`
enforcement, that the Gateway enforces budget, or that the operator named the right provider addresses. Those
need a cluster, the Gateway Deployment, and a provider.
