# Local macOS / Lima / K3s infrastructure

|              |                                                                                                                                                                                                                                                                                           |
| ------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**   | Installation instructions, v0.3 — the VM checks in §12 were run once, and the Docker Desktop install in §10.1 installs and runs the Worker and an attempt Job                                                                                                                                                                              |
| **Platform** | MacBook M3, 36 GiB RAM, Apple Silicon; Linux ARM64                                                                                                                                                                                                                                        |
| **Checked**  | 2026-12-01 on a MacBook Pro M3 (36 GiB), Lima 2.3.0, K3s v1.37.2+k3s1. ARM64 only; AMD64 and egress/registry/build checks remain unverified                                                                                                                                               |
| **Spec**     | [§7 Topology](../../SPEC.md#7-deployment-topology-and-sizing) · [§17 Security](../../SPEC.md#17-security-and-managed-egress) · [§20.1 AC](../../SPEC.md#201-platform-ac)                                                                                                                  |
| **Related**  | [Infrastructure management and GitOps](../architecture/infrastructure-management.md) · [SPEC §18 egress profiles](../../SPEC.md#18-egress-profiles-and-credentials) · [ADR-0009 BuildKit profile](../adr/0009-buildkit-sandbox-profile.md) · [ADR-0002 sandbox runtime](../adr/README.md) |

This guide creates the local execution cluster used by the Forge Fleet Worker. Its place in the
whole installation is described in
[infrastructure management §2](../architecture/infrastructure-management.md#2-architecture-and-trust-boundaries).

## 1. Goal and architectural decision

The local Kubernetes cluster must be reproducible from configuration in Git, with no manual Linux
install and no Docker Desktop. Lima manages the VM through the Apple Virtualization Framework
(`vz`), Ubuntu Server provides Linux, and K3s provides Kubernetes and containerd. The cloud Forge
Fleet Control Plane stays independent of the local Kubernetes control plane
([SPEC §6](../../SPEC.md#6-system-context)).

```mermaid
flowchart TD
    CP[Cloud Forge Fleet Control Plane]
    subgraph Mac[MacBook M3 / macOS]
        subgraph VM[Lima / VZ / Ubuntu ARM64]
            subgraph K3s[K3s / containerd]
                W[Forge Fleet Worker Controller]
                A[Agent Pods]
                B[BuildKit Jobs]
                R[Internal OCI Registry]
                E[Egress Proxy]
                T[Test workloads / Playwright]
                W --> A
                W --> B
                W --> T
                B --> R
                A --> E
            end
        end
    end
    W -->|Outbound HTTPS / mTLS| CP
```

The VM may be powered off; the task queue and control-plane state live in the cloud. The Worker
Controller receives tasks over an outbound connection. Public access to the Kubernetes API is not
required.

### Tool choice

| Tool          | Use                                                          |
| ------------- | ------------------------------------------------------------ |
| Lima          | Primary: declarative VM, CLI, VZ                             |
| UTM           | Alternative when a GUI is needed                             |
| Multipass     | Alternative Ubuntu VM automation                             |
| Minikube/Kind | Quick Kubernetes experiments; not the primary execution pool |

## 2. VM resources

| Resource     | Initial configuration                                |
| ------------ | ---------------------------------------------------- |
| Architecture | aarch64 / linux/arm64                                |
| CPU          | 8 vCPU (check the Mac's physical/logical core count) |
| RAM          | 16 GiB, leaving about 20 GiB for macOS               |
| Disk         | 150 GiB virtual capacity, if the SSD has room        |
| OS           | Ubuntu Server 24.04 LTS ARM64                        |
| Kubernetes   | K3s single node                                      |

Inference runs in the cloud. The main VM load is builds, test applications, databases, and
browsers. Under memory pressure, reduce the number of parallel tasks or the VM size. The virtual
disk does not replace monitoring real free space on macOS.

**Sizing caveat.** [SPEC §7](../../SPEC.md#7-deployment-topology-and-sizing) calls 32 GB RAM, 8
vCPU, and 100 GB disk the smallest configuration expected to meet the
[§19.1](../../SPEC.md#191-non-functional-targets-mvp-goals) target of two concurrent Dev attempts
plus one PM/QA attempt. The 16 GiB above is a compromise that reserves macOS headroom on a 36 GiB
machine; it is not validated against that target. Measure before relying on it.

## 3. Repository structure

```text
forge-fleet/
├── infrastructure/
│   └── local/
│       └── lima.yaml
├── charts/
├── deploy/
│   ├── crds/
│   └── policies/
├── docs/
│   └── guides/
│       └── local-macos-k3s.md
└── Makefile
```

Lima is the means of installing local infrastructure, not a dependency of Forge Fleet's business
logic. The Helm charts must also work in existing Kubernetes clusters
([SPEC §22](../../SPEC.md#22-repository-layout-and-engineering-approach)). None of these paths
exist in the repository yet; [AGENTS.md](../../AGENTS.md) records deployment as **none**.

## 4. Prerequisites

```bash
uname -m                 # expect arm64
sw_vers
sysctl -n hw.logicalcpu
df -h "$HOME"
brew install lima kubectl helm
limactl --version
```

Homebrew and a current supported macOS are assumed. Do not run agents with real credentials before
[§9](#9-security-gate--required-before-running-agents) passes.

## 5. Quick smoke test (not a working sandbox)

```bash
limactl start --name=forgefleet-smoke --vm-type=vz \
  --cpus=4 --memory=8 --disk=50 --mount-none template:k3s
limactl shell forgefleet-smoke sudo k3s kubectl get nodes
limactl stop forgefleet-smoke
limactl delete forgefleet-smoke
```

The ready-made template exists only to check compatibility. It may include developer conveniences
that an isolated environment does not want. Use the YAML below for the real VM.

## 6. Declarative Lima configuration

The file is [infrastructure/local/lima.yaml](../../infrastructure/local/lima.yaml); its content is below for reference.

```yaml
vmType: vz
arch: aarch64
cpus: 8
memory: "16GiB"
disk: "150GiB"

images:
  - location: "https://cloud-images.ubuntu.com/releases/24.04/release/ubuntu-24.04-server-cloudimg-arm64.img"
    arch: aarch64

mounts: []
containerd:
  system: false
  user: false

ssh:
  loadDotSSHPubKeys: false
  forwardAgent: false

portForwards:
  - guestIP: "0.0.0.0"
    guestIPMustBeZero: false
    proto: any
    ignore: true

provision:
  - mode: system
    script: |
      #!/bin/bash
      set -euo pipefail
      apt-get update
      apt-get install -y curl ca-certificates jq
      install -d -m 0755 /etc/rancher/k3s
      cat > /etc/rancher/k3s/config.yaml <<'CONFIG'
      write-kubeconfig-mode: "0600"
      disable:
        - traefik
        - servicelb
      secrets-encryption: true
      CONFIG
      if ! command -v k3s >/dev/null 2>&1; then
        installer=$(mktemp)
        trap 'rm -f "$installer"' EXIT
        curl --fail --silent --show-error --location https://get.k3s.io -o "$installer"
        INSTALL_K3S_CHANNEL=stable sh "$installer"
      fi
      systemctl enable --now k3s
```

**Rationale.** No host mounts, no SSH agent forwarding, and no automatic application port
forwarding: `guestIPMustBeZero: false` matters because since Lima v2.0 the default is `true` when
`guestIP` is `0.0.0.0`, and the catch-all rule would then miss ports bound to `127.0.0.1` or `::1`
and still forward them. containerd is installed by K3s itself. Traefik and ServiceLB are disabled so
no unnecessary external endpoints appear. The built-in local-path provisioner and the NetworkPolicy
controller stay enabled — the latter is what makes [§9.2](#92-kubernetes-isolation) enforceable.
SSH for managing Lima remains available.

The bootstrap above uses a mutable Ubuntu image URL and the K3s `stable` channel. For a reproducible
release, pin a verified image SHA-256 (`digest: "sha256:..."` under `images`) and an exact K3s
version (`INSTALL_K3S_VERSION` instead of `INSTALL_K3S_CHANNEL`), and verify the installer and
release artifacts. Do not invent checksums or versions. Lima's alternative `plain: true` turns off
extra conveniences including the guest agent; this guide chooses an explicit parameter set instead,
to keep standard VM management.

### Creating the VM

```bash
limactl start --name=forgefleet infrastructure/local/lima.yaml
limactl shell forgefleet sudo k3s kubectl wait \
  --for=condition=Ready node --all --timeout=180s
limactl shell forgefleet sudo k3s kubectl get pods -A
```

To start an existing instance again: `limactl start forgefleet`. Changing the YAML in Git does not
apply automatically to an existing VM; use `limactl edit` or a controlled recreate after a backup.

## 7. Makefile

The targets live in the repository root [Makefile](../../Makefile), which is the single source of
truth; it is not reproduced here, because a copy in a document drifts from the real file the first
time either changes. `VM_NAME` (default `forgefleet`), `VM_CONFIG`, and `LOCAL_PORT` are overridable
on the command line.

```bash
make vm-create     # create the VM from infrastructure/local/lima.yaml
make k8s-ready     # wait for the node to be Ready
make doctor        # resources, K3s service state, node status
make kubeconfig    # host kubectl context + tunnel (see §8)
make vm-stop       # stop the VM
make vm-start      # start it again
```

`make vm-delete CONFIRM=yes` is destructive: it deletes the VM and its local data. Stop tasks, save
results, and take a backup first.
[Infrastructure management §4](../architecture/infrastructure-management.md#4-bootstrap-who-runs-what-and-when)
adds the bootstrap-level targets that are not part of this guide.

## 8. Cluster management

By default the Kubernetes API is used inside the VM:

```bash
limactl shell forgefleet sudo k3s kubectl get namespaces
limactl shell forgefleet sudo k3s kubectl get nodes -o wide
limactl shell forgefleet sudo journalctl -u k3s -n 100 --no-pager
```

### Host kubectl and UI tools

The VM publishes no ports on purpose (§6), so a host `kubectl` reaches the API through an SSH
local-forward. Two targets do this without any per-command environment variable:

```bash
make kubeconfig   # install the `forgefleet` context and open the tunnel it needs
make tunnel       # re-open only the tunnel, after a VM restart
```

`make kubeconfig` writes `~/.kube/forgefleet.yaml` and merges a `forgefleet` context into
`~/.kube/config`, so a bare `kubectl` targets the VM while other contexts (microk8s, etc.) are
preserved:

```bash
kubectl get pods -A
make kubectl ARGS='get nodes -o wide'   # against the VM whatever context is active
make context                            # which context is selected
```

The forward is `127.0.0.1:16443 → guest 6443`. It listens on loopback only, and the guest API
certificate already lists `127.0.0.1`, so TLS is verified — never pass
`--insecure-skip-tls-verify`.

**After `make vm-stop` and `make vm-start`, run `make tunnel`.** The SSH port changes on restart, so
the old forward is dead; `kubectl` then fails with `connection refused` until the forward is
re-opened. `make kubeconfig` also works and rewrites the same files.

A terminal or desktop UI (`k9s`, `Headlamp`) uses the same kubeconfig and adds no new port. Do not
install Rancher Desktop or a Rancher server: the former replaces the Lima instance this guide
manages, and the latter needs an ingress and a ServiceLB this VM deliberately does not run.

The kubeconfig carries the cluster-admin client certificate. Keep it at mode `0600` outside Git,
prefer limited credentials for daily work, and never copy it into an agent workspace.

## 9. Security gate — required before running agents

**A created VM is not yet a secured environment.** VZ/NAT does not stop the guest from reaching
macOS, the LAN, or the public internet. A namespace is not a VM-level security boundary
([SPEC §8](../../SPEC.md#8-trust-boundaries)).

### 9.1 External isolation

- Configure a firewall outside the untrusted guest runtime (on the host or on a dedicated network
  gateway) that blocks the VM from the LAN, host services, link-local, and metadata endpoints.
  Account for IPv4, IPv6, the host gateway address, and Lima's actual network model.
- Allow only the bootstrap/management egress you need, then apply strict operating policy. Do not
  treat the generic macOS firewall as sufficient without tests.
- Do not attach shared folders, an SSH agent, personal Git credentials, or a Docker socket.
- Do not publish the Kubernetes API, registry, or workspace endpoints to the internet.

#### Node workload egress allowlist

The host-side firewall above is still an open decision, but the VM closes egress **inside the node**
as well, which is the layer SPEC §9.1 calls the baseline node firewall. It matters because
Kubernetes NetworkPolicy is per-namespace and asynchronous: a namespace created before its policy
objects exist has no enforcement at all. The node ruleset denies workload egress regardless of
namespace state, so a fresh workspace is closed the moment a pod starts.

**A fresh VM is already closed.** The provisioner writes the ruleset and its unit, loads the table,
and enables the unit before K3s starts, so `make vm-create` produces a node that denies workload
egress with no manual step. `make egress` re-applies it after an edit; `make egress-check` proves it
discriminates.

```bash
make egress        # re-install the ruleset and restart the unit
make egress-check  # prove it discriminates (see below)
```

The readable source is [infrastructure/local/forge-egress.nft](../../infrastructure/local/forge-egress.nft).
Lima's provisioner cannot read a host path (`file:` is URL-only), so the same ruleset is inlined into
[lima.yaml](../../infrastructure/local/lima.yaml) for first boot. `make lima-egress-check` fails if
the two ever differ, which is what keeps a firewall from silently diverging from its documented
policy. It polices only traffic sourced from the flannel pod CIDR, so node
image pulls and the node's own resolver keep working. Allowed: return traffic, pod-to-pod,
pod-to-Service, cluster DNS, and the node address. Everything else is dropped and logged at a
bounded rate.

Two details are easy to get wrong and were both hit while building this:

- **Hook priority.** The chain runs at `priority filter - 10`. At `filter` or later, kube-router
  accepts the packet first and the chain never sees it. A chain that ran later and ended in
  `accept` would also bypass NetworkPolicy, which is why this one runs before and returns only the
  narrow allowances above.
- **Testing with `nc` lies.** Busybox `nc -z` reports success on a dropped SYN, and `wget` against
  `https://<ip>` fails fast on TLS before the SYN is sent. `make egress-check` uses plain-HTTP
  `wget` and asserts both the denied and the allowed cases.

`forge-egress.service` reloads the table after K3s on every boot, so a rebuilt or restarted VM
starts closed. It is a separate unit from `nftables.service` because that service loads
`/etc/nftables.conf`, whose `flush ruleset` would delete kube-router's tables.

This closes workload egress to the internet and the LAN. It does **not** yet route allowed
destinations through a proxy — that is the P1 egress proxy, and until it exists there is no way to
reach a permitted external host from a workload.

Whether an agent may run its own containers — the Testcontainers case — and why the answer is a
separate sandbox rather than more privilege for the Pod, is recorded in
[agent container runtimes](../security/agent-container-runtime.md). It also lists what this VM still
does not provide (the host firewall, an `ip6` ruleset).

### 9.2 Kubernetes isolation

For each workspace namespace the controller creates default-deny ingress/egress, a ResourceQuota, a
LimitRange, and Pod Security Admission labels. Example, **for ordinary agent workloads only**:

```yaml
apiVersion: v1
kind: Namespace
metadata:
  name: forgefleet-sandbox-test
  labels:
    pod-security.kubernetes.io/enforce: restricted
    pod-security.kubernetes.io/audit: restricted
    pod-security.kubernetes.io/warn: restricted
---
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: default-deny
  namespace: forgefleet-sandbox-test
spec:
  podSelector: {}
  policyTypes:
    - Ingress
    - Egress
```

Then add narrow allow policies for the Workspace API, the LLM Gateway, the egress proxy, the
required DNS, and the current workspace's services. Every agent Pod must run with
`automountServiceAccountToken: false`, non-root, `allowPrivilegeEscalation: false`,
`capabilities.drop: [ALL]`, and `seccompProfile.type: RuntimeDefault`, and without privileged,
`hostPath`, `hostNetwork`, `hostPID`, or a runtime socket
([SPEC §17 SEC-02](../../SPEC.md#17-security-and-managed-egress)).

BuildKit and Chromium may need special security profiles. Do not weaken the shared namespace to
privileged for compatibility: create a separate controlled execution profile/namespace with minimal
exceptions, test the risks, and restrict its network. A separate VM for the builder is an option.
Never give agents the right to change policy or create arbitrary PodSpecs.

### 9.3 Egress

NetworkPolicy limits network endpoints, not URL/domain allowlists. Forge Fleet needs an egress proxy
(for example Squid) with default deny, destination checks, and managed profiles
([SPEC §18](../../SPEC.md#18-egress-profiles-and-credentials),
[egress profiles](../egress-profiles.md)). An agent must not bypass the proxy
through direct connections, DNS tunnels, or node-local services. `HTTP_PROXY` / `HTTPS_PROXY` are
convenience, not a security boundary. Registry pulls are performed by containerd on the node and
therefore need a separate policy.

The proxy chart exists: [charts/forgefleet-egress](../../charts/forgefleet-egress/README.md)
installs a deny-by-default Squid into `platform` with the allow rules for its own pod. Render and
check it without a cluster:

```bash
make egress-chart-check
```

It proves the rendered properties (non-root, read-only root, limits, no automounted token, no host
network) and boots the rendered base config to show it denies an approved-looking `CONNECT` with no
compiled ACL. It serves **one** designated policy and has no per-workload identity; do not wire an
agent's `HTTP_PROXY` to it and expect approved domains to work until the compiled-policy reconciler
exists. The checklist item below is therefore still unmet.

### 9.4 Acceptance tests

- [ ] From the Mac, the VM has no home-directory mounts and no SSH agent forwarding.
- [ ] `limactl list` and `kubectl get nodes` show a healthy ARM64 VM/cluster.
- [ ] A restricted test Pod without network permissions cannot reach an external address by IP,
      by DNS name, over IPv6 (if available), the Kubernetes API, the node address, or macOS/LAN
      services.
- [ ] A test run inside the VM separately confirms the external firewall blocks forbidden LAN/host
      endpoints.
- [ ] An allowed site works through the proxy; a forbidden site and a direct connection do not;
      redirects and DNS are checked.
- [ ] A privileged Pod and a `hostPath` Pod are rejected by admission policy in the agent
      namespace.
- [ ] An agent cannot read Kubernetes Secrets or change a NetworkPolicy.
- [ ] Other workspaces are unreachable; an allowed local test service is reachable.
- [ ] Quota and deadline bound resources and execution time.
- [ ] Registry push/pull, BuildKit, and browser isolation are checked on ARM64.

Run the checks against controlled test endpoints with known reachability; a random timeout by
itself does not prove a policy is in force. Until the security gate passes, use only trusted test
workloads without real secrets.

## 10. Next Forge Fleet installation stages

These map onto the phases in [infrastructure management §14](../architecture/infrastructure-management.md#14-implementation-roadmap)
and [SPEC §21](../../SPEC.md#21-roadmap).

1. Worker Controller and the secured outbound connection to the cloud Control Plane.
2. Workspace API, RBAC, quota, and lifecycle controllers.
3. Egress proxy and managed access profiles.
4. Internal OCI registry with TLS, a PVC, and scoped push/pull credentials. The address must
   resolve from both Pods and nodes; configure `/etc/rancher/k3s/registries.yaml` if needed.
5. An isolated BuildKit, then Agent Supervisor and Copilot CLI images.
6. Playwright browser and test environments.
7. An end-to-end acceptance test of the full build–deploy–test–cleanup cycle.

Helm charts, CRDs, proxy configuration, the firewall, and the registry are not implemented by this
guide. They are later repository artifacts.


## 10.1 Installing the platform on Docker Desktop Kubernetes

The first install target is Docker Desktop's built-in Kubernetes on the same Mac, because it is one toggle away and it
is where the vertical slice was first driven end to end (#76). The Lima VM above stays the reproducible target; nothing
in the charts is specific to either.

**What runs where.** Only the cluster-side half goes into Kubernetes. The trusted cloud half —
PostgreSQL, the Control Plane with the console, and the LLM Gateway — stays on the host under `make dev-stack`, because
it is the trust domain the cluster calls out to, not a workload inside it (SPEC §6.2, §13).

| Component | Where | How |
| --- | --- | --- |
| PostgreSQL, Control Plane + console, LLM Gateway | host | `make dev-stack` |
| Platform foundation (namespaces, Pod Security, quota, default-deny) | cluster | `charts/forgefleet` |
| Worker + its ServiceAccount and RBAC | cluster | `charts/forgefleet-worker` |
| Agent Job, one per attempt | cluster | created by the Worker from a fixed template |
| Egress proxy | cluster when its image runs | `charts/forgefleet-egress`, `INSTALL_EGRESS=true` |

```bash
make dev-stack                 # the host half: database, Control Plane, Gateway, console
# a Worker in a pod reaches the host through the gateway, so the stack must listen beyond loopback:
make dev-stack-down && STACK_BIND=0.0.0.0 make dev-stack

make install                   # the cluster half
make install-status
make uninstall                 # keeps the database and .dev/k8s
```

A fresh Worker token is minted into `.dev/k8s/worker-token` by the Control Plane's own `token` verb, and the Worker
reads it from a projected Secret file — never an environment variable (SPEC §17 SEC-06). The install resolves two
addresses it must not guess: the host gateway (`host.docker.internal`, the SPEC §6.2 exception the Worker's NetworkPolicy
names as an `ipBlock`) and the API server's **node** address and port, because kube-proxy DNATs the `kubernetes` Service
before NetworkPolicy matches, so a rule on the ClusterIP admits nothing.

Starting an agent needs an image and, today, a credential the Worker does not inject:

```bash
AGENT_IMAGE=ghcr.io/forge-fleet/forge-fleet/agent-pi-dotnet@sha256:6a51b1… make install
```

The Job is created with no `env` at all, so the image's own entrypoint fails closed with
`PI_API_KEY is required` until the attempt-credential hand-over exists. That is the intended shape: the Worker is not a
second place a provider key is stored.

**Known limitation.** The pinned Squid build is OOM-killed by this node's cgroup accounting (its address space grows to
~595 GB under the kubelet limit, measured on 7.2 and 6.6, Debian and Alpine). `make install` therefore skips the egress
proxy unless `INSTALL_EGRESS=true`; on a cluster where it starts, the flag installs it. Until then an attempt namespace
has no permitted route out, which is closed rather than open — the safe direction — but it means no attempt can reach a
provider.

## 11. Operations and recovery

- Before powering the Mac off, drain the worker, finalize or save active tasks, then
  `make vm-stop`.
- After startup the worker reconciles with the cloud; lost leases and attempts must not lead to
  duplicated operations ([SPEC §11.3](../../SPEC.md#113-leases-and-fencing)).
- To keep working with the lid open you can use `caffeinate -i` on macOS; it does not guarantee
  operation with the lid closed, on power loss, or across a reboot. Starting the VM
  automatically is a separate task (launchd or a user-login policy).
- Keep configuration in Git and secrets outside it. Back up the K3s datastore, server token, PVCs,
  registry, and worker state. On single-node K3s with SQLite, take a consistent copy of the
  datastore and token; for embedded etcd use its snapshot mechanism. Verify a restore, not only the
  creation of a backup ([SPEC §19](../../SPEC.md#19-reliability-data-and-operations)).
- Test Lima, Ubuntu, and K3s updates on a scratch VM. Pin versions, keep a changelog, and back up
  before changes.
- Do not treat the local registry as long-term storage for release images; publish release
  artifacts separately when needed.

## 12. Results observed when the guide was run

The VM was created from `infrastructure/local/lima.yaml` with `make vm-create` on a 14-core MacBook
Pro M3 with 36 GiB RAM. What was confirmed on that run, and what was not:

| Check (from §9.4)                                   | Result                                                                                        |
| --------------------------------------------------- | --------------------------------------------------------------------------------------------- |
| RAM is 16 GiB, CPU 8, disk 150 GiB                  | Confirmed via `limactl list --json` and `free -h` / `df -h`                                   |
| No host mounts, no SSH agent forwarding             | Confirmed; `limactl start` reported "TCP and UDP port forwarding is disabled"                 |
| No application or Kubernetes API port on the host   | Confirmed; nothing listening on 6443/6444/10010                                               |
| K3s node Ready on ARM64                             | Confirmed; `v1.37.2+k3s1`, Ubuntu 24.04.5, containerd 2.3.7                                   |
| `traefik` and `servicelb` disabled                  | Confirmed; no such pods in `kube-system`                                                      |
| Secrets encryption at rest                          | Confirmed; `k3s secrets-encrypt status` reports Enabled                                       |
| Privileged and `hostPath` Pods rejected             | Confirmed; PodSecurity `restricted` refused both in a labelled namespace                      |
| Default-deny egress works (K3s NetworkPolicy)       | Confirmed; a pod under a default-deny policy could not reach `1.1.1.1`                        |
| Workload egress closed by the node allowlist        | Confirmed; `make egress-check` fails with the policy removed and passes with it               |
| Allowlist survives VM restart                       | Confirmed; `forge-egress.service` reloads it and the check passes after stop/start            |
| Host-side firewall blocks host/LAN/metadata         | **Not done.** Host firewall is still an open decision; the node ruleset covers workloads only |
| Egress proxy, registry, BuildKit, browser isolation | **Not run.** None of these are deployed; §10 lists them as later stages.                      |

Workload egress is now closed at the node (§9.1), which is the check that previously failed. What
remains of the "agents must not run yet" warning is the host firewall and the egress proxy: a
workload can reach nothing external, including destinations a profile would eventually allow.

## 13. Infrastructure milestone exit criterion

A new developer can start from a clean checkout, create an ARM64 VM, get a Ready node, confirm the
absence of host mounts, pass the network and admission tests, and stop and start the VM without
losing the expected state. Only after that does the execution pool accept untrusted coding agents
with temporary credentials. This is the local half of
[AC-10 Install](../../SPEC.md#201-platform-ac).

## 14. Official sources

- [Lima configuration](https://lima-vm.io/docs/config/)
- [Lima templates](https://lima-vm.io/docs/templates/)
- [Lima start](https://lima-vm.io/docs/reference/limactl_start/)
- [Lima port forwarding](https://lima-vm.io/docs/config/port/)
- [Lima filesystem mounts](https://lima-vm.io/docs/config/mount/)
- [Lima plain mode](https://lima-vm.io/docs/config/plain/)
- [K3s server configuration](https://docs.k3s.io/cli/server)
- [K3s networking](https://docs.k3s.io/networking/networking-services)
- [K3s secrets encryption](https://docs.k3s.io/security/secrets-encryption)
- [K3s private registry](https://docs.k3s.io/installation/private-registry)
- [Kubernetes NetworkPolicy](https://kubernetes.io/docs/concepts/services-networking/network-policies/)
- [Kubernetes Pod Security Standards](https://kubernetes.io/docs/concepts/security/pod-security-standards/)

**Open decisions:** exact versions and checksums, the host firewall, resource tuning, the BuildKit
security context, registry storage, and automatic start when the Mac powers on. This configuration
is a baseline, not a certified sandbox.
