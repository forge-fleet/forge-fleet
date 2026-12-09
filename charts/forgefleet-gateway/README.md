# forgefleet-gateway

The LLM Gateway's ingress policy for a Forge Fleet execution cluster. It admits **attempt
namespaces and nothing else** on the Gateway's configured port, which is the Gateway side of the
attempt ↔ Gateway pair (SPEC §6.2, §17 SEC-03; docs/architecture/infrastructure-management.md §9.1).

This chart does not deploy the Gateway image. The install issue owns the Deployment, Service, and
credentials; when it lands, its objects can join this chart or a sibling release. Until then this
chart is how the policy is tested independently of the image.

## What it renders

One `NetworkPolicy` in `namespace`:

- `podSelector` selects the Gateway pods by `gateway.podLabels`, never the whole namespace.
- `policyTypes: [Ingress]` only.
- One ingress rule from a `namespaceSelector` matching `attemptNamespaces.matchLabels`, which are
  the labels the Worker puts on every attempt namespace (`app.kubernetes.io/name:
  forgefleet-workspace` and `app.kubernetes.io/managed-by: forgefleet`).
- One TCP port, `gateway.port`.

No `ipBlock`, no empty selector, no second source. An empty attempt selector or pod selector is a
render failure rather than a broad default.

## Values

| Value | Default | Meaning |
| --- | --- | --- |
| `namespace` | `platform` | Namespace the Gateway runs in. Required. |
| `gateway.podLabels` | `app.kubernetes.io/name: forgefleet-gateway` | Labels selecting the Gateway pods. |
| `gateway.port` | `8080` | Port the Gateway exposes to attempts. |
| `attemptNamespaces.matchLabels` | workspace name + managed-by labels | Labels every attempt namespace carries. |
| `commonLabels` | `{}` | Extra labels on rendered objects. |

## Install and verify

```sh
helm upgrade --install forgefleet-gateway charts/forgefleet-gateway \
  --namespace platform --set namespace=platform

./scripts/gateway/verify-gateway-chart.sh
```

`verify-gateway-chart.sh` renders the chart, asserts the peer set and port, requires an unsafe
render to fail (missing selectors, a zero or out-of-range port, a blank namespace), and then breaks
each property in turn (empty selector, ipBlock, a second namespace, a wrong port) and requires the
assertion to reject it. It needs `helm`, `ruby`, and `python3`; it does not need a cluster.

## Not in scope

- The Gateway's egress. It is a platform workload; this chart only owns ingress from attempts.
- Worker workspace policy. The Worker names this namespace and port in its own allow policy.
- Budget enforcement and model policy. Those are the Gateway's own checks.
