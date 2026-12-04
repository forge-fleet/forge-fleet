# ADR-0024: The egress proxy is a separate chart that serves one designated policy

|                  |                                                                                                                                                                                                                                                                                         |
| ---------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                    |
| **Date**         | 2026-12-04                                                                                                                                                                                                                                                                              |
| **Spec**         | [§17 Security and managed egress](../../SPEC.md#17-security-and-managed-egress) · [SEC-02](../../SPEC.md#17-security-and-managed-egress) · [SEC-03](../../SPEC.md#17-security-and-managed-egress) · [§18 Egress profiles](../../SPEC.md#18-egress-profiles-and-credentials)             |
| **Related**      | [ADR index](README.md) · [ADR-0013](0013-argocd-gitops.md) · [ADR-0014](0014-bounded-research-gateway.md) · [egress profiles](../egress-profiles.md) · [infrastructure management §8, §9.1](../architecture/infrastructure-management.md#9-registry-builder-and-preview-infrastructure) |
| **Verification** | [verify-egress-chart.sh](../../scripts/egress/verify-egress-chart.sh) · [chart README](../../charts/forgefleet-egress/README.md) · [SquidAclCompiler tests](../../tests/unit/ForgeFleet.Contracts.Tests/SquidAclCompilerTests.cs)                                                       |

## Context

[§17](../../SPEC.md#17-security-and-managed-egress) requires a mandatory egress proxy;
[§18](../../SPEC.md#18-egress-profiles-and-credentials) gives the profile model;
[infrastructure management §9.1](../architecture/infrastructure-management.md#91-platform-foundation-chart-p1)
leaves "the chart that owns a peer" to add the allow rules for that peer, because the platform
namespace is default-deny. Two implementation choices were left open and would be second-guessed
by the next person:

1. **Subchart or separate chart?** A subchart of `charts/forgefleet` would share values and release
   state with the foundation chart.
2. **One policy or many?** [`SquidAclCompiler.Compile`](../../src/ForgeFleet.Contracts/Egress/SquidAclCompiler.cs)
   renders a policy for **one** workload and ends it with a terminal `http_access deny all`. The
   issue forbids inferring the workload from a header or a claimed workspace ID
   ([§8](../architecture/infrastructure-management.md#8-egress-architecture-and-ownership)), and
   per-workload identity is a later issue.

A third detail surfaced while building it: Squid treats `include /path/*.conf` matching **nothing**
as a fatal configuration error. A chart that mounts an absent ConfigMap "safely" therefore does not
fail closed — it crash-loops. [EG-14](../egress-profiles.md#13-acceptance-criteria) requires fail
closed, so the naive include is wrong.

## Decision

**The proxy is its own chart, `charts/forgefleet-egress`.** The foundation chart owns namespaces,
quotas, and the default-deny; the proxy chart owns the proxy pod and the allow rules for that pod.
Keeping them separate preserves "one chart per object" ([§6](../architecture/infrastructure-management.md#6-ownership-and-source-of-truth)) and lets the proxy chart's release be
installed and upgraded independently. It is not a subchart because a subchart would be one Helm
release with two owners' objects and one values file that both must edit — exactly the shared-resource
tangle [ADR-0013](0013-argocd-gitops.md) and [§6](../architecture/infrastructure-management.md#6-ownership-and-source-of-truth) avoid. The same Squid the specification names is
used, so no proxy-substitution ADR is needed.

**The chart installs one designated policy, and says so.** `compiledAcls.defaultProfile` names the
single profile the proxy serves (default `offline`, no external destination). The chart does not
read a header, does not claim a workspace ID, and does not mount several compiled ACLs — the
compiler's terminal deny makes all but the first unreachable anyway. Per-workload identity,
per-run ACLs, and the reconciler are out of scope and are not simulated.

**The include is made safe by an always-mounted placeholder, not by hoping the ConfigMap exists.**
The Deployment mounts a projected volume with a non-optional, chart-owned ConfigMap holding one
`*.conf`, and the reconciler's ConfigMap as an *optional* second source. A missing compiled policy
therefore leaves the proxy running with a base policy whose last rule is `http_access deny all` —
fail closed, per [EG-14](../egress-profiles.md#13-acceptance-criteria). The alternative, omitting
the include when no compiled policy exists, would make the config's shape depend on cluster state.

**The verification gate asserts security properties and shows its checks discriminate.** Each
property is asserted on `helm template`: non-root and seccomp, read-only root, capability drop,
`hostNetwork`/`hostPID`/`hostIPC`, `hostPort`, resource limits, a digest-pinned image, no
auto-mounted token, a deny-by-default base, an empty-client-list policy that denies ingress, the
internet-egress rule's shape, and ingress peers that are namespace selectors naming exactly the
configured clients. Nine of those have a **negative control** — a deliberately broken render the
same check must reject: auto-mounted token, writable root, missing limit, `hostPort`, a blanket
`allow` in the base config, root, a missing seccomp profile, `hostNetwork`, and an ingress peer of
`{}`. The remaining assertions (digest pin, deny-by-default base text, ClusterIP, the internet
branch) are covered by construction or by a dedicated render with non-default values rather than
by a mutation. A property that passed both a good and a bad manifest would prove nothing;
[`verify-buildkit-sandbox.sh`](../../scripts/m0/verify-buildkit-sandbox.sh) established that shape
for the builder and this gate reuses it.

## Consequences

- A cluster can run the proxy and it denies everything until the reconciler writes a compiled ACL.
  That is intended and is documented as a limitation, not a working egress path.
- Two Helm releases must be installed in order (foundation, then proxy) because the namespace must
  exist. Argo CD's sync waves carry that ordering once GitOps is wired (ADR-0013).
- The chart's `http_port` and `files/squid.conf` must agree; the gate fails if they drift.
- Serving more than one policy needs authenticated per-workload credentials or one proxy instance
  per workload. Either changes this decision, so it is recorded here rather than left implicit.
