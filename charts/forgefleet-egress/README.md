# charts/forgefleet-egress

The enforcing egress proxy for a Forge Fleet execution cluster: a deny-by-default Squid that
loads compiled `EgressProfile` ACLs and is reachable only through the NetworkPolicies this
chart owns.

|             |                                                                                                                                                                                                                                            |
| ----------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**  | P1 chart — renders and is asserted by `make egress-chart-check`; not deployed to a cluster yet                                                                                                                                             |
| **Spec**    | [§17 SEC-02/SEC-03](../../SPEC.md#17-security-and-managed-egress) · [§18](../../SPEC.md#18-egress-profiles-and-credentials)                                                                                                                |
| **Related** | [Egress profiles](../../docs/egress-profiles.md) · [Infrastructure management §8, §9.1](../../docs/architecture/infrastructure-management.md#8-egress-architecture-and-ownership) · [Threat model T9](../../docs/security/threat-model.md) |
| **Code**    | [SquidAclCompiler](../../src/ForgeFleet.Contracts/Egress/SquidAclCompiler.cs) · [EgressProfileSet](../../src/ForgeFleet.Contracts/Egress/EgressProfileSet.cs) · [verify script](../../scripts/egress/verify-egress-chart.sh)               |

```bash
helm install forgefleet-egress charts/forgefleet-egress   # into the platform namespace
make egress-chart-check                                   # the gate CI runs
```

It installs into the `platform` namespace that [charts/forgefleet](../forgefleet) creates. It
does **not** create the namespace and it does **not** edit the foundation chart — the platform
namespace is default-deny there, and the chart that owns a peer adds the peer's allow rules
([§9.1](../../docs/architecture/infrastructure-management.md#91-platform-foundation-chart-p1)).

## What it installs

| Object                    | Why                                                                                                                         |
| ------------------------- | --------------------------------------------------------------------------------------------------------------------------- |
| `Deployment`              | Squid, non-root, read-only root, all capabilities dropped, no auto-mounted service-account token, resource requests/limits   |
| `Service`                 | `ClusterIP` only — the proxy is a cluster-internal service and must never be a public relay                                 |
| `ConfigMap` (config)      | The base [squid.conf](files/squid.conf) — deny by default, `CONNECT`-only, 443-only, refuses IP literals and private ranges |
| `ConfigMap` (ACL base)    | One always-mounted `*.conf`, so the include glob is never empty (see below)                                                 |
| `NetworkPolicy` (ingress) | Proxy port reachable only from the configured client namespaces (asserted: peers are name selectors, not `{}`)               |
| `NetworkPolicy` (egress)  | Cluster DNS, plus the operator's explicit internet destinations — the one deliberate exception                              |

The image is pinned by digest (`ubuntu/squid@sha256:…`), not by tag, so a tag re-point cannot
change what runs (SEC-08). To check whether the pin is still current, compare it with the tag:

```bash
docker buildx imagetools inspect ubuntu/squid:7.2-26.04 --format '{{json .Manifest}}'
```

A mismatch means a deliberate bump is due; the gate renders the digest from `values.yaml`, so it
asserts the pin is a digest but cannot know whether that digest is the newest release.

## Fail closed

[EG-14](../../docs/egress-profiles.md#13-acceptance-criteria) says a policy failure or a proxy
outage must fail closed, and the chart is built so a misconfiguration cannot fail open:

- The base config's **last rule is `http_access deny all`**, and it contains no `allow`.
- Compiled ACLs are included from a directory that **always holds at least one file**. Squid
  treats `include …/*.conf` matching nothing as a fatal configuration error, so the chart
  mounts a placeholder ConfigMap unconditionally. Without it, an install with no compiled
  policy would crash rather than deny — and a crash-looping proxy is an outage, not a
  fallback to direct internet.
- The reconciler's ConfigMap is an **optional** projected source. Before the reconciler exists
  it is absent, the placeholder remains, and the proxy denies every request. This is asserted
  live by [the verify script](../../scripts/egress/verify-egress-chart.sh) §6, including a
  control run that relaxes the terminal deny and shows the same CONNECT succeeding — so a 403
  is the policy, not the network.
- No internet-egress NetworkPolicy is rendered unless `egress.internetDestinations` names a
  destination. An install that has not said what the proxy may reach cannot reach anything.

## One policy per proxy

The compiler emits an ACL for **one workload** —
`SquidAclCompiler.Compile(policy, aclName)` — and every compiled file ends in its own terminal
`http_access deny all`. Two compiled files mounted side by side would make the second
unreachable, because the first file's terminal deny swallows everything.

So this chart serves **one policy**, named by `compiledAcls.defaultProfile` (default
`offline`, which permits no external destination). That is the designated default profile from
[the issue](https://github.com/forge-fleet/forge-fleet/issues/23), not per-workload identity.

**The proxy does not infer the workload from a header or a claimed workspace ID.** Doing so is
named as forbidden by [infrastructure management §8](../../docs/architecture/infrastructure-management.md#8-egress-architecture-and-ownership), and it would let any workload claim
another's policy. Mapping a request to the right workload needs authenticated, short-lived
per-workspace credentials (or a dedicated proxy per workload), and that is the reconciler's
job — [§9.3](../../docs/egress-profiles.md#93-reconciliation), out of scope here.

## What this does not prove

The gate is a chart assertion plus a live Squid run of the rendered config. It does **not**
prove:

- **EG-01 / EG-02** — a real workload reaching an approved host and being refused elsewhere
  through a real cluster's NetworkPolicy. That needs a cluster and belongs to a later issue.
- **EG-04 / EG-05** in full — DNS alias, redirect, and rebinding behaviour against a live CNI.
- **EG-06, EG-11, EG-16** — identity, another workspace's policy, readiness before start.
- **TLS inspection** — this is destination filtering only; HTTPS paths and bodies are opaque
  ([§2.2](../../docs/egress-profiles.md#22-https-limitations), [ADR-0014](../../docs/adr/0014-bounded-research-gateway.md)).
  It must not be read as "browse safely" for a `research` grant.

## The proxy's own egress

The proxy is the one workload that must reach the internet; its egress NetworkPolicy is a
deliberate exception. Keep it narrow: list the CIDRs it may reach and the `except` ranges it
must not, and leave `egress.internetDestinations` empty until an operator states the policy. A
`0.0.0.0/0` allow with no `except` for the private ranges is not a default and should not
become one.
