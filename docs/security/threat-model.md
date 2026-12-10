# Threat model

|             |                                                                                                                                                                                                                                              |
| ----------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**  | First pass — describes the code that exists and the controls that do not exist yet                                                                                                                                                           |
| **Date**    | 2026-12-01                                                                                                                                                                                                                                   |
| **Spec**    | [§8 Trust boundaries](../../SPEC.md#8-trust-boundaries) · [§17 Security](../../SPEC.md#17-security-and-managed-egress) · [§18 Egress profiles](../../SPEC.md#18-egress-profiles-and-credentials) · [§20.1 AC](../../SPEC.md#201-platform-ac) |
| **Related** | [Infrastructure management §13](../architecture/infrastructure-management.md#13-security-acceptance-criteria) · [Local macOS/K3s guide](../guides/local-macos-k3s.md) · [Agent container runtimes](agent-container-runtime.md) · [M0 evidence](../m0-poc.md) · [ADR index](../adr/README.md)          |

This is the threat model the specification requires as a delivery artifact
([SPEC §19.2](../../SPEC.md#192-observability-and-operations),
[§24](../../SPEC.md#24-open-source-and-licensing)) and [§17](../../SPEC.md#17-security-and-managed-egress)
names as the place concrete controls are stated. It is **not** a security audit: nothing here has
been penetration-tested, and most of the platform does not exist yet
([AGENTS.md](../../AGENTS.md)). Where a control is design-only, that is said explicitly rather than
implied by silence.

## Assets

| Asset                            | Why it matters                                                   | Where it lives                                                                                        |
| -------------------------------- | ---------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------- |
| Upstream LLM provider key        | Billing and model access; a leak is unbounded spend              | LLM Gateway only ([ADR-0008](../adr/0008-attempt-scoped-llm-tokens.md))                               |
| GitHub App private key           | Can mint installation tokens for the installation's repositories | Outside the checkout, mode `0600` ([ADR-0010](../adr/0010-github-app-installation-tokens.md))         |
| Installation tokens (`GH_TOKEN`) | Repository read/write within the App's permissions               | Agent process, short TTL ([SPEC §18.1](../../SPEC.md#181-github-token-lifecycle))                     |
| Workspace source and commits     | The product of a run, and possibly the owner's private code      | Workspace PVC, then GitHub                                                                            |
| Run budget ledger                | Enforces spend limits; a corrupted ledger spends real money      | PostgreSQL `llm_gateway` schema ([ADR-0011](../adr/0011-stateless-services-and-grant-persistence.md)) |
| Operator credentials             | Mint and revoke attempt tokens, read usage                       | Gateway configuration, never an agent                                                                 |
| User identity and authorization  | Decides who may command which run                                | Control Plane, JWT in Development only ([ADR-0003](../adr/0003-development-jwt-authentication.md))    |

## Trust boundaries

The boundaries are the ones [SPEC §8](../../SPEC.md#8-trust-boundaries) draws; this section adds
what crosses each one in the current code.

| Boundary                        | Inside (trusted)                       | Outside (untrusted)                       | Crossing                                                                                                |
| ------------------------------- | -------------------------------------- | ----------------------------------------- | ------------------------------------------------------------------------------------------------------- |
| Public internet → Control Plane | Control Plane, PostgreSQL, LLM Gateway | Owners, GitHub webhooks, agent HTTP calls | HTTPS; payloads are untrusted input                                                                     |
| Control Plane → Worker          | —                                      | Worker opens the only connection          | Outbound-initiated; the cloud never dials in                                                            |
| Worker → Kubernetes API         | Worker's service account               | Agent workloads                           | Namespace-scoped RBAC ([§6.2](../../SPEC.md#62-what-talks-to-what))                                     |
| Agent Pod → LLM Gateway         | Gateway holds the key                  | Agent holds only an opaque attempt token  | Attempt token; key never crosses ([LLM-01](../../SPEC.md#151-functional-requirements))                  |
| Agent Pod → internet            | —                                      | Everything                                | Deny-by-default proxy chart; identity **not built** ([chart](../../charts/forgefleet-egress/README.md)) |
| Agent Pod → Workspace API       | API creates fixed templates            | Agent requests                            | Attempt-scoped token, server-side authorization; **not built**                                          |

The Worker and the Workspace API are stubs, and there is no admission policy in this repository
yet. The egress proxy exists as a chart with an asserted deny-by-default base
([charts/forgefleet-egress](../../charts/forgefleet-egress/README.md)), but nothing deploys it to
a cluster, and without per-workload identity it serves one policy rather than one per run. Until
the Worker and the reconciler exist, the only boundary enforced by running code is the LLM
Gateway's, and it is enforced with tests.

## Threats and controls

Each row names the threat, the control, and its real status. "Design" means specified in
[SPEC §17](../../SPEC.md#17-security-and-managed-egress) and not implemented.

| #   | Threat                                                                   | Control                                                                                                                                 | Status                                                                                                                                                                                                                                                |
| --- | ------------------------------------------------------------------------ | --------------------------------------------------------------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| T1  | Agent reads the provider key and calls the provider directly             | Key only in `HttpProviderClient`; fixed upstream path; redirects refused; network egress blocked                                        | Gateway part PoC and tested ([ADR-0008](../adr/0008-attempt-scoped-llm-tokens.md)); egress part Design                                                                                                                                                |
| T2  | Agent forges or replays an attempt token                                 | 256-bit token, only its SHA-256 stored, TTL, revocation, allowlist, request and concurrency caps                                        | PoC, tested ([M0 Gate 1](../m0-poc.md#gate-1--copilot-byok-through-the-gateway))                                                                                                                                                                      |
| T3  | Crash or partition bypasses the concurrency cap                          | In-flight slot is a lease with expiry and heartbeat, pruned before counting                                                             | PoC, tested ([ADR-0012](../adr/0012-crash-safe-in-flight-request-accounting.md))                                                                                                                                                                      |
| T4  | Unknown usage is treated as free, hiding spend                           | Reservation held and recorded as unknown, never zero                                                                                    | PoC, tested (`RunBudgetTests`, `GatewayMeteringTests`)                                                                                                                                                                                                |
| T5  | Budget bypass by a second instance with its own ledger                   | All accounting in PostgreSQL, one locked transaction per read-modify-write, usage shared                                                | PoC, tested (`PostgresGrantStoreTests`, `GatewayMeteringTests`)                                                                                                                                                                                       |
| T6  | Agent reads the GitHub App private key                                   | Key outside the checkout, `0600`, group/world-readable refused, not mounted into workloads                                              | Key guard PoC and tested ([ADR-0010](../adr/0010-github-app-installation-tokens.md)); mount exclusion Design                                                                                                                                          |
| T7  | Agent requests broader GitHub permissions than needed                    | Allowlisted permission set, empty repository list refused before any network call                                                       | PoC, tested (`GitHubInstallationTokenTests`)                                                                                                                                                                                                          |
| T7b | A database reader, backup, or replica recovers a live installation token | The token is stored sealed (AES-256-GCM) under a key outside the database; a revoke opens it in process only                            | PoC, tested (`GitHubTokenClaimTests`, `SealedCredentialTests`) ([ADR-0039](../adr/0039-installation-token-sealed-at-rest.md))                                                                                                                         |
| T8  | Agent escapes its Pod, reads another workspace, or hits the node         | PSA restricted, no hostPath/hostNetwork/hostPID, no service-account token, default-deny NetworkPolicy                                   | Design ([SEC-02](../../SPEC.md#17-security-and-managed-egress), [SEC-03](../../SPEC.md#17-security-and-managed-egress)); no Worker exists                                                                                                             |
| T9  | Agent exfiltrates through an allowed domain                              | Domain ACL proxy, CONNECT validation, private-range and IP-literal denial, audited decisions ([egress profiles](../egress-profiles.md)) | Model and Squid compiler in Contracts; proxy chart renders and its base policy denies, asserted by `make egress-chart-check` ([chart](../../charts/forgefleet-egress/README.md)); per-workload identity and a cluster run Design; residual risk below |
| T10 | Untrusted build input escapes the builder                                | Rootless BuildKit, no daemon socket, no host mount, forced network mode, refused insecure entitlements                                  | PoC, tested against Docker only ([M0 Gate 4](../m0-poc.md#gate-4--buildkit-sandbox))                                                                                                                                                                  |
| T11 | A command is applied twice by a duplicate delivery                       | Idempotency key unique per run, optimistic version, applier decides legality                                                            | PoC, tested (`PostgresAgentRunStoreTests`, `CommandAcceptanceTests`)                                                                                                                                                                                  |
| T12 | A client claims an identity or priority the server did not assign        | Actor, priority, and source come from the authenticated identity, never client JSON                                                     | Design in [§9.1](../../SPEC.md#91-command-authorization-and-precedence); Development JWT only                                                                                                                                                         |
| T13 | Checkpoint Job executes repository code and leaks secrets                | Trusted image, read-only mount, no hooks/submodules, safe Git context, SHA-256 manifest                                                 | Design in [§16.6](../../SPEC.md#166-checkpoint-and-emergency-save); no Checkpoint type exists                                                                                                                                                         |
| T14 | Argo CD or the ops repository is compromised                             | Argo CD administrative, separate from the worker; agents have no path to either                                                         | Design ([ADR-0013](../adr/0013-argocd-gitops.md)); nothing deployed                                                                                                                                                                                   |
| T15 | Supply chain: a mutable tag or unsigned image is deployed                | Digest pins, SBOM, signing with enforced verification                                                                                   | Digest pins PoC (`images/gateway`); signing Design ([SEC-08](../../SPEC.md#17-security-and-managed-egress))                                                                                                                                           |

## Residual risks accepted today

- **Prompt and response bodies are not recorded**, but the provider sees them
  ([LLM-05](../../SPEC.md#151-functional-requirements)). This is a data-processing choice, not a
  control the platform can enforce.
- **`GH_TOKEN` reaches the agent process** and therefore any code in the same environment. The
  specification accepts this residual risk and limits it with a one-hour TTL and scoped permissions
  ([§18.1](../../SPEC.md#181-github-token-lifecycle)); the Control Plane now mints, seals, and revokes it
  ([ADR-0039](../adr/0039-installation-token-sealed-at-rest.md)), but a repository-level broker that never
  hands the agent a token at all is still the eventual mitigation and does not exist.
- **The Control Plane can open a sealed installation token.** That is what makes revocation possible; it also
  means a compromised Control Plane process holds a live credential, bounded by the same one-hour TTL. The key
  itself is configuration and is never in the database.
- **Allowed domains can exfiltrate.** Without TLS inspection the proxy cannot see HTTPS paths, so a
  domain allowlist bounds reachability, not data loss ([§17](../../SPEC.md#17-security-and-managed-egress)).
  Research hosts are the worst case because the content is user-generated; access to them is a
  reviewed exception until [ADR-0014](../adr/0014-bounded-research-gateway.md) delivers a gateway
  that fetches without the agent's credentials.
- **Development authentication is not production authentication.** Outside Development the Control
  Plane has no authentication scheme and fails closed with `401`
  ([ADR-0003](../adr/0003-development-jwt-authentication.md)).
- **Usage and grant rows have no retention policy.** They grow without bound and are readable by any
  operator credential. Retention and export are not built ([SPEC §27](../../SPEC.md#27-contract-status)).
- **The M0 gates use doubles or Docker, not a live cluster.** Provider, GitHub, K3s, and ARM64
  behaviour are unverified ([M0 evidence](../m0-poc.md)).

## Not covered by this document

- Kernel-level container escapes and hardware attacks. [§8](../../SPEC.md#8-trust-boundaries) states
  no guarantee against them, and the K3s VM is the outer barrier, not a certified sandbox
  ([local guide §13](../guides/local-macos-k3s.md#13-infrastructure-milestone-exit-criterion)).
- The Control Plane's authorization model beyond Development, because it does not exist.
- Anything the platform does not run: the model provider's own security, GitHub's, or the cloud
  host's.

Before a public beta, [SPEC §20.1](../../SPEC.md#201-platform-ac) requires an external threat-model
review or an independent review; this document is the internal starting point for it, not a
substitute.
