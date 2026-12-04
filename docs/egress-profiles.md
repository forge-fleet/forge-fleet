# Egress profiles

|             |                                                                                                                                                                                                                                                                       |
| ----------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**  | Proposed specification, v0.1 — model implemented in `Contracts`; proxy chart exists with an asserted deny-by-default base, no per-workload identity or cluster deployment                                                                                             |
| **Spec**    | [§17 Security](../SPEC.md#17-security-and-managed-egress) · [§18 Egress profiles](../SPEC.md#18-egress-profiles-and-credentials) · [§13.1 CLI](../SPEC.md#131-cli-contract) · [SEC-03, SEC-04](../SPEC.md#17-security-and-managed-egress)                             |
| **Related** | [Infrastructure management](architecture/infrastructure-management.md) · [Local macOS/K3s guide](guides/local-macos-k3s.md) · [Threat model](security/threat-model.md) · [ADR-0013](adr/0013-argocd-gitops.md)                                                        |
| **Code**    | [src/ForgeFleet.Contracts/Egress](../src/ForgeFleet.Contracts/Egress) · [charts/forgefleet-egress](../charts/forgefleet-egress/README.md) · [deploy/egress-profiles](../deploy/egress-profiles) · [deploy/crds/egressprofile.yaml](../deploy/crds/egressprofile.yaml) |

**Scope:** Kubernetes execution environments, outbound network access, domain catalogs, temporary access approvals, and policy enforcement.

**Validate the catalogue with `make catalog-check`** — it installs the CRD and server-side dry-runs
every profile, so a typo in a domain or field fails before it reaches a cluster.

**What exists today.** The profile model, inheritance resolution, domain matching, and the Squid
ACL compiler are implemented in [Contracts](../src/ForgeFleet.Contracts/Egress) and unit-tested; the
starter catalogue is the YAML under [deploy/egress-profiles](../deploy/egress-profiles) and validates
against [the CRD](../deploy/crds/egressprofile.yaml). The enforcing proxy exists as a chart,
[charts/forgefleet-egress](../charts/forgefleet-egress/README.md): a deny-by-default Squid that
loads a compiled ACL and whose rendered security properties and fail-closed base policy are asserted
by `make egress-chart-check`. **Nothing deploys it to a cluster yet, and it serves one designated
policy rather than one per workload** — per-workload identity and the reconciler that would apply
them are [still design](#93-reconciliation). The node-level allowlist in the
[guide](guides/local-macos-k3s.md#91-external-isolation) still denies all workload egress, so no
agent has working egress today; the chart is the piece that will admit the allowed destinations.

## 1. Purpose

ForgeFleet provides autonomous coding agents with isolated development environments. Agents can execute arbitrary commands using tools such as Copilot CLI, Git, GitHub CLI, curl, language runtimes, package managers, and browsers.

An agent must be able to access the resources required to complete its task without receiving unrestricted internet access. Egress restrictions must be enforced outside the agent process and must apply regardless of the tool, protocol implementation, or environment variables used by the agent.

The objectives are to:

- Allow only explicitly approved external destinations.
- Separate source control, documentation, package downloads, container registries, and research access.
- Assign reusable, composable profiles to individual workloads.
- Support administrator-approved temporary access during an active run.
- Prevent direct access to LLM providers, infrastructure credentials, private networks, and other workspaces.
- Record policy decisions and provide actionable feedback for denied requests.
- Fail closed when policy enforcement cannot be verified.

A permitted destination is not necessarily a trusted content source. Public repositories, documentation, package registries, and community sites may contain malicious content, compromised dependencies, or prompt injections. Egress controls reduce exposure but do not replace sandboxing, scoped credentials, or supply-chain controls.

## 2. Enforcement Architecture

The reference implementation uses Kubernetes NetworkPolicy, an explicitly configured forward proxy (Squid), restricted DNS resolution, and infrastructure-level firewall rules. A compatible alternative implementation may use a different proxy or CNI provided it meets the same acceptance criteria.

```mermaid
flowchart LR
    A[Agent Pod] --> P[Egress Proxy]
    B[Builder Pod] --> P
    C[Research Browser] --> P
    P --> D[Approved external domains]
    A --> G[LLM Gateway]
    A --> W[Workspace API]
    A --> T[Test application]
    E[Test Browser] --> T
    CP[Control Plane] --> R[Policy Reconciler]
    R --> P
    R --> N[Workspace NetworkPolicies]
    A -. Direct internet denied .-> X[Unapproved destinations]
```

### 2.1 Network layers

| Layer                      | Responsibility                                                                                                    |
| -------------------------- | ----------------------------------------------------------------------------------------------------------------- |
| Pod security and admission | Prevent privileged workloads, host networking, unsafe host mounts, and unauthorized identities.                   |
| Kubernetes NetworkPolicy   | Deny direct ingress and egress by default; permit only explicitly selected internal destinations and the proxy.   |
| Egress proxy               | Authenticate workload identity, enforce domain and port rules, and record decisions.                              |
| DNS enforcement            | Restrict agent DNS to required internal names; resolve external proxy destinations through a controlled resolver. |
| VM or external firewall    | Protect host services, private networks, metadata endpoints, and node-level paths not covered by Pod policies.    |
| Application gateways       | Enforce operation-specific restrictions for LLM, GitHub, packages, and other sensitive services where required.   |

Proxy settings such as `HTTP_PROXY`, `HTTPS_PROXY`, `http_proxy`, `https_proxy`, and `NO_PROXY` are convenience settings, not security controls. Removing them must not permit a direct connection. Browser proxy settings and tool-specific configuration must be supplied where needed.

The reference policy permits external HTTPS on TCP port 443 only. HTTP, other ports, raw TCP/UDP, SSH, QUIC, and external DNS are denied unless explicitly supported and approved by a separate policy. Internal application traffic may use explicitly permitted non-HTTPS ports.

Standard NetworkPolicy is not a domain firewall and has implementation-specific limitations around node-local traffic and address translation. The selected K3s networking implementation and VM firewall must be tested together. Container image pulls by kubelet/containerd occur outside Pod egress enforcement and require a separate node-level policy.

### 2.2 HTTPS limitations

An explicit CONNECT proxy normally observes the requested authority (hostname and port), not the encrypted HTTP path, method, headers, or body. An approved CONNECT hostname is not by itself proof that all application traffic within the tunnel is intended for that hostname. Shared hosting, domain fronting, and arbitrary tunneling require additional controls.

The MVP uses destination-level filtering without mandatory TLS interception. It must not claim URL-path filtering, read-only HTTPS access, or complete data-loss prevention. Where strict origin or operation enforcement is required, use an application-aware gateway or an appropriately validated TLS inspection design. TLS inspection requires a separate compatibility, privacy, and security assessment.

The proxy must normalize hostnames, reject IP literals and unsupported authorities, validate resolved destination addresses against global restrictions, and prevent DNS rebinding from reaching prohibited addresses. For ordinary HTTP, if enabled in a future profile, the request target and Host header must be validated consistently.

## 3. Policy Model

Profiles are reusable named sets of external destination rules. They can be combined with other profiles and assigned to a specific workload and run. The effective policy is not a shared, unrestricted allowlist.

### 3.1 Evaluation order

1. Apply infrastructure-level non-overridable restrictions.
2. Check installation-level mandatory deny rules.
3. Check workload identity, workspace ownership, policy revision, and lease validity.
4. Expand administrator-assigned profiles and their inheritance graph.
5. Add valid, scoped temporary grants approved by an authorized administrator.
6. Apply workload-specific deny rules.
7. Allow only destinations and ports matching the resulting policy; deny everything else.

Explicit denies always take precedence over allows. Temporary grants cannot override global restrictions. Profile inheritance must reject cycles and unknown references. An empty effective allowlist means no external internet access.

Rules must use canonical DNS names. Exact matches are the default; an explicitly declared `*.example.com` matches subdomains only, not the apex, and must have label-boundary semantics. Wildcards require additional review and must not be used for broad shared hosting or public suffixes. Normalize case, trailing dots, and internationalized names before matching. Profiles must not contain arbitrary proxy ACL fragments, URLs, credentials, or shell expressions.

### 3.2 Proposed profile contract

```yaml
apiVersion: forgefleet.io/v1alpha1
kind: EgressProfile
metadata:
  name: dotnet-developer
spec:
  inherits:
    - github
    - docs-common
    - docs-dotnet
    - packages-nuget
  allowedDomains:
    - docs.automapper.org
    - www.npgsql.org
  deniedDomains: []
  allowedPorts: [443]
  defaultAction: Deny
  audit:
    logAllowed: true
    logDenied: true
```

This is a proposed ForgeFleet API/CRD, not a built-in Kubernetes resource. The API group is illustrative and should be finalized before a public release. Global private-network restrictions and mandatory denials are enforced separately and cannot be disabled through this object.

Ports in an inherited profile cannot widen installation-level permitted ports. If future profiles require destination-specific ports, represent them as explicit `(hostname, protocol, port)` rules rather than merging independent lists of ports and domains.

## 4. Starter Profile Catalog

The lists below are **candidate allowlists**, not a certified or exhaustive set of vendor firewall endpoints. They require validation using the actual pinned agent images, package managers, registries, and network implementation. Domains may change or redirect to additional endpoints over time.

Only assign a profile when its capability is required. Optional endpoints are not enabled merely because they appear in this catalog. A missing endpoint should produce a denied event and a reviewable access request, never an automatic wildcard expansion.

### 4.1 Source control

| Profile  | Default approved candidates    | Optional / conditional candidates                                                                                           |
| -------- | ------------------------------ | --------------------------------------------------------------------------------------------------------------------------- |
| `github` | `github.com`, `api.github.com` | `raw.githubusercontent.com`, `codeload.github.com`, `objects.githubusercontent.com`, `release-assets.githubusercontent.com` |

`github.com` and `api.github.com` support the ordinary HTTPS Git and GitHub CLI workflow. Enable raw content, repository archives, or release downloads only where the workflow needs them. Git LFS and other additional features require separate compatibility testing.

Do not automatically allow `*.githubusercontent.com`, `*.github.io`, all GitHub subdomains, or SSH access. GitHub permissions must use scoped, short-lived credentials restricted to the assigned repositories and necessary operations. Domain filtering alone does not restrict GitHub repository paths, anonymous public access, or content upload.

### 4.2 General documentation

| Profile               | Candidate domains                                                                                                                                                                                                                  |
| --------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `docs-common`         | `docs.github.com`, `git-scm.com`, `www.gnu.org`, `man7.org`, `www.rfc-editor.org`                                                                                                                                                  |
| `docs-testing`        | `playwright.dev`, `docs.pytest.org`, `junit.org`, `xunit.net`, `docs.cypress.io`                                                                                                                                                   |
| `docs-infrastructure` | `kubernetes.io`, `docs.k3s.io`, `docs.docker.com`, `helm.sh`, `argo-cd.readthedocs.io`, `developer.hashicorp.com`, `opentelemetry.io`, `prometheus.io`, `grafana.com`, `www.postgresql.org`, `redis.io`, `cilium.io`, `kyverno.io` |

Documentation sites can depend on additional CDNs, redirects, search services, or external assets. For MVP, text retrieval and functional documentation take priority over complete browser rendering. Additional domains must be explicitly reviewed.

### 4.3 Language and framework documentation

| Profile         | Candidate domains                                                                                                                                                                             |
| --------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `docs-dotnet`   | `learn.microsoft.com`, `dotnet.microsoft.com`, `devblogs.microsoft.com`, `www.nuget.org`                                                                                                      |
| `docs-java`     | `docs.oracle.com`, `openjdk.org`, `docs.spring.io`, `spring.io`, `docs.gradle.org`, `maven.apache.org`, `javadoc.io`, `quarkus.io`                                                            |
| `docs-python`   | `docs.python.org`, `packaging.python.org`, `pypi.org`, `docs.pytest.org`, `fastapi.tiangolo.com`, `docs.djangoproject.com`                                                                    |
| `docs-go`       | `go.dev`, `pkg.go.dev`, `golang.org`                                                                                                                                                          |
| `docs-frontend` | `developer.mozilla.org`, `typescriptlang.org`, `www.typescriptlang.org`, `react.dev`, `angular.dev`, `vuejs.org`, `nodejs.org`, `nextjs.org`, `vite.dev`, `tailwindcss.com`, `playwright.dev` |
| `docs-rust`     | `doc.rust-lang.org`, `docs.rs`, `www.rust-lang.org`                                                                                                                                           |

Some documentation hosts also provide package or user-generated content. The profile names indicate intended use, not enforceable read-only semantics over an opaque HTTPS tunnel.

### 4.4 Package repositories

| Profile           | Candidate domains                                                                                   |
| ----------------- | --------------------------------------------------------------------------------------------------- |
| `packages-nuget`  | `api.nuget.org`, `globalcdn.nuget.org`                                                              |
| `packages-maven`  | `repo.maven.apache.org`, `repo1.maven.org`                                                          |
| `packages-gradle` | `plugins.gradle.org`, `plugins-artifacts.gradle.org`, `services.gradle.org`, `downloads.gradle.org` |
| `packages-pypi`   | `pypi.org`, `files.pythonhosted.org`                                                                |
| `packages-npm`    | `registry.npmjs.org`                                                                                |
| `packages-go`     | `proxy.golang.org`, `sum.golang.org`                                                                |
| `packages-rust`   | `index.crates.io`, `static.crates.io`, `crates.io`                                                  |
| `packages-ubuntu` | `ports.ubuntu.com`, `archive.ubuntu.com`, `security.ubuntu.com`                                     |
| `packages-debian` | `deb.debian.org`, `security.debian.org`                                                             |

Implementation considerations:

- Configure package managers to use approved HTTPS endpoints. Some Linux distributions use HTTP in their default package sources; do not silently relax the HTTPS-only policy.
- Prefer preinstalled, pinned SDKs and browser binaries in approved agent images. Do not allow arbitrary installation scripts or new package sources by default.
- Go module fallback to direct VCS downloads, Gradle wrapper redirects, npm install scripts, and private package feeds require explicit handling and testing.
- Preserve checksum and signature verification. Use lockfiles and dependency pinning where supported.
- Package hosts may accept uploads or host untrusted packages; a hostname allowlist is not a read-only repository policy.
- A future internal package gateway can provide caching, read-only upstream retrieval, dependency policies, and audit controls. A package manager must not be able to bypass it when the installation requires gateway-only access.

### 4.5 Container registries

Container registry profiles are intended for BuildKit workers, image import services, and explicitly authorized infrastructure components, not ordinary coding agents.

| Profile               | Candidate domains                                                            |
| --------------------- | ---------------------------------------------------------------------------- |
| `registry-dockerhub`  | `registry-1.docker.io`, `auth.docker.io`, `production.cloudflare.docker.com` |
| `registry-ghcr`       | `ghcr.io`, `pkg-containers.githubusercontent.com`                            |
| `registry-mcr`        | `mcr.microsoft.com`; conditional wildcard `*.data.mcr.microsoft.com`         |
| `registry-kubernetes` | `registry.k8s.io`                                                            |
| `registry-quay`       | `quay.io`                                                                    |

Registry-specific CDN and object-storage redirects may require additional exact hosts. Discover them using the actual pull workflow and approve narrowly scoped rules. Do not grant broad cloud-storage wildcards simply to make an image pull succeed.

`container-registries` may be defined as an administrator-controlled composite profile inheriting selected registry profiles. It must not be assigned to agents by default.

Prefer importing approved base images into the internal OCI registry and referencing them by digest. Builder push access must be scoped to the current workspace repository; runtime image pulls must use separate pull-only authorization. Internal registry access is governed by internal network policies and is not granted through an external registry profile.

### 4.6 Research and offline profiles

| Profile    | Candidate domains / behavior                                                                                                                                       |
| ---------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `research` | `stackoverflow.com`, `serverfault.com`, `softwareengineering.stackexchange.com`, `dev.to` — disabled by default and enabled only for an approved task or workload. When the [research gateway](adr/0014-bounded-research-gateway.md) exists, this profile marks a workload that may use it and these hostnames leave the proxy catalog. |
| `offline`  | No external destinations. Assign as the sole external profile; reject combinations with internet-enabled profiles unless the administrator explicitly replaces it. |

General-purpose search engines, social media, arbitrary file sharing, public paste services, webhooks, and tunneling services are not part of the default catalog.

**The controlled research gateway.** Granting these four hostnames directly is the crudest form of
research access: each hosts arbitrary user-generated content, and [§17](../SPEC.md#17-security-and-managed-egress)
is explicit that a domain allowlist bounds reachability, not data loss. [ADR-0014](adr/0014-bounded-research-gateway.md)
decides that research is delivered by a platform gateway that fetches on the workload's behalf,
holds no agent credential, returns extracted text with provenance, and refuses rather than falling
back to direct egress. When it exists the `research` profile stops naming destinations and becomes
the marker that a workload may call the gateway. Until then, direct assignment of this profile is a
deliberate, reviewed exception rather than a default.

## 5. Default-Deny and Global Restrictions

The installation must maintain non-overridable restrictions for agent workloads. The following are examples, not an exhaustive blocklist. All destinations absent from the effective allowlist are already denied.

| Category                                | Examples / policy                                                                                                                                                                                                                       |
| --------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Public paste and file-transfer services | `pastebin.com`, `transfer.sh`, unapproved file-sharing hosts                                                                                                                                                                            |
| Webhook and tunnel services             | `webhook.site`, `ngrok.io`, `ngrok.app`, unapproved tunneling hosts                                                                                                                                                                     |
| Chat and social services                | `discord.com`, `telegram.org`, `api.telegram.org`, unapproved social media                                                                                                                                                              |
| Direct model APIs                       | The configured provider endpoints — `ollama.com` for the reference deployment, plus `api.openai.com`, `api.anthropic.com` — because an agent must reach models only through the LLM Gateway, never directly; only the Gateway is exempt |
| Private and special-purpose networks    | Loopback, link-local, private and unique-local address ranges, metadata endpoints, node/host addresses, home LAN, and other workspace networks                                                                                          |
| Infrastructure administration           | Kubernetes API, registry administration, proxy management, GitOps services, credential broker administration                                                                                                                            |

Apply private/special-purpose destination checks to both IPv4 and IPv6, including mapped addresses and other equivalent representations. External proxy requests must not reach internal services through DNS aliases. Legitimate internal services are allowed separately through explicit workload-to-service network rules.

Global restrictions are workload-class aware: a trusted Telegram Gateway may need `api.telegram.org`, and the LLM Gateway needs access to its configured upstream (`ollama.com` here). These exceptions must not be inherited by coding agents or their generated applications.

**The list is operator configuration, not code.** It lives in
[deploy/egress-limits.yaml](../deploy/egress-limits.yaml) so an installation that changes its
provider or adds a forbidden destination edits a file rather than a compiled constant. The Contracts
type carries no default list: `EgressLimits.PermittedPorts` is required, and
`GloballyDeniedDomains` defaults to empty, because an empty deny list is a real installation choice
and a hidden built-in list would be a policy the operator never wrote.

## 6. Recommended Workload Assignments

| Workload                  | External profiles                                                                   | Internal capabilities                                                      |
| ------------------------- | ----------------------------------------------------------------------------------- | -------------------------------------------------------------------------- |
| Project Manager           | `github`, `docs-common`                                                             | LLM Gateway; authorized project APIs                                       |
| .NET Developer            | `github`, `docs-common`, `docs-dotnet`, `packages-nuget`                            | LLM Gateway, Workspace API, own test services                              |
| Java Developer            | `github`, `docs-common`, `docs-java`, `packages-maven`, `packages-gradle` as needed | LLM Gateway, Workspace API, own test services                              |
| Python Developer          | `github`, `docs-common`, `docs-python`, `packages-pypi`                             | LLM Gateway, Workspace API, own test services                              |
| Go Developer              | `github`, `docs-common`, `docs-go`, `packages-go`                                   | LLM Gateway, Workspace API, own test services                              |
| Frontend Developer        | `github`, `docs-common`, `docs-frontend`, `packages-npm`                            | LLM Gateway, Workspace API, own test services and browser                  |
| Full-stack .NET Developer | Combine .NET and frontend profiles                                                  | LLM Gateway, Workspace API, own test services and browser                  |
| QA Agent                  | `github`, optionally `docs-testing` and relevant package profiles                   | LLM Gateway, Workspace API, own test application and browser               |
| BuildKit Worker           | Selected registry and package profiles only                                         | Internal registry push, approved build context                             |
| Test Browser              | `offline`                                                                           | Own test application only, restricted browser control endpoint             |
| Research Browser          | Explicit approved documentation or `research` profiles                              | Own browser control endpoint; no agent credentials                         |
| Application under test    | `offline` by default                                                                | Only explicitly bound databases, caches, mocks and other test dependencies |

The agent's profile does not automatically propagate to its builder, browser, test application, or other child workload. Each workload has an independent network identity and effective policy.

**Research is opt-in per task, not part of a language bundle.** No composite profile
(`dotnet-developer`, `frontend-developer`) inherits `research`, so granting it is always an explicit
assignment:

```yaml
network:
  egressProfiles: [dotnet-developer, research]
```

That is deliberate rather than a missing convenience. A developer needs `github.com` to do the work;
it does not need `stackoverflow.com`, and the difference is not usefulness but trust — a repository
is the agent's scoped work target, while community sites are user-generated content and the largest
prompt-injection surface in the catalog (§1). A task that genuinely needs them says so, and the
assignment records who decided that.

**Prefer the research browser for open-ended browsing.** The `Research Browser` row above already
pairs `research` with "no agent credentials", so a page fetched there cannot read the agent's
`GH_TOKEN` or steer its instructions. Granting `research` directly to a developer workload is the
heavier choice: it puts untrusted page content in the process that holds the credentials.

QA may use a different package profile if it must compile or restore a test suite. An offline QA worker can operate on prebuilt artifacts and preloaded dependencies.

### 6.1 Internal network policy matrix

| Destination              | Agent                  | Builder                | Test browser | Application               |
| ------------------------ | ---------------------- | ---------------------- | ------------ | ------------------------- |
| Egress proxy             | Assigned profiles only | Assigned profiles only | No           | No                        |
| LLM Gateway              | Yes                    | No                     | No           | No                        |
| Workspace API            | Yes, own run only      | No by default          | No           | No                        |
| Internal registry        | No by default          | Scoped push/pull       | No           | No direct access required |
| Own test application     | Yes                    | No                     | Yes          | Only declared peers       |
| Own test dependencies    | Explicit bindings      | No                     | No           | Explicit bindings         |
| Other workspaces         | No                     | No                     | No           | No                        |
| Kubernetes API           | No                     | No                     | No           | No                        |
| Direct external internet | No                     | No                     | No           | No                        |

Restricted DNS and controller-mediated browser access must be allowed separately as needed. Application image pulls are performed by the node runtime, not by the application container.

## 7. Workload Configuration Examples

```yaml
apiVersion: forgefleet.io/v1alpha1
kind: AgentDefinition
metadata:
  name: dotnet-developer
spec:
  image: ghcr.io/forge-fleet/agent-dotnet
  network:
    egressProfiles:
      - dotnet-developer
    allowTemporaryAccessRequests: true
    requireHumanApproval: true
```

```yaml
apiVersion: forgefleet.io/v1alpha1
kind: EgressProfile
metadata:
  name: packages-nuget
spec:
  allowedDomains:
    - api.nuget.org
    - globalcdn.nuget.org
  allowedPorts: [443]
  defaultAction: Deny
```

```yaml
apiVersion: forgefleet.io/v1alpha1
kind: EgressProfile
metadata:
  name: offline
spec:
  allowedDomains: []
  allowedPorts: []
  defaultAction: Deny
```

All resource contracts above are illustrative and require an implemented schema, authorization, validation, and reconciliation logic. Production workload images should be pinned by digest.

### 7.1 Namespace network baseline

```yaml
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata:
  name: default-deny
  namespace: ff-workspace-example
spec:
  podSelector: {}
  policyTypes:
    - Ingress
    - Egress
```

This baseline is intentionally incomplete: the Workspace Controller must create narrowly scoped policies for the proxy, controlled DNS, internal services, and required inbound connections before starting the workload. NetworkPolicy allow rules are additive; a default-deny policy does not override another broad allow policy. Admission and RBAC must prevent workloads from creating or changing network policies or manipulating the labels used for policy selection.

## 8. Dynamic Access Requests

An agent encountering a missing destination may request access, but it cannot grant itself permission.

```bash
workspace network request-access \
  --domain docs.example.com \
  --duration 15m \
  --reason 'Need API documentation for the integration'
```

This verb is **not** yet in the [CLI contract](../SPEC.md#131-cli-contract); it is proposed here and
must be added there before implementation, together with the Workspace API endpoint below, which
[§12.2](../SPEC.md#122-workspace-api-v1) also does not list.

The CLI submits an authenticated request to the Workspace API. Run and workload identity are derived from the authenticated session, not trusted solely from request fields.

```http
POST /v1/workspaces/{workspaceId}/network/access-requests
Content-Type: application/json
```

```json
{
  "domain": "docs.example.com",
  "port": 443,
  "durationSeconds": 900,
  "reason": "Need API documentation for the integration"
}
```

### 8.1 Approval lifecycle

```mermaid
stateDiagram-v2
    [*] --> Pending
    Pending --> Denied
    Pending --> Approved
    Pending --> Expired
    Approved --> Applying
    Applying --> Active
    Applying --> Failed
    Active --> Expired
    Active --> Revoked
    Expired --> Removed
    Revoked --> Removed
```

The Control Plane provides approval actions through its API and administrative interfaces, including Telegram or a future Web UI:

- Allow for a bounded duration (for example, 15 minutes).
- Allow until the current run ends, subject to a maximum TTL.
- Add to an administrator-managed reusable profile as a separate persistent policy change.
- Deny the request.

Requests should include the run, workload, project, hostname, port, reason, requested duration, and policy context. The reason is untrusted agent-provided text. Approval must require an authenticated authorized human or administrator, and must not be based solely on a model-generated recommendation.

Temporary grants are scoped to the requesting workload and run. They expire automatically, are revoked on run termination, and never survive into a new run without explicit approval. Rate-limit requests to avoid approval spam. Do not grant wildcards through the temporary-access flow in the MVP.

An approval is not active until the enforcement component acknowledges the relevant policy revision. Expiration must be enforced at the proxy or another trusted local enforcement point even if the cloud Control Plane is unavailable. Revocation must account for open CONNECT tunnels and connection reuse; merely reloading a configuration may not terminate existing connections.

## 9. Identity, Reconciliation, and Ownership

### 9.1 Ownership

| Component                                                                  | Owner                                                       |
| -------------------------------------------------------------------------- | ----------------------------------------------------------- |
| Proxy deployment, service, baseline config, and global security foundation | Argo CD / installation administrator                        |
| Public starter profile catalog                                             | ForgeFleet maintainers                                      |
| Installation-specific mandatory restrictions                               | Installation administrator via trusted GitOps configuration |
| Profile assignments and approved dynamic grants                            | Control Plane                                               |
| Effective workload policy and application status                           | ForgeFleet Egress Policy Reconciler                         |
| Workspace NetworkPolicies and lifecycle                                    | ForgeFleet Worker Controller                                |
| Actual connection enforcement                                              | Proxy, network implementation, and infrastructure firewall  |

Argo CD and dynamic ForgeFleet controllers must not reconcile the same mutable resource. Static proxy configuration and dynamic ACL data must have separate ownership. Agents must not have access to GitOps credentials or policy-administration APIs.

**Profiles are not assigned in chart code.** The Helm chart owns the proxy Deployment and its
baseline configuration; the catalogue lives in Git; assigning profiles to a run is Control Plane
state, because a temporary grant must take effect without a commit or a sync. Putting an assignment
in a chart would give a chart and a controller the same object and break [EG-17](#13-acceptance-criteria).
The layering is: Git → catalogue; Control Plane → assignment; reconciler → effective policy; proxy →
enforcement.

### 9.2 Workload identity

The proxy must distinguish workloads, not merely trust a shared source IP or a user-supplied profile name. The reference implementation should use authenticated, short-lived credentials or equivalent verified workload identity. Bind authorization to the run, workspace, workload, and permitted policy revision. If a token is stolen from the agent's own environment, it must not enable access to another workspace or a broader profile.

Proxy authentication must be compatible with curl, Git, package managers, Chromium, and any configured SDK. If an authentication method is not supported by a tool, provide a constrained local proxy adapter rather than opening direct internet access. The adapter must not become a bypass path or expose another workload's credentials.

### 9.3 Reconciliation

The Control Plane stores desired policy state. The reconciler validates and compiles it, applies the configuration to the enforcement component, and reports observed state. Use monotonic revisions and atomic validated configuration updates.

```yaml
status:
  desiredRevision: 18
  appliedRevision: 18
  state: Ready
```

The worker must not start a credential-bearing agent until its effective egress policy and required internal network policies have passed readiness checks. On configuration failure, keep a verified restrictive policy or quarantine the affected workload; a failed revocation must not leave stale broad access active. New runs must not start when the required policy revision cannot be verified.

Profile updates must be audited. Restrictive changes apply to active runs; additive persistent changes should require explicit rollout or reauthorization. Temporary grants can update a running workload after approval. Preserve policy revision information in run and request audit records.

## 10. LLM Gateway Isolation

Copilot CLI and other agent runtimes must use the configured internal LLM Gateway. Real upstream API keys are never injected into agent containers. The gateway issues scoped temporary credentials and handles model authorization, token accounting, and budget enforcement independently of the agent.

If supported by the pinned Copilot CLI version and selected provider configuration, enable its BYOK/offline mode and disable unneeded telemetry. CLI URL restrictions and offline options are defense-in-depth measures, not network enforcement. Compatibility with the selected Ollama endpoint and gateway must be verified with an integration test; the exact runtime configuration is version-dependent.

Direct provider access must remain denied even if an agent changes model configuration or runs its own HTTP client. The LLM Gateway itself must not accept arbitrary upstream URLs or act as a general-purpose forwarding proxy.

## 11. Audit and Operational Feedback

Capture structured events for allowed and denied connection attempts, profile updates, access requests, approvals, expirations, and revocations.

Recommended event fields:

```json
{
  "eventType": "egress.connection.denied",
  "timestamp": "2026-12-01T12:00:00Z",
  "runId": "run-example",
  "workspaceId": "workspace-example",
  "workloadId": "developer",
  "destinationHost": "docs.example.com",
  "destinationPort": 443,
  "policyRevision": 18,
  "decision": "Deny",
  "reasonCode": "DomainNotAllowed"
}
```

The proxy may record connection duration and byte counts, but should not record credentials, authorization headers, source code, full query strings, or prompt contents by default. Apply bounded log retention, access controls, and rate limits. Return actionable denial information to the agent without exposing secrets or unrelated policy data.

Suggested metrics include denied connection count, requests awaiting approval, active grants, configuration apply failures, policy reconciliation lag, and direct-access security probe failures.

## 12. Repository Layout

The public product repository contains the generic, reusable starter catalog and its tests:

```text
forge-fleet/
  deploy/crds/egressprofile.yaml
  deploy/egress-profiles/
    github.yaml
    docs-common.yaml
    docs-testing.yaml
    docs-infrastructure.yaml
    docs-dotnet.yaml
    docs-java.yaml
    docs-python.yaml
    docs-go.yaml
    docs-frontend.yaml
    docs-rust.yaml
    packages-nuget.yaml
    packages-maven.yaml
    packages-gradle.yaml
    packages-pypi.yaml
    packages-npm.yaml
    packages-go.yaml
    packages-rust.yaml
    packages-ubuntu.yaml
    packages-debian.yaml
    registry-dockerhub.yaml
    registry-ghcr.yaml
    registry-mcr.yaml
    registry-kubernetes.yaml
    registry-quay.yaml
    container-registries.yaml
    research.yaml
    offline.yaml
  tests/security/egress/
```

The private operational repository may contain installation-specific restrictions and overrides:

```text
forge-fleet-ops/
  policies/egress/
    global-restrictions.yaml
    custom-profiles.yaml
    organization-overrides.yaml
```

Do not store plaintext secrets in either repository. Dynamic grants and active assignments belong in the authorized Control Plane state, not in commits made by agents.

## 13. Acceptance Criteria

| ID    | Verification                                                                                                                                                                          |
| ----- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| EG-01 | A workload can access an explicitly approved HTTPS domain through the proxy.                                                                                                          |
| EG-02 | A workload cannot access an unapproved domain through the proxy or directly using curl, a browser, or a custom HTTP client.                                                           |
| EG-03 | Removing proxy environment variables does not permit direct internet access.                                                                                                          |
| EG-04 | Direct IP requests, prohibited ports, external DNS, IPv6 bypasses, and unauthorized CONNECT authorities are rejected.                                                                 |
| EG-05 | DNS aliases and redirects to prohibited destinations cannot reach the host, private networks, or metadata endpoints; shared-hosting limitations are explicitly documented and tested. |
| EG-06 | An agent cannot reach another workspace, the Kubernetes API, the proxy admin interface, or direct LLM provider APIs.                                                                  |
| EG-07 | Required package restores succeed using the assigned language profile; unapproved sources fail closed.                                                                                |
| EG-08 | The builder can pull approved base images and push only to its authorized internal registry repository. Agent and application workloads cannot inherit builder egress.                |
| EG-09 | The test browser can reach its application but cannot reach the external internet or other workspaces.                                                                                |
| EG-10 | Profile inheritance, exact/wildcard matching, mandatory denials, and offline semantics are validated; invalid or cyclic profiles are rejected.                                        |
| EG-11 | An agent cannot approve its own access request or reuse another workload's authorization.                                                                                             |
| EG-12 | An approved temporary grant becomes active only after confirmed application, and expires within its configured bound even when the Control Plane is unavailable.                      |
| EG-13 | Revocation terminates applicable existing tunnels within the documented enforcement deadline.                                                                                         |
| EG-14 | Policy failures and proxy outages fail closed; no fallback to unrestricted direct connections occurs.                                                                                 |
| EG-15 | Logs identify workload and policy revision without leaking credentials or sensitive request contents.                                                                                 |
| EG-16 | New credential-bearing workloads are not started before enforcement readiness is verified.                                                                                            |
| EG-17 | Argo CD synchronization does not overwrite dynamic policy state or expand agent privileges.                                                                                           |
| EG-18 | Node-level registry pulls and host/VM firewall protections are tested independently of Pod policies.                                                                                  |

Use harmless controlled test endpoints for deny-path tests. Run tests against the real K3s networking implementation and ARM64 agent images, not only against mocked policy evaluators. Repeat security probes after networking, proxy, node, or policy changes.

## 14. Implementation Roadmap

| Phase                         | Deliverable                                                                                                                                                  |
| ----------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| 1 — Foundation                | Default-deny networking, controlled DNS, external firewall, Squid deployment, explicit internal rules, static .NET/GitHub profiles, and security probes.     |
| 2 — Catalog                   | Reusable profile schema, exact-domain rules, language-specific package profiles, browser and builder separation, validation tests.                           |
| 3 — Dynamic policy            | Authenticated workload identity, policy reconciliation, revision tracking, audit events, safe reload and connection revocation.                              |
| 4 — Human approval            | Temporary grants, TTL, request throttling, Control Plane API, Telegram or Web UI approval workflow.                                                          |
| 5 — Supply-chain improvements | Internal package gateway, approved OCI base images, digest pinning, dependency and provenance checks.                                                        |
| 6 — Advanced controls         | Application-aware gateways, stricter origin enforcement, controlled research, and alternative CNI/proxy integrations as justified by threat model and tests. |

The foundation and security probes are prerequisites for running untrusted agents with real credentials. Dynamic grants and advanced gateways may be delivered incrementally, but no stage may rely on proxy environment variables alone for isolation.

## 15. Open Decisions and Limitations

- Select and validate the exact K3s networking implementation and external VM firewall rules.
- Choose the proxy authentication mechanism and confirm compatibility across all supported tools.
- Determine the local policy persistence and grant-expiry mechanism that remains effective during Control Plane disconnection.
- Validate registry redirects and package endpoints using the actual supported images and pinned tool versions.
- Define maximum grant duration, revocation deadlines, retention limits, and installation-level policy authority.
- Decide whether stricter per-request origin or repository-level enforcement is required for specific threat models.
- Confirm the final Kubernetes API group and schema version before publishing CRDs.

This specification defines the intended behavior and initial candidate profile catalog. It does not assert that the proxy, CRDs, CLI commands, controllers, or security controls have been implemented or tested. A domain allowlist alone cannot guarantee confidentiality or prevent all exfiltration through approved destinations.
