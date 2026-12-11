# Forge Fleet — infrastructure management and GitOps

|             |                                                                                                                                                                                                                                                                                                                                                                                                                                  |
| ----------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Version** | 0.1                                                                                                                                                                                                                                                                                                                                                                                                                              |
| **Date**    | 2026-12-01                                                                                                                                                                                                                                                                                                                                                                                                                       |
| **Status**  | Proposed architecture — nothing below is implemented                                                                                                                                                                                                                                                                                                                                                                             |
| **Spec**    | [§6 System context](../../SPEC.md#6-system-context) · [§7 Topology](../../SPEC.md#7-deployment-topology-and-sizing) · [§17 Security](../../SPEC.md#17-security-and-managed-egress) · [§22 Repository layout](../../SPEC.md#22-repository-layout-and-engineering-approach)                                                                                                                                                        |
| **Related** | [Local macOS/K3s guide](../guides/local-macos-k3s.md) · [SPEC §16 lifecycle](../../SPEC.md#16-agent-lifecycle-management-and-human-in-the-loop-steering) · [ADR-0006 runtime adapter](../adr/README.md) · [ADR-0002 sandbox runtime](../adr/README.md) · [ADR-0005 policy ownership](../adr/README.md) · [ADR-0013 GitOps controller](../adr/0013-argocd-gitops.md) · [M0 evidence](../m0-poc.md) · [AGENTS.md](../../AGENTS.md) |

This document specifies the installation and GitOps layer: how the cluster is created, what
manages it afterwards, and which components are trusted to change it. It refines the deployment
picture in [SPEC §6](../../SPEC.md#6-system-context) and
[§7](../../SPEC.md#7-deployment-topology-and-sizing); it does not redefine anything there.

**Read the status caveat first.** [AGENTS.md](../../AGENTS.md) records the P1 foundation as
built: the Helm charts in `charts/forgefleet`, `charts/forgefleet-egress`,
`charts/forgefleet-gateway`, and `charts/forgefleet-control-plane`, the EgressProfile CRD and profile
manifests in `deploy/`, and the Lima
VM + nftables egress in `infrastructure/local/` all exist as concrete files. The rest of this
document — the registry, GitOps controller wiring, and the bootstrap Make targets below — is
still design. The Worker chart exists (`charts/forgefleet-worker`) and `scripts/local/install.sh` installs the
cluster side; see [the local guide §10.1](../guides/local-macos-k3s.md#101-installing-the-platform-on-docker-desktop-kubernetes). Command names, CRD names, namespaces, and Make targets for not built components are
proposals, not an installer, and no version or checksum below has been tested.

The companion guide for a single development machine is
[local macOS/K3s](../guides/local-macos-k3s.md). Requirements live in
[SPEC.md](../../SPEC.md); per-contract status is tracked once, in
[§27](../../SPEC.md#27-contract-status).

## 1. Goal and decisions taken

Forge Fleet is a Kubernetes-native platform for autonomous software development
([SPEC §1](../../SPEC.md#1-positioning)). The infrastructure must be installable, upgradable, and
recoverable reproducibly, without ever granting a coding agent administrative authority
([SPEC §8](../../SPEC.md#8-trust-boundaries)).

- The product, charts, bootstrap, examples, and security policies are open in
  `forge-fleet/forge-fleet` under Apache-2.0 ([SPEC §24](../../SPEC.md#24-open-source-and-licensing);
  the license is in effect in this repository's [`LICENSE`](../../LICENSE)).
- An installation owner's real configuration lives in a separate private
  `forge-fleet/forge-fleet-ops` repository. It is not a required dependency of the product.
- **Argo CD** is the GitOps controller for the reference installation, managing the long-lived
  Kubernetes components. The Forge Fleet Worker manages the short-lived workspace resources.
  Helm charts stay independent of the GitOps tool, so a different controller can be adopted
  without rewriting them. The choice is recorded in
  [ADR-0013](../adr/0013-argocd-gitops.md).
- Bootstrap manages the VM, K3s, and host-level security. GitOps inside the cluster does not
  replace that layer.
- The .NET Control Plane holds dynamic policy and tasks. The .NET Worker runs in the K3s cluster.
  On a MacBook M3 with 36 GiB RAM this is a Linux ARM64 VM running K3s
  ([guide §2](../guides/local-macos-k3s.md#2-vm-resources)); a cloud server holds the
  always-available Control Plane.

## 2. Architecture and trust boundaries

```mermaid
flowchart TD
    Admin[Administrator] --> Ops[Private installation Git]
    Public[Public product monorepo] --> Release[Reviewed release artifacts]
    Release --> Ops
    Admin --> Boot[Bootstrap CLI / Ansible]
    Boot --> VM[Lima VM / Ubuntu / K3s]
    Boot --> Argo[Argo CD]
    Ops --> Argo
    Argo --> Infra[Registry / Squid / Admission / Worker]
    CP[Cloud .NET Control Plane] <--> Worker[Local .NET Worker]
    Infra --> Worker
    Worker --> Workspace[Ephemeral workspace namespaces]
    Worker --> ProxyPolicy[Dynamic egress policies]
    Workspace --> Proxy[Restricted egress proxy]
    Workspace --> LLM[LLM Gateway]
    Workspace --> API[Scoped Workspace API]
```

| Level | Owner                          | Scope                                                                           |
| ----- | ------------------------------ | ------------------------------------------------------------------------------- |
| L0    | Administrator / bootstrap      | Lima, Linux, K3s, firewall, node DNS, registry CA, backup                       |
| L1    | Argo CD / administrator        | Long-lived namespaces, security, proxy, registry, worker, observability         |
| L2    | Forge Fleet Worker/reconcilers | Workspace namespaces, Jobs, PVCs, Services, preview deployments, runtime policy |
| L3    | Agent Supervisor               | Copilot session, steering, events; **not** a security boundary                  |

The cloud Control Plane and the execution cluster are independent systems, not one Kubernetes
cluster stretched across a WAN ([SPEC §6](../../SPEC.md#6-system-context)). The Worker opens an
outbound authenticated connection; no administrative port on the Mac is published. For the MVP the
cloud Control Plane may be deployed with systemd or Compose on its own server — the choice depends
on that server's capacity. That is a deployment convenience, not a second trust domain: the
Control Plane and LLM Gateway are trusted wherever they run
([SPEC §8](../../SPEC.md#8-trust-boundaries)).

## 3. Repository strategy

`charts/` and `docs/` follow [SPEC §22](../../SPEC.md#22-repository-layout-and-engineering-approach).
`infrastructure/` is an addition this document proposes; SPEC §22 does not name a bootstrap
location. `infrastructure/local/` exists today (the Lima VM and the node egress allowlist);
`infrastructure/bootstrap`, `gitops`, and `profiles` are still design.

### 3.1 Public product monorepo

```text
forge-fleet/
  src/
  tests/
  images/
  infrastructure/
    local/
      lima.yaml
    bootstrap/
      k3s/
      ansible/
    gitops/argocd/
      projects/
      applications/
    profiles/
      local-macos/
      local-linux/
      existing-kubernetes/
  charts/
    forgefleet/
    egress-proxy/
    registry/
  deploy/
    crds/
    policies/
  docs/
    architecture/infrastructure-management.md
    guides/local-macos-k3s.md
  Makefile
```

It holds reusable templates, default values, example AppProjects/Applications, policy definitions,
tests, and release tooling. It holds **no** real tokens, kubeconfigs, keys, customer data, or
private infrastructure addresses ([AGENTS.md rule 3](../../AGENTS.md)).

### 3.2 Private installation repository

```text
forge-fleet-ops/
  clusters/macbook/
    root-app.yaml
    applications/
    values/
  environments/
    development/
    production/
  policies/
    global-egress.yaml
    resource-limits.yaml
  bootstrap/
    inventory.example.yaml
  secrets/
    README.md
```

It holds the desired state of one installation: approved release revisions, overrides, network
topology, operational policy, and references to secrets. Secrets come from an external secret store
or from SOPS with keys outside Git — never plaintext. SOPS inside Argo CD needs a separately
verified integration (a plugin or an operator); decryption is **not** built in, so do not assume it.

For the first local PoC, one public repository plus a local ignored values file is acceptable. A
separate ops repository is recommended before agents get write access to Forge Fleet's own source
and before automatic production sync is enabled. A separate *public* infrastructure repository is
not needed: shared charts and code change together in one pull request.

### 3.3 Release boundary

CI publishes reviewed OCI images and versioned Helm charts; a release manifest pins versions and
digests. The ops repository references approved artifacts or an approved commit SHA
([SPEC §17 SEC-08](../../SPEC.md#17-security-and-managed-egress)). Agent branches, pull requests,
and arbitrary mutable tags must never deploy automatically. Protect release workflows, tags, and
ops branches; keep GitHub Actions permissions minimal; a pull request from untrusted code must not
receive production credentials. Signatures and SBOMs are the next step, and signature
*verification* has to be enforced by an admission policy — a signature nobody checks enforces
nothing.

## 4. Bootstrap: who runs what, and when

Bootstrap is run by an administrator on the Mac or on the target machine. The planned interface:

```bash
make vm-create       # Lima + Ubuntu ARM64
make bootstrap       # K3s prerequisites, firewall, trust, Argo CD
make infra-sync      # apply the approved root application / sync
make security-test   # network, admission, registry probes
make worker-enable   # registration and activation only after checks pass
make infra-status
```

These are designed Make targets. An implementation must be idempotent and must check
prerequisites, the current kube-context, architecture, free disk, versions, errors, and state.
A destructive reset requires explicit confirmation. Bootstrap uses a temporary administrative
kubeconfig that is never mounted into agent workloads.

1. Check Homebrew/Lima, the pinned image/version/checksum, the K3s release, and available resources.
2. Create the VM with no host mounts and no SSH agent forwarding; configure an external firewall and
   rules for host/LAN access. NAT is not isolation.
3. Install K3s and configure audit, TLS, registry DNS/CA, local storage, and CNI/network-policy
   enforcement. Confirm version compatibility at startup.
4. Install pinned Argo CD and wait for readiness; expose its UI to administrators only, over a
   protected channel.
5. Attach the approved installation repository with read-only credentials, create AppProjects, and
   create the root application.
6. Deploy the base security, network, storage, and platform resources.
7. Run the security probes. If one fails, leave the worker inactive.
8. Register the worker with its own identity and report capabilities, pool ID, and actual readiness
   to the Control Plane.

After a VM restart, K3s and Argo CD restore the long-lived components; the Worker re-runs its checks
and reconciliation before accepting tasks. The Mac may be powered off. The Control Plane must not
consider it available without a heartbeat
([SPEC §19](../../SPEC.md#19-reliability-data-and-operations),
[§11.3](../../SPEC.md#113-leases-and-fencing)).

The local-only subset of these targets is specified in
[guide §7](../guides/local-macos-k3s.md#7-makefile); the rest are design. Host access to the
cluster API is `make kubeconfig` / `make tunnel`, described in
[guide §8](../guides/local-macos-k3s.md#8-cluster-management).

## 5. Argo CD application layout

| Application         | Contents                                                                          | Proposed wave |
| ------------------- | --------------------------------------------------------------------------------- | ------------: |
| security-foundation | Namespaces, CRDs, RBAC, Pod Security Admission, admission controller and policies |     -30 / -20 |
| networking          | DNS policy, Squid, Service, default-deny policies                                 |           -10 |
| registry            | OCI registry, Service, PVC, TLS/auth integration                                  |             0 |
| observability       | Metrics/logging baseline, optional dashboards                                     |             5 |
| forgefleet-worker   | Worker, Workspace API, policy reconciler                                          |            10 |
| validation          | Security probes / validation gate                                                 |            20 |
| activation          | Worker enablement after verified readiness                                        |            30 |

App of Apps is the recommended reference shape; sync waves order resources *within* one sync.
Child Applications need a health assessment or explicit orchestration/wait from bootstrap.
Individual Applications may sync independently, so wave annotations are not a universal dependency
manager.

Example child Application (conceptual — revision and path must match a real release):

```yaml
apiVersion: argoproj.io/v1alpha1
kind: Application
metadata:
  name: forgefleet-worker
  namespace: argocd
  annotations:
    argocd.argoproj.io/sync-wave: "10"
spec:
  project: forgefleet-platform
  source:
    repoURL: https://github.com/forge-fleet/forge-fleet.git
    targetRevision: REPLACE_WITH_APPROVED_COMMIT_SHA
    path: charts/forgefleet
  destination:
    server: https://kubernetes.default.svc
    # SPEC §6.1 puts the trusted platform components in the `platform` namespace.
    namespace: platform
  syncPolicy:
    automated:
      selfHeal: true
      prune: false
    syncOptions:
      - FailOnSharedResource=true
```

The example has no environment overrides; a real installation supplies them from the ops
repository, for example through a supported multi-source configuration or a separate pinned chart
wrapper. Do not copy the placeholder as a working manifest. Automated `prune` is off at the start to
reduce accidental deletion; enable it selectively once ownership and backup are verified. Registry
PVCs, namespaces, and CRD deletion need an explicit process of their own.

AppProjects restrict `sourceRepos`, destinations, and resource kinds. The root application and the
security project are administrative and are never delegated to the worker. An AppProject limit
supplements Kubernetes RBAC but does not replace it: access to the Argo CD namespace, its
credentials, and its repositories is equivalent to a high level of trust.

## 6. Ownership and source of truth

| Resource                          | Desired state             | Applied by                      |
| --------------------------------- | ------------------------- | ------------------------------- |
| VM, firewall, node config         | Bootstrap inventory / Git | Administrator / Ansible         |
| Argo CD, static policy            | Approved ops revision     | Bootstrap / Argo CD             |
| Proxy deployment, base ACL        | Git                       | Argo CD                         |
| Dynamic ACL revision              | Control Plane database    | `EgressPolicyReconciler`        |
| Registry Deployment / PVC         | Git                       | Argo CD                         |
| Registry data retention           | Operator policy           | Registry maintenance controller |
| Worker version / RBAC             | Git                       | Argo CD                         |
| AgentRun, workspace intent        | Control Plane database    | Worker reconcilers              |
| Jobs, app services, workspace PVC | Runtime desired state     | Worker reconcilers              |
| Actual status / readiness         | Kubernetes API + probes   | Kubernetes / Worker             |
| Temporary tokens                  | Credential Broker         | Broker / scoped secret delivery |

**One Kubernetes object has exactly one owner of desired state.** For example,
`squid-base-config` belongs to Argo CD and `squid-dynamic-acls` belongs to the policy controller. Do
not put a dynamic ConfigMap in a chart, and do not use `ignoreDifferences` as a general way to hide
a conflict. Do not create an Argo CD Application per workspace, and do not add Argo CD tracking
labels to dynamic resources.

The split follows [SPEC §12.1](../../SPEC.md#121-agent-definition-proposed-crd--json): the cloud
holds desired state and revision, the worker applies a controlled copy. Reconciling a
Control-Plane-owned revision against a Git-owned object is exactly the ownership conflict
[ADR-0005](../adr/README.md) has to settle.

## 7. Runtime: creating a workspace

```mermaid
sequenceDiagram
    participant C as Control Plane
    participant W as Worker
    participant K as Kubernetes
    participant E as Egress Controller
    participant B as Credential Broker
    C->>W: Task lease and desired policy revision
    W->>K: Namespace, admission labels, quotas, default deny
    W->>E: Reconcile scoped allowlist
    E-->>W: Applied revision
    W->>K: Launch restricted network probe
    K-->>W: Probe results
    W->>B: Request scoped temporary credentials
    B-->>W: Credentials
    W->>K: Agent Job and workspace mounts
    W-->>C: Running / observed generation
```

The Credential Broker is a **cloud** component ([SPEC §6.3](../../SPEC.md#6-system-context)); the
Worker calls it over the same outbound channel it uses for the Control Plane. It never listens for
inbound connections from the cluster.

Namespace names are generated server-side, one namespace per attempt, for example
`ff-ws-<id>-<attempt>` (the spec's conceptual name is `ws-per-attempt`,
[SPEC §6.1](../../SPEC.md#61-what-runs-where)). The Worker validates the lease and idempotency key,
then provisions the namespace, policy, quota, LimitRange, a ServiceAccount without automount, a PVC,
and connectivity probes. Credentials are issued only after a successful gate. The create/converge/delete of the namespace, PVC,
quota, limits, ServiceAccount, and network policies is the Worker's `WorkspaceReconciler`
([ADR-0028](../adr/0028-worker-workspace-reconciler.md)), and the egress probes in this sequence are not
built yet. The Workspace API
authorizes every request against workspace and run identity; names, ports, catalog entries, and
build options are validated, never passed through as arbitrary PodSpec
([SPEC §12.2](../../SPEC.md#122-workspace-api-v1)).

Kubernetes NetworkPolicy is asynchronous and has no universal "enforcement ready" condition.
Probes reduce risk but do not prove isolation. The baseline node firewall and admission rules must
already deny unsafe paths independently of per-workspace timing, and workloads must not be
scheduled before the required policy objects and checks exist.

## 8. Egress architecture and ownership

- The K3s network-policy controller (initial candidate) plus Squid, default deny. Cilium is an
  optional later profile requiring CNI-specific setup and testing, not a parallel drop-in
  enforcement layer ([SPEC §17](../../SPEC.md#17-security-and-managed-egress)).
- Static administrator policy defines forbidden destinations and ports and a globally permitted
  upper bound. Dynamic domain profiles may narrow that bound and may never weaken private-network,
  metadata, or host restrictions. An operator-approved global policy change goes through trusted
  ops Git, not an agent command.
- Agent, builder, browser, and preview app each have separate identities and policies. The browser
  test profile is internal-only; the research browser gets explicitly allowed domains. Preview apps
  are offline by default outside their dependency network
  ([SPEC §18](../../SPEC.md#18-egress-profiles-and-credentials)).
- Enforce with NetworkPolicy **and** a host firewall, not with `HTTP_PROXY` variables. Configure
  clients individually where needed. The proxy denies direct-IP destinations and prohibited resolved
  ranges, checks destination ports, resolves DNS itself, and revalidates on connect. Unsafe `CONNECT`
  usage is rejected. DNS access is restricted to an approved resolver with filtering and logging;
  direct DNS, DoH bypass, and QUIC/UDP egress are blocked where applicable.
- The proxy must map a request to a workspace policy reliably. The initial implementation uses
  authenticated, short-lived per-workspace proxy credentials or a dedicated proxy instance; it must
  not trust a user-supplied header or a claimed workspace ID. Credentials are scoped and revocable.
  Proxy routing/identity needs a PoC.
- A domain allowlist cannot guarantee the absence of exfiltration to allowed sites. Without TLS
  inspection, HTTPS paths and bodies are invisible. Shared hosting and DNS behaviour need attention.
  GitHub access must use scoped credentials; package ecosystems and base-image registries have
  separate policies, ideally mirrors. Node image pulls are not governed by Pod NetworkPolicy and
  need separate restrictions.

### 8.1 Dynamic application protocol

```json
{
  "profileId": "dotnet-developer",
  "desiredRevision": 18,
  "allowedDomains": ["github.com", "api.github.com", "api.nuget.org", "learn.microsoft.com"],
  "ports": [443]
}
```

The Control Plane authorizes an administrator change, validates it, and stores the revision and an
audit event. The full profile model — inheritance, wildcard semantics, temporary grants, and the
starter catalogue — is [egress profiles](../egress-profiles.md); the effective policy and the Squid
ACL are produced by
`EgressProfileSet` and `SquidAclCompiler` in
[src/ForgeFleet.Contracts/Egress](../../src/ForgeFleet.Contracts/Egress). The Worker fetches desired state over the authenticated channel. The policy reconciler
compiles deterministic ACLs, validates the Squid config, stages the update, reloads, runs allow/deny
probes, and only then reports `appliedRevision`. There is no applied acknowledgement before
verification. A failed expansion keeps the last known-good restrictive config; a failed restrictive
change blocks egress for the affected workload or pauses/terminates the run until resolved. Existing
tunnels can outlive a reload, so revocation requires closing the relevant connections or replacing
an isolated proxy instance. Missing identity or config means deny — never a fall back to an
unrestricted network.

## 9. Registry, builder, and preview infrastructure

The long-lived OCI registry (initial candidate: CNCF Distribution) is installed by Argo CD with a
persistent volume, TLS, and scoped authorization; the endpoint resolves from both nodes/containerd
and Pods. Bootstrap installs the trust CA and configures `/etc/rancher/k3s/registries.yaml` where
needed. The internal address is not public. The token service must enforce repository scopes; basic
auth alone does not give per-repository authorization. Node pulls use separate pull-only
credentials, and admission restricts the images that may run
([SPEC §14.1](../../SPEC.md#14-registry-browser-and-artifacts)).

BuildKit is a per-build or per-workspace ephemeral builder managed by `BuildReconciler`. The agent
invokes `workspace build` with a validated context, Dockerfile, target, platform, and allowed args.
The Worker snapshots the context without agent credentials, creates a restricted builder, pushes to
a scoped registry repository, records the digest, then cleans up. An immutable context snapshot and
an image digest are required for QA reproducibility. Arbitrary insecure entitlements, host sockets,
and host mounts are refused. Rootless BuildKit may need security exceptions; use a separate,
tightly constrained builder namespace or VM if necessary, and never weaken workspace security
globally. ARM64 compatibility and the actual sandbox behaviour require tests — the M0 gate proves
a Docker-hosted profile only ([ADR-0009](../adr/0009-buildkit-sandbox-profile.md),
[M0 evidence](../m0-poc.md#gate-4--buildkit-sandbox)).

`workspace deploy --build <id>` resolves the verified image digest and creates a constrained
Deployment/Service with test-only dependency secrets, then waits for readiness.
`workspace service add postgres --version 17` resolves an approved template; the browser uses an
isolated Playwright Pod. No Kubernetes API token reaches the agent or a preview app
([SPEC §13](../../SPEC.md#13-build-services-and-deployment),
[§14.2](../../SPEC.md#142-browser-and-testing)). The workspace build/deploy specification is still
to be written.

## 9.1 Platform foundation chart (P1)

`charts/forgefleet` is the first chart: it installs the platform foundation and nothing else.

| File                           | What it creates                                                                       |
| ------------------------------ | ------------------------------------------------------------------------------------- |
| `templates/namespaces.yaml`    | The long-lived namespaces with Pod Security Admission `enforce`/`audit`/`warn` labels |
| `templates/resourcequota.yaml` | A CPU/memory/pod quota on the platform namespace                                      |
| `templates/limitrange.yaml`    | Per-container default requests and limits, so a container without limits is bounded   |
| `templates/networkpolicy.yaml` | `default-deny` for the platform namespace                                             |
| `templates/_helpers.tpl`       | Shared labels and the Pod Security label block                                        |

Run it with `helm install forgefleet charts/forgefleet`, or let Argo CD render it (P2). It is
deliberately **not** an Argo `Application` and carries no sync-wave annotation: the workload
manifests stay plain Helm so the same chart installs into a cluster with no GitOps controller
([ADR-0013](../adr/0013-argocd-gitops.md)).

Two boundaries are deliberate:

- **Attempt namespaces are not here.** The Worker creates one per attempt at runtime from a fixed
  template ([§7](#7-runtime-creating-a-workspace)). A namespace per workspace in Git would turn
  every attempt into a Git change.
- **The chart does not add allow rules.** The platform namespace is default-deny, so a pod there
  has no network — including DNS — until the chart that owns a peer (egress proxy, LLM Gateway,
  registry, Worker) adds it. That keeps ownership with one chart per object ([§6](#6-ownership-and-source-of-truth)).
  The LLM Gateway chart is the exception that proves the rule: it owns its peer's *inbound* and
  *outbound* rules, because a Gateway that admits attempts but cannot resolve its provider is not a
  peer at all ([§9.1.2](#912-llm-gateway-chart-p1)).

The Kubernetes layer here complements the node allowlist in
[the local guide](../guides/local-macos-k3s.md#91-external-isolation); neither replaces the other.
NetworkPolicy is per-namespace and asynchronous, the node ruleset is neither.

### 9.1.1 Egress proxy chart (P1)

The peer rule above is what [charts/forgefleet-egress](../../charts/forgefleet-egress/README.md)
satisfies for the proxy. It is a separate chart, not a subchart of the foundation one: the
foundation chart owns namespaces, quotas, and the default-deny, and the proxy chart owns the proxy
pod and the allow rules for that pod. Folding it in would give one chart two owners' objects and
blur the "one chart per peer" rule above.

```bash
helm install forgefleet-egress charts/forgefleet-egress   # namespace: platform
make egress-chart-check                                   # the gate CI runs
```

It installs a deny-by-default Squid (`CONNECT`, 443, no IP literals, no private ranges), a
`ClusterIP` Service, and the proxy's own `NetworkPolicy` — an ingress allow for the proxy port and
an egress allow for cluster DNS plus the operator's explicit internet destinations, which is the
deliberate exception for the one workload that must reach the internet. The compiled-ACL include is
optional at render time and the base policy's last rule is an unconditional deny, so a missing
compiled set leaves the proxy refusing everything (EG-14).

**It serves one designated policy, not one per workload.** Mapping a request to a workload needs
authenticated short-lived proxy credentials (§8 forbids trusting a header or a claimed workspace
ID), and that is the reconciler's job ([egress profiles §9.3](../egress-profiles.md#93-reconciliation)).
It is out of scope for this chart and is not simulated.

### 9.1.2 LLM Gateway chart (P1)

The Gateway side of the attempt ↔ Gateway pair is
[charts/forgefleet-gateway](../../charts/forgefleet-gateway/README.md). It renders two
`NetworkPolicy` documents in the Gateway namespace — three when provider destinations are configured:

- `…-ingress`: the Gateway's pods, the attempt namespaces the Worker creates, and the configured
  Gateway port.
- `…-egress-dns`: the same pods, the cluster resolver, and the resolver port for UDP and TCP.
- `…-egress-provider`: one policy with one rule per operator-stated provider destination, on that
  destination's port.

It does not deploy the Gateway image (the install issue owns that) or admit the whole cluster, and
an empty `egress.providerDestinations` renders no provider rule rather than a `0.0.0.0/0` allow. The
template refuses a namespace that is not a DNS-1123 label, a port that is not an integer in 1..65535,
and a malformed CIDR, including an IPv4-embedded IPv6 address with a leading-zero octet.

```bash
helm install forgefleet-gateway charts/forgefleet-gateway --set namespace=platform \
  --set-json 'egress.providerDestinations=[{"cidr":"203.0.113.0/24","port":443}]'
make gateway-chart-check                                  # the gate CI runs
```

The Worker's allow policy names the same Gateway namespace and port, so the pair is configuration
on both sides rather than a hostname in code. The chart's negative controls reject an empty
`namespaceSelector`, an `ipBlock` on the ingress rule, a second source, a wrong port, and a provider
allow nobody stated before a cluster sees them (SPEC §6.2, §17 SEC-03;
[ADR-0040](../adr/0040-the-llm-gateway-is-a-direct-attempt-peer.md)). The Gateway is reached
directly, not through the egress proxy; its own outbound path is the §6.2 exception this chart
renders, because the platform namespace's default-deny would otherwise leave it without DNS or a
provider.

### 9.1.3 Control Plane and console chart (vertical slice)

[charts/forgefleet-control-plane](../../charts/forgefleet-control-plane/README.md) is the
in-cluster form of the cloud Control Plane. It runs **one image** — the API and the console SPA's
Vite build in `wwwroot` — behind one Service, so the browser and the API share an origin and no CORS
policy or second static host is needed. The cloud deployment remains free to use Compose or systemd
([§2](#2-architecture-and-trust-boundaries)); this chart is the Kubernetes path, not a second trust domain.

The chart requires an existing Secret in ASP.NET Core's `__` environment form: the PostgreSQL
connection string, the Development signing key, and the configured console credential. Passwords and
keys never enter `values.yaml`. This chart is a **Development install**: the Deployment sets
`ASPNETCORE_ENVIRONMENT=Development` because login signs with the Development issuer
([ADR-0003](../adr/0003-development-jwt-authentication.md)), and outside Development it answers `503`.
An install with login enabled but no credential or no single signing key fails startup validation
rather than accepting every caller. The SPA holds the minted token in memory only. A production
identity issuer remains a later decision and will change this value and the credential shape.

An attempt's tests that need a database or a cache are intended to get one rendered into their namespace by the Worker
rather than started by the agent. That shape is a **proposal** today — the Worker renders the Job, PVC, quota, LimitRange
and policies only — and the reasoning, the alternatives and the rejected option are in
[agent container runtimes](../security/agent-container-runtime.md).

## 10. Worker reconciler design (.NET)

Implement initially as `BackgroundService`s in the modular Worker process, and split out a separate
privileged component wherever a trust boundary requires it — especially credential issuance and
namespace provisioning. The Worker registers, claims, renews, and releases a lease, and provisions the
attempt namespace from a fixed template ([ADR-0021](../adr/0021-lease-lifecycle-and-expiry.md),
[ADR-0025](../adr/0025-worker-registration-and-readiness.md),
[ADR-0028](../adr/0028-worker-workspace-reconciler.md), [AGENTS.md](../../AGENTS.md)). The
registration contract `WorkerRegistration` will write into exists ([§12.3](../../SPEC.md#123-control-plane-api--agent-runs));
the reconciler that *drives* activation from observed state does not. No Supervisor runs in the
namespace yet.

| Reconciler             | Responsibilities                                                                                                                                                                     |
| ---------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| WorkerRegistration     | Identity, heartbeat, capabilities, activation — the **contract** exists (`/v1/workers/{id}`), the reconciler does not ([ADR-0025](../adr/0025-worker-registration-and-readiness.md)) |
| WorkspaceReconciler    | Namespace/PVC/quota lifecycle — **implemented** for create/converge/delete, fenced by the lease ([ADR-0028](../adr/0028-worker-workspace-reconciler.md))                             |
| AgentRunReconciler     | Jobs, supervision, finalization, cancellation                                                                                                                                        |
| EgressPolicyReconciler | Desired vs applied ACL and probes                                                                                                                                                    |
| BuildReconciler        | Build jobs, result digest, deadline                                                                                                                                                  |
| DeploymentReconciler   | Preview and dependency resources                                                                                                                                                     |
| CleanupReconciler      | TTL, orphans, preservation and deletion                                                                                                                                              |
| RegistryMaintenance    | Retention and safe garbage collection                                                                                                                                                |
| SecurityValidation     | Continuous checks and fail-closed activation                                                                                                                                         |

Use deterministic names, owner metadata, idempotency keys, retry backoff, leases/fencing tokens,
observed generations, and periodic resync in addition to watches
([SPEC §11.3](../../SPEC.md#113-leases-and-fencing)). Persist operation state in the authoritative
store; do not treat an in-memory `Channel` as a durable queue
([ADR-0011](../adr/0011-stateless-services-and-grant-persistence.md)). Do not silently start
duplicate runs after a reconnect. If the Control Plane is unavailable, refuse new runs and apply
local bounded lease/timeout policy to existing runs
([SPEC §19](../../SPEC.md#19-reliability-data-and-operations)). Emergency stop must work locally,
without LLM or cloud availability ([SPEC §16.8](../../SPEC.md#168-kubernetes-lifecycle)).

**RBAC caveat.** Namespace creation is cluster-scoped, and native RBAC cannot constrain `create`
to a name prefix. A worker allowed to create workloads may indirectly reach Secrets and Service
Accounts in the target namespace. Split provisioning from execution, restrict namespace mutations
with admission, use per-namespace RoleBindings where practical, and disallow escalation, bind,
impersonate, the node proxy, arbitrary Secret access, modification of admission policy, and access
to Argo CD. Validate labels and prevent a Pod Security downgrade. Agents get **no** Kubernetes API
permissions. Kyverno or `ValidatingAdmissionPolicy` complements Pod Security `restricted`;
exemptions for trusted infrastructure must be explicit and narrowly scoped. Do not grant
cluster-admin to an ordinary worker
([SPEC §17 SEC-02](../../SPEC.md#17-security-and-managed-egress)).

## 11. Health, failure handling, and recovery

Argo CD `Healthy`/`Synced` means resources converge according to its health model; it does not
attest security. Worker readiness is a separate, fail-closed gate. Monitor the proxy's applied
revision, denied connections, registry free space, the Kubernetes API, policy-controller health,
worker heartbeat, LLM availability, orphaned workspaces, and certificate expiry
([SPEC §19.2](../../SPEC.md#192-observability-and-operations)).

| Failure                                 | Response                                                                                                                 |
| --------------------------------------- | ------------------------------------------------------------------------------------------------------------------------ |
| VM offline                              | Control Plane marks the pool unavailable; no new leases                                                                  |
| Proxy unavailable / policy unverifiable | External network blocked; no unrestricted fallback                                                                       |
| Admission policy unavailable            | Deny creation of affected workloads; do not activate                                                                     |
| Registry full                           | Reject new builds; alert; safe retention cleanup                                                                         |
| Worker crash                            | Reconcile existing resources, leases, and checkpoints                                                                    |
| Argo CD unavailable                     | Existing workloads may continue under the last verified policies; block upgrades and new runs if the security gate fails |
| Git repository unavailable              | Retain the last approved state; no unverified upgrade                                                                    |
| Hard limit / compromised agent          | Revoke tokens, stop the workload, preserve authorized artifacts separately                                               |

Registry garbage collection must account for running and pending image references and for the
registry's concurrent-push behaviour; for Distribution, schedule a supported maintenance or
read-only mode if required. Deleting a namespace does not delete registry blobs. PVC reclaim policy
and local-path persistence must be documented. Backups cover ops configuration, the Control Plane
database, secret recovery material, the registry if required, workspace checkpoints, and the K3s
datastore according to its actual type. Test restores. A VM snapshot is not a substitute for a
consistent database backup ([guide §11](../guides/local-macos-k3s.md#11-operations-and-recovery)).

## 12. Updates and promotion

1. Build and test code and charts in the public monorepo; scan and publish immutable release
   artifacts.
2. A human reviews the release, provenance, compatibility, and migration notes.
3. Open an ops pull request to update the desired revision. Agents cannot modify this repository or
   approve its pull requests.
4. Drain the worker: stop accepting new runs, finalize or cancel current runs safely.
5. Back up state, sync the approved update in dependency order, and run the security probes.
6. Activate the worker only after the checks pass; roll back to the prior approved release if it is
   compatible. Database migrations may need a forward fix or a restore — do not assume a Git revert
   restores persistent state.

Emergency break-glass changes require an administrator audit trail and a subsequent reconciliation
back into approved Git. Argo CD self-heal can undo manual edits, so the emergency procedure must
handle sync suspension explicitly if needed. Never give an agent break-glass access
([SPEC §9.1](../../SPEC.md#91-command-authorization-and-precedence)).

## 13. Security acceptance criteria

Before granting real GitHub or LLM credentials ([SPEC §20.1](../../SPEC.md#201-platform-ac)):

- A fresh VM bootstrap completes twice without duplicate resources; a restart recovers.
- An agent cannot directly reach the internet, the host/LAN, the node admin API, metadata
  addresses, other workspaces, Argo CD, other credentials, or the Docker/containerd socket. Test
  IPv4/IPv6 where enabled, DNS, and UDP bypass paths.
- Allowed proxy domains work from `curl` and from a browser; a forbidden domain, IP literal,
  forbidden resolved IP, disallowed port, and redirect target are denied. Test revocation of an
  existing tunnel and proxy outage.
- Browser, build, and preview workloads cannot reach agent credentials or unintended service
  endpoints; a preview app has no default public egress.
- Admission rejects privileged, `hostPath`, `hostNetwork`, unsafe capabilities, unauthorized
  Service Accounts, namespace label downgrades, and forbidden images. Builder exceptions are
  isolated and tested.
- A node/containerd pull of an internal image works with valid trust and scoped credentials; a
  cross-workspace push is denied; build-to-deploy by digest succeeds.
- The worker cannot alter its own permissions or the static security rules; agents cannot modify
  ops Git or trigger a production sync.
- A failed security probe leaves the worker unavailable. Changing a dynamic ACL is not reverted by
  Argo CD; static drift is.
- VM off/on and a worker crash do not duplicate task execution. Hard kill and checkpoint work
  without an LLM ([SPEC §16.6](../../SPEC.md#166-checkpoint-and-emergency-save)).
- Upgrade, rollback, and restore are rehearsed; retention preserves referenced images.

## 14. Implementation roadmap

These phases refine [SPEC §21](../../SPEC.md#21-roadmap). P0–P2 are prerequisites for M1; P3–P5 run
alongside M1–M3; P6 lands with M5. The SPEC roadmap remains authoritative for product milestones.

| Phase | Deliverable                                   | Exit condition                                         |
| ----- | --------------------------------------------- | ------------------------------------------------------ |
| P0    | Lima/K3s bootstrap and version lock           | Reproducible VM; node/host firewall verified           |
| P1    | Helm foundation: admission, egress, registry  | Security gate passes without real credentials          |
| P2    | Argo CD + ops repository + approved promotion | Repeatable sync, drift recovery, no ownership conflict |
| P3    | Worker registration and workspace reconciler  | Idempotent namespace and Job lifecycle                 |
| P4    | Scoped egress/credentials and build/deploy    | Full restricted build-test cycle                       |
| P5    | Continuous probes, cleanup, recovery          | Failure tests pass                                     |
| P6    | Public installer and installation profiles    | An external user installs without a private repository |

For the MVP keep monitoring minimal; Prometheus/Grafana stay optional until there are resource
measurements. The initial Mac VM suggestion is 16 GiB RAM, 8 vCPU, and 150 GiB disk, subject to
actual CPU, disk, and K3s behaviour. **That is well below the 32 GB reference profile in
[SPEC §7](../../SPEC.md#7-deployment-topology-and-sizing)**, which the spec calls the smallest
configuration expected to meet the [§19.1](../../SPEC.md#191-non-functional-targets-mvp-goals)
target; treat 16 GiB as a compromise to be measured, not as a validated size. Set cluster-wide
quota and storage budgets from measurements. Argo CD may be installed from P1 if desired; do not
defer security for GitOps convenience.

## 15. Open decisions and limitations

- K3s/Lima/Argo CD versions and checksums must be pinned after compatibility tests; no example here
  has been deployed.
- Choose the proxy identity implementation, resolver, and host firewall rules, and verify K3s
  network enforcement on ARM64 ([SPEC §25](../../SPEC.md#25-open-decisions-and-adr-backlog)).
- Decide the private registry authentication implementation and node pull routing; validate the
  rootless BuildKit sandbox and browser isolation
  ([ADR-0009](../adr/0009-buildkit-sandbox-profile.md)).
- Decide the cloud deployment from actual server capacity, and design Control Plane backup and
  secret storage ([ADR-0004](../adr/0004-postgresql-storage.md),
  [ADR-0011](../adr/0011-stateless-services-and-grant-persistence.md)).
- Confirm the GitHub plan supports the required branch protection/rulesets; validate release
  workflow trust and third-party redistribution terms for agent images
  ([SPEC §24](../../SPEC.md#24-open-source-and-licensing)).
- Choose the final Kubernetes API group only after namespace/domain ownership is settled.
- Define final repository protection and operator responsibilities. `forge-fleet-ops` is
  recommended, not assumed to exist.
- Reconcile the two namespace names the spec uses for the registry: `platform` in
  [§6.1](../../SPEC.md#61-what-runs-where) and `platform-registry` in
  [§14.1](../../SPEC.md#141-internal-registry).
- Decide where the LLM Gateway process runs. [§6.3](../../SPEC.md#63-components) puts it on the cloud
  host, while the Worker's `Worker:Workspace:Gateway` peer and
  [charts/forgefleet-gateway](../../charts/forgefleet-gateway/README.md) assume an in-cluster install
  in `platform`. On the cloud host there is no `NetworkPolicy` and the chart's egress rules are
  unused; in the cluster they are what keeps a default-deny namespace from leaving the Gateway
  without DNS or a provider. Pick one before the [§6.2](../../SPEC.md#62-what-talks-to-what) diagram
  is drawn for an install ([ADR-0040](../adr/0040-the-llm-gateway-is-a-direct-attempt-peer.md),
  [§25](../../SPEC.md#25-open-decisions-and-adr-backlog)).

## 16. References

Official documentation consulted for GitOps and Kubernetes semantics:

- [Argo CD — Sync phases and waves](https://argo-cd.readthedocs.io/en/stable/user-guide/sync-waves/)
- [Argo CD — Automated sync](https://argo-cd.readthedocs.io/en/stable/user-guide/auto_sync/)
- [Argo CD — Sync options](https://argo-cd.readthedocs.io/en/latest/user-guide/sync-options/)
- [Argo CD — AppProjects](https://argo-cd.readthedocs.io/en/stable/user-guide/projects/)
- [Argo CD — Cluster bootstrapping](https://argo-cd.readthedocs.io/en/stable/operator-manual/cluster-bootstrapping/)
- [Kubernetes — Network Policies](https://kubernetes.io/docs/concepts/services-networking/network-policies/)
- [Kubernetes — RBAC good practices](https://kubernetes.io/docs/concepts/security/rbac-good-practices/)
- [Kubernetes — Pod Security Standards enforcement](https://kubernetes.io/docs/tasks/configure-pod-container/enforce-standards-namespace-labels/)
- [K3s — Hardening guide](https://docs.k3s.io/security/hardening-guide)
- [K3s — Private registry configuration](https://docs.k3s.io/installation/private-registry)
- [BuildKit](https://github.com/moby/buildkit)
- [CNCF Distribution](https://distribution.github.io/distribution/)

Additional component links are implementation references, not evidence of a completed integration
test.
