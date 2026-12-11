# Agent workloads that need a container runtime

|             |                                                                                                                                                                                                                                                                                                                                                                   |
| ----------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**  | Decision note — records what was measured on 2026-12-11 and the shape that follows; nothing here is implemented past the sidecar proposal                                                                                                                                                                                                                         |
| **Spec**    | [§8 Trust boundaries](../../SPEC.md#8-trust-boundaries) · [§13.2 Build sequence](../../SPEC.md#132-build-sequence) · [§17 SEC-02/SEC-07](../../SPEC.md#17-security-and-managed-egress) · [§19](../../SPEC.md#19-reliability-data-and-operations)                                                                                                                  |
| **Related** | [Threat model](threat-model.md) · [Infrastructure management §10](../architecture/infrastructure-management.md#10-worker-reconciler-design-net) · [Local macOS/K3s guide](../guides/local-macos-k3s.md) · [Egress profiles](../egress-profiles.md) · [ADR-0028](../adr/0028-worker-workspace-reconciler.md) · [ADR-0009](../adr/0009-buildkit-sandbox-profile.md) |

**Question this answers.** An agent's test suite uses Testcontainers, which needs a Docker daemon. The
agent Pod is `restricted`, runs as a non-root uid, and carries no ServiceAccount token
([SPEC §17 SEC-02](../../SPEC.md#17-security-and-managed-egress)). Should the cluster grant the agent
enough privilege to run its own containers — and does moving from Docker Desktop's Kubernetes to Lima
change the answer?

**Short answer.** No to the first, and no to the second. A container daemon is root over its node, and
the node holds the cluster's control plane. The safe shape is a **separate, disposable sandbox that
holds no cluster credential**, reached over one narrow policy — or, better for most suites, **platform-run
service sidecars** that need no daemon at all.

## 1. What was measured

Probed on Docker Desktop's Kubernetes (v1.37, arm64, `kind` node) on 2026-12-11:

| Probe                                           | Result                                                                           |
| ----------------------------------------------- | -------------------------------------------------------------------------------- |
| `hostUsers: false` on a Pod                     | Works — the Pod gets its own user namespace (uid 0 mapped to a 65 536-uid range) |
| `unshare -U` under seccomp **`RuntimeDefault`** | `EACCES` — a nested user namespace cannot be created                             |
| `unshare -U` under seccomp **`Unconfined`**     | Works (`Seccomp: 0`)                                                             |
| `unshare -m` + `mount -t tmpfs`                 | `EPERM` even with seccomp unconfined                                             |
| `/dev/fuse` inside the Pod                      | Absent — no `fuse-overlayfs`, so no rootless storage driver                      |
| Node sysctls                                    | `max_user_namespaces = 109195`, `unprivileged_userns_clone = 1`                  |

The consequence is concrete: **Testcontainers cannot run in the agent Pod on this node at any security
setting**, because the mount namespace a nested runtime needs is not delegable. Making it work
elsewhere requires `seccompProfile: Unconfined`, `allowPrivilegeEscalation: true`, a writable
`/var/lib` path, and a Docker daemon — which is a root daemon able to mount the host filesystem.

## 2. Why the agent must not get a daemon

[SPEC §8](../../SPEC.md#8-trust-boundaries) states the rule this note applies: the Supervisor runs
inside the Agent Pod, so *"its messages and acknowledgements cannot prove policy compliance. Limits,
credential revocation, Pod shutdown, and verification of GitHub results are performed outside the
agent."* A daemon and API access move four controls inside the untrusted process:

| Control                   | Today                                                                                                      | With a daemon or API access                               |
| ------------------------- | ---------------------------------------------------------------------------------------------------------- | --------------------------------------------------------- |
| Kill (LC, SPEC §9.1)      | the Control Plane moves the run to `Terminating`; the Worker deletes the namespace, which cascades the Job | the agent recreates the workload; `Kill` becomes advisory |
| Cleanup (LC-13, AC-08)    | namespace deletion is the platform's reclaim                                                               | the agent leaves objects the sweep does not know about    |
| Digest pinning (SEC-08)   | the Worker names the image                                                                                 | the agent names whatever image it writes                  |
| Secret isolation (SEC-06) | no token in the Pod                                                                                        | a bound token is granted authority                        |

A namespace is also **not** a tenant boundary. §8 says so in terms: *"namespaces and the rootless runtime
are not a boundary against hostile public tenants; the VM is the outer barrier."* Roles and RoleBindings are
namespaced resources, so a binding *can* be scoped to one namespace — that is not the problem. The problem is privilege
escalation: a subject that may create Roles or bindings can attach a ClusterRole it already holds, or use `escalate`/`bind`
to reach one it does not, and Kubernetes refuses to let a Role grant more than its author holds rather than making the
namespace a tenancy boundary. And Pod Security Admission constrains a PodSpec the agent itself writes, which is the wrong
side of the check.

The resource quota is worth keeping and is already rendered by the Worker template (default
`4` CPU / `8Gi` limits / `10` pods). But it is a **bound, not a boundary**: it stops one attempt from
starving the node; it does not stop the agent from being root.

## 3. Does Lima change the answer?

It narrows the blast radius for the operator's Mac and does **not** make the agent privileged safely.
What the Lima profile genuinely provides ([`infrastructure/local/lima.yaml`](../../infrastructure/local/lima.yaml)):

- no host mounts (`mounts: []`), no SSH agent forwarding, no published application or API ports;
- a node-level workload egress deny for the pod CIDR (`ip saddr 10.42.0.0/16 … drop` in
  [`forge-egress.nft`](../../infrastructure/local/forge-egress.nft));
- a VM between the agent and macOS.

What it does not provide, as the guide itself records
([§12](../guides/local-macos-k3s.md#12-results-observed-when-the-guide-was-run)):

- **the host-side firewall is an open decision** — nothing blocks LAN, host, or metadata from the VM;
- the node ruleset matches **`ip saddr 10.42.0.0/16` only** — a process that leaves the pod network
  namespace (hostNetwork, privileged) is not matched, and there is no `ip6` table.

And inside that VM, `kubelet` and `containerd` run as root. Write access to `/var/lib/k3s`,
`/run/k3s`, or `/etc/rancher/k3s/k3s.yaml` is cluster-admin. So on single-node K3s the distance between
"escaped the pod" and "owns the cluster" is one `hostPath`. Lima does not change that; it only means the
operator's laptop survives.

**What Lima does enable** is the cheap thing the decision needs: a **second VM**. Put the privileged
test runtime in a VM that holds no kubeconfig and no Control Plane credential, and a compromise costs a
disposable machine.

## 4. Options, ranked

### 4.1 Platform-run service sidecars — recommended first

The Worker renders the services a suite needs into the attempt namespace from the same fixed template
that renders the quota, and injects their addresses as a **mounted Secret**, never a value the agent
supplies.

- Zero new authority: the agent still has no token, no Role, no daemon.
- Bounded by the quota that already exists.
- Covers the common case — Postgres, Redis, MinIO, a fake provider — without Testcontainers.
- Negative controls are cheap: the Job still has no `env` and no token; the sidecar's policy admits only
  its own namespace; a test asserts both.
- Cost: one more object group in
  [`WorkspaceObjectRenderer`](../../src/ForgeFleet.Worker/WorkspaceObjectRenderer.cs) and a
  `Worker:Workspace:Services` section.

### 4.2 A dedicated test sandbox in its own VM — for suites that genuinely need a daemon

[SPEC §13.2](../../SPEC.md#132-build-sequence) already names this shape for the builder: *"if the safe
profile does not work, provision a separate builder VM rather than silently enabling privileged mode."*
The same reasoning applies here, under
[SEC-07](../../SPEC.md#17-security-and-managed-egress) ("separate per-build sandbox with no shared
daemon or global secrets; security-profile exceptions only after review").

- A `forgefleet-tests` VM (or a second node) running a rootless container daemon, labelled as the
  sandbox, holding **no** kubeconfig and no Control Plane credential.
- The agent reaches it over one NetworkPolicy and one `DOCKER_HOST` / `TESTCONTAINERS_HOST_OVERRIDE`
  value the Worker sets from configuration.
- A compromise owns a disposable VM; the cluster control plane is not on it.
- Cost: a second VM to build, pin, and firewall; the exception is reviewable once rather than per attempt.

### 4.3 Rewrite the suites — cheapest, no cluster change

Replace `Testcontainers` with in-process fixtures (`WebApplicationFactory`, `Respawn`, an in-namespace
Postgres from 4.1). A code change in the projects under test, nothing to secure.

### 4.4 Granting the agent Pods and Roles — rejected

This is the arrangement the question proposed. It re-implements the Worker's fixed template as
admission policy, and then owns two implementations of one rule that must not drift (the DRY cost);
it moves the enforcement point inside the thing being enforced; and it cannot be made safe on a
single-node cluster because `kubelet` and `containerd` are root in the same node's trust domain.

## 5. If 4.2 is ever taken, the criteria it must meet

1. The [host firewall](../guides/local-macos-k3s.md#9-security-gate--required-before-running-agents) is
   implemented: LAN, host, and metadata blocked for IPv4 **and** IPv6.
2. The node ruleset gains an `ip6` table and covers non-pod sources, or asserts they cannot exist.
3. The test runtime lives in a **separate VM or node** from the kubelet and holds no kubeconfig.
4. The agent Pod still has no ServiceAccount token and no Role/Binding verbs.
5. A negative test: `DOCKER_HOST` pointed at the Worker's node is refused; only the test sandbox answers.
6. One recorded review of the exception, tagged SEC-07, naming why the safe profile failed
   (the measurement in §1 is that evidence for this node).

## 6. What this note does not claim

- Nothing here is implemented past the measurement in §1; the sidecar path (4.1) is a proposal.
- The measurement is one node and one kernel. A different runtime may delegate mount namespaces; the
  reasoning in §2 does not depend on it.
- No penetration test has been performed, consistent with the
  [threat model's](threat-model.md) own status.
