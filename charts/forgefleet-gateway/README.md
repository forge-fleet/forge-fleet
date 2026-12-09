# forgefleet-gateway

The LLM Gateway's NetworkPolicies for a Forge Fleet execution cluster. The chart owns both halves of
the Gateway's policy:

- **Ingress** admits **attempt namespaces and nothing else** on the Gateway's configured port — the
  Gateway side of the attempt ↔ Gateway pair (SPEC §6.2, §17 SEC-03).
- **Egress** is cluster DNS plus the provider destinations the operator states — the Gateway's own
  upstream call, which SPEC §6.2 records as the one route out of the cluster that does not pass the
  egress proxy.

Both belong here because the platform namespace is default-deny: without the egress rules an
installed Gateway pod has no DNS and no route to its provider, so "the Gateway is reachable" and "the
Gateway can answer" would be two different facts owned by no chart
(docs/architecture/infrastructure-management.md §9.1).

This chart does not deploy the Gateway image. The install issue owns the Deployment, Service, and
credentials; when it lands, its objects can join this chart or a sibling release. Until then this
chart is how the policy is tested independently of the image.

## What it renders

One `NetworkPolicy` per policy half — `…-ingress` and `…-egress-dns` — plus a single
`…-egress-provider` policy when at least one provider destination is configured. All of them live in
`namespace`:

**`…-ingress`**

- `podSelector` selects the Gateway pods by `gateway.podLabels`, never the whole namespace.
- `policyTypes: [Ingress]` only.
- One ingress rule from a `namespaceSelector` matching `attemptNamespaces.matchLabels`, which are
  the labels the Worker puts on every attempt namespace (`app.kubernetes.io/name:
  forgefleet-workspace` and `app.kubernetes.io/managed-by: forgefleet`).
- One TCP port, `gateway.port`.

**`…-egress-dns`**

- The same pod selector.
- `policyTypes: [Egress]` only.
- One rule: a `namespaceSelector` on `egress.dns.namespace`, on `egress.dns.port` for UDP and TCP.

**`…-egress-provider`** — one policy, one rule per entry in `egress.providerDestinations`

- The same pod selector.
- `policyTypes: [Egress]` only.
- One rule per destination: one TCP `ipBlock` (with its `except` list, if any) on that destination's
  port. One policy holds every rule so two destinations cannot share a policy name and replace each
  other.

No empty selector, no second source on the ingress rule, and no `0.0.0.0/0` allow the operator did
not state: an empty attempt selector, an empty pod selector, a namespace that is not a DNS-1123 label
or not a string, a label value that is not a string, a port that is not an integer in 1..65535, or a
provider destination whose `cidr` or `except` entry is not a valid IPv4 or IPv6 CIDR is a render
failure rather than a broad default, and an empty `egress.providerDestinations` renders no provider
rule at all. Every value in `gateway.podLabels`, `attemptNamespaces.matchLabels`, and `commonLabels`
must be a string: with `--set-json`, quote a numeric-looking value; with `--set`, use
`--set-string`. The template checks CIDR syntax — including full, compressed, and IPv4-embedded IPv6
forms — and that an `except` entry is the same address family as its `cidr`; whether an `except`
range is fully inside its `cidr` remains the API server's check, because the chart template has no
IP-address parser to run the containment test.

## Values

| Value | Default | Meaning |
| --- | --- | --- |
| `namespace` | `platform` | Namespace the Gateway runs in. Required; must be a DNS-1123 label (and a string, not a number). |
| `gateway.podLabels` | `app.kubernetes.io/name: forgefleet-gateway` | Labels selecting the Gateway pods. Every value must be a string. |
| `gateway.port` | `8080` | Integer port the Gateway exposes to attempts. |
| `attemptNamespaces.matchLabels` | workspace name + managed-by labels | Labels every attempt namespace carries. Every value must be a string. |
| `egress.dns.namespace` | `kube-system` | Namespace holding the cluster resolver. Must be a DNS-1123 label (and a string, not a number). |
| `egress.dns.port` | `53` | Integer resolver port, allowed for UDP and TCP. |
| `egress.providerDestinations` | `[]` | Provider addresses the Gateway calls upstream. Each entry is `cidr` (a valid IPv4 or IPv6 CIDR), `port` (default `443`; an integer), and optional `except` CIDRs of the same family. NetworkPolicy cannot express a hostname, so the operator states addresses. |
| `commonLabels` | `{}` | Extra labels on rendered objects. Every value must be a string. |

## Install and verify

```sh
helm upgrade --install forgefleet-gateway charts/forgefleet-gateway \
  --namespace platform --set namespace=platform \
  --set-json 'egress.providerDestinations=[{"cidr":"203.0.113.0/24","port":443}]'

./scripts/gateway/verify-gateway-chart.sh
```

`verify-gateway-chart.sh` renders the chart, asserts the peer set, the port, and the egress rules,
and checks the full, compressed, and IPv4-embedded IPv6 forms. It requires an unsafe render to fail
(missing selectors, a malformed or numeric namespace, a non-string label value, a zero, out-of-range,
boolean, or fractional port, a provider destination with no `cidr` or a malformed one, an IPv4 tail
with a leading-zero octet, or an `except` entry of the wrong address family), asserts that each
render contains exactly the expected policy names, and then breaks each property in turn (empty
selector, `ipBlock` on ingress, a second namespace, a wrong port, a provider rule nobody configured,
an extra permissive policy, including one that appears only on the IPv4-embedded IPv6 render) and
requires the assertion to reject it. It needs `helm`, `ruby`, and `python3`; it does not need a
cluster.

## Not in scope

- Worker workspace policy. The Worker names this namespace and port in its own allow policy.
- Budget enforcement, model policy, and the provider credential. Those are the Gateway's own checks.
- Where the Gateway process runs. The reference deployment in SPEC §6.1/§6.3 places it on the cloud
  host, where no `NetworkPolicy` applies and this chart is not installed; the Worker's peer
  configuration (`Worker:Workspace:Gateway`) and this chart assume an in-cluster install in
  `platform`. That placement is an open decision
  ([ADR-0040](../../docs/adr/0040-the-llm-gateway-is-a-direct-attempt-peer.md),
  docs/architecture/infrastructure-management.md §15), and the egress rules are what an in-cluster
  install needs so that a default-deny namespace does not leave the Gateway mute.
