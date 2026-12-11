# Component map: what runs where, and who trusts whom

|                 |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| --------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**      | Living reference — describes the repository as it exists, with each cell's honesty marked                                                                                                                                                                                                                                                                                                                                                                                                              |
| **Spec**        | [§6.2 What talks to what](../../SPEC.md#62-what-talks-to-what) · [§6.1 What runs where](../../SPEC.md#61-what-runs-where) · [§8 Trust boundaries](../../SPEC.md#8-trust-boundaries) · [§9 Roles and authorization](../../SPEC.md#9-roles-and-authorization) · [§15 LLM Gateway](../../SPEC.md#15-llm-gateway-and-budget-accounting) · [§16.7 Supervisor](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) · [§17 Security and managed egress](../../SPEC.md#17-security-and-managed-egress) |
| **Related**     | [dev-setup](../dev-setup.md) the commands · [threat model](../security/threat-model.md) the controls · [m0 evidence](../m0-poc.md) what was proven · [infrastructure management](infrastructure-management.md) the cluster · [ADR-0044](../adr/0044-supervisor-is-a-separate-image.md) the Supervisor image                                                                                                                                                                                            |
| **Verified by** | This document is descriptive; each claim links the test or script that proves it. A cell marked *Designed* is not built, and a cell marked *PoC* is built but not proven beyond its linked check.                                                                                                                                                                                                                                                                                                      |

This page answers four questions: **what components exist**, **where each runs**, **how each
authenticates**, and **which trust domain it belongs to**. [SPEC §6.2](../../SPEC.md#62-what-talks-to-what)
is the authority for the shape; this page is the implementation-level view of the same picture and
is expected to change as the PoC moves toward the vertical slice.

## 1. Where each component runs

```mermaid
flowchart TB
    subgraph HOST["Operator workstation — trusted"]
        direction TB
        CONSOLE["Console SPA<br/>Vite dev server"]
        CLI["Workspace CLI<br/>stub"]
    end

    subgraph CLOUD["Cloud host — trusted · not Kubernetes"]
        direction TB
        CP["Control Plane<br/>ASP.NET Core · PostgreSQL"]
        PG[("PostgreSQL<br/>control_plane schema")]
        GW["LLM Gateway<br/>ASP.NET Core · PostgreSQL"]
        GPG[("PostgreSQL<br/>llm_gateway schema")]
        BRK["Credential Broker<br/>GitHub App tokens"]
        CP --- PG
        GW --- GPG
        CP -->|"mint/revoke a grant"| GW
        CP --> BRK
    end

    subgraph VM["Linux VM — one K3s cluster"]
        direction TB
        subgraph PLAT["namespace: platform — trusted"]
            WC["Worker Controller"]
            WAPI["Workspace API<br/>stub"]
            PXY["Egress Proxy"]
        end
        subgraph WS["namespace: ws-per-attempt — untrusted"]
            direction TB
            AGT["Agent container<br/>Pi · gh · git · shell"]
            SUP["Supervisor container<br/>own image"]
            SUP --> AGT
        end
        WC --> WS
        AGT --> PXY
    end

    CONSOLE -->|"HTTPS + operator JWT"| CP
    OPERATOR["Operator / bot"] -->|"HTTPS + operator JWT"| CP
    WC -->|"HTTPS + worker JWT, outbound"| CP
    SUP -->|"HTTPS + worker JWT, outbound"| CP
    AGT -->|"attempt token"| GW
    PXY -->|"allowlisted domains"| GH["GitHub"]
```

| Component             | Where it runs                                                                                                       | Built today? | Notes                                                                                                                                                                                                                                                                                                                                                                                                                                                  |
| --------------------- | ------------------------------------------------------------------------------------------------------------------- | ------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Control Plane**     | Cloud host (or your laptop)                                                                                         | **PoC**      | Owns the run state machine, leases, commands, events, audit, and the worker registry. Applies EF migrations at startup.                                                                                                                                                                                                                                                                                                                                |
| **PostgreSQL**        | Beside the Control Plane and the Gateway                                                                            | **PoC**      | One server, one database per concern (`control_plane`, `llm_gateway` schemas) — see [dev-setup § Database layout](../dev-setup.md#database-layout).                                                                                                                                                                                                                                                                                                    |
| **LLM Gateway**       | Cloud host                                                                                                          | **PoC**      | The only holder of the upstream provider key. Enforces budget, reservations, and model allowlist.                                                                                                                                                                                                                                                                                                                                                      |
| **Credential Broker** | In-process in the Control Plane and as the `issue` CLI in `ForgeFleet.Integrations`                                 | **PoC**      | Mints GitHub App installation tokens. No refresh, no cache.                                                                                                                                                                                                                                                                                                                                                                                            |
| **Console SPA**       | Operator's browser; Vite in development, the Control Plane image's `wwwroot` in one-origin deployments              | **PoC**      | Holds its JWT in React state only, never `localStorage`. Exchanges configured credentials at `POST /v1/auth/login`; it derives no authorization.                                                                                                                                                                                                                                                                                                       |
| **Worker Controller** | `platform` namespace in K3s (or the host, for the no-cluster path)                                                  | **PoC**      | Claims a lease, provisions the attempt namespace and the attempt Job from a fixed template, and reclaims the namespace after the run. A Supervisor inside the Job is not wired yet (#87).                                                                                                                                                                                                                                                                                                                                          |
| **Workspace API**     | `platform` namespace                                                                                                | **Stub**     | `501` everything.                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| **Supervisor**        | Its own container in `ws-per-attempt`, beside the agent ([ADR-0044](../adr/0044-supervisor-is-a-separate-image.md)) | **PoC**      | Own image, own uid and PID namespace. Starts the adapter and reports what it answered. Reaches Pi over the agent container's loopback bridge with `Supervisor:Runtime:Transport: Bridge` ([ADR-0045](../adr/0045-lease-owner-and-supervisor-transport.md)); the assigned-mode lease hand-over and the Job are not deployed ([#87](https://github.com/forge-fleet/forge-fleet/issues/87), [#74](https://github.com/forge-fleet/forge-fleet/issues/74)). |
| **Agent container**   | `ws-per-attempt`                                                                                                    | **PoC**      | The image this repository's `images/agent-pi*` build: Pi, `gh`, `git`, a shell, a runtime, and the `@forge-fleet/agent` app — the loopback bridge the Supervisor reaches and the Pi steering extension ([ADR-0043](../adr/0043-pi-immediate-steering-extension-channel.md), [ADR-0045](../adr/0045-lease-owner-and-supervisor-transport.md)).                                                                                                          |
| **Egress Proxy**      | `platform` namespace                                                                                                | **PoC**      | Deny-by-default Squid chart; per-workload identity and the reconciler do not exist.                                                                                                                                                                                                                                                                                                                                                                    |
| **Workspace CLI**     | Agent-facing                                                                                                        | **Stub**     | Prints help.                                                                                                                                                                                                                                                                                                                                                                                                                                           |

## 2. Authentication: every arrow has one credential

```mermaid
flowchart LR
    OP["Operator / bot"] -->|"1 operator JWT"| CP["Control Plane"]
    CON["Console"] -->|"1 operator JWT"| CP
    WC["Worker"] -->|"2 worker JWT"| CP
    SUP["Supervisor"] -->|"2 worker JWT"| CP
    AGT["Agent (Pi)"] -->|"3 attempt token"| GW["LLM Gateway"]
    CP -->|"4 operator token"| GW
    CP -->|"5 App private key"| GH["GitHub App API"]
    AGT -->|"6 installation token"| GH
```

| #   | Caller → callee                      | Credential                                                                                                                | Where it is configured                                                                                                                                                 | Lifetime                                               | Enforcement                                                                                                                                                                                                                                                                                                                               |
| --- | ------------------------------------ | ------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 1   | Operator / Console → Control Plane   | Bearer JWT, `aud = forgefleet-control-plane`, `sub` = the actor, `project` claim, one `capabilities` claim per capability | Minted by `POST /v1/auth/login` from a configured operator, using the Development signing key ([dev-setup](../dev-setup.md#operator-console-sign-in))                  | `ControlPlane:Auth:Lifetime` (1 h default)             | ASP.NET Core JWT authentication + one named authorization policy per capability. A missing capability is `403` before the handler runs ([ADR-0031](../adr/0031-capabilities-as-authorization-policies.md)). A token with no `project` is refused rather than defaulted ([ADR-0030](../adr/0030-project-binding-and-scoped-run-reads.md)). |
| 2   | Worker or Supervisor → Control Plane | Bearer JWT whose `sub` equals the worker id in the path                                                                   | A Worker reads `Worker:ControlPlane:Token`; the Supervisor image reads `Supervisor:ControlPlane:TokenFile` (a mounted file, not an env var)                            | Same token lifetime                                    | The Control Plane refuses a path id that is not the token's subject, so a worker cannot act as another. Development issuer only ([ADR-0003](../adr/0003-development-jwt-authentication.md), [ADR-0025](../adr/0025-worker-registration-and-readiness.md)).                                                                                |
| 3   | Agent (Pi) → LLM Gateway             | Opaque **attempt token** — 256-bit, base64url, minted by the Gateway                                                      | Written into the session's `0600` `models.json` by the Supervisor adapter; never in an env var, a log, or an event ([ADR-0041](../adr/0041-pi-rpc-runtime-adapter.md)) | An attempt's TTL (`AttemptTtlMinutes`, 90 min default) | The Gateway stores only its hash and maps it to a grant; the token cannot see the provider key ([ADR-0008](../adr/0008-attempt-scoped-llm-tokens.md), SPEC LLM-01).                                                                                                                                                                       |
| 4   | Control Plane → LLM Gateway          | Bearer **operator token** (`LlmGateway:OperatorToken` on both sides)                                                      | Control Plane `LlmGateway:OperatorToken`; Gateway `LlmGateway:OperatorToken`                                                                                           | Long-lived local secret                                | Minting and revoking grants needs it; an unset value **disables minting entirely** rather than issuing to anyone ([GatewayEndpoints.cs](../../src/ForgeFleet.LlmGateway/GatewayEndpoints.cs)).                                                                                                                                            |
| 5   | Control Plane → GitHub               | **App private key**, RS256 App JWT, then an installation token                                                            | `Integrations:GitHub:App:*`; the key is a **path**, never the key text                                                                                                 | App JWT ~9 min; installation token ≤ 60 min            | The key path is guarded to resolve outside the repository and any workspace ([ADR-0039](../adr/0039-installation-token-sealed-at-rest.md)).                                                                                                                                                                                               |
| 6   | Agent → GitHub                       | **Installation token**, scoped to the run's repository, `contents:write` / `pull_requests:write` / `checks:read`          | Carried in the lease, then `GITHUB_TOKEN` for `git` and `gh` in the agent container                                                                                    | ≤ 60 min, revocable                                    | The Control Plane persists it **sealed** (AES-256-GCM) so any instance can revoke it, and no plaintext touches a column, event, audit row, or log. It is *not* the model credential: the attempt token is.                                                                                                                                |

Two rules this table makes visible:

- **No agent credential opens the Control Plane.** An agent holds the attempt token (arrow 3) and,
  once wired, the installation token (arrow 6). Neither authenticates to the Control Plane. After
  [ADR-0044](../adr/0044-supervisor-is-a-separate-image.md), the Supervisor's Control Plane token
  lives in a different container and a different PID namespace from the agent.
- **The upstream provider key appears on exactly one arrow that leaves its service** — none. It
  stays inside the Gateway (arrow 3 is the only path to the model).

### Where a credential must not live

| Credential                 | Never                                                                     | Because                                                                                                                                    |
| -------------------------- | ------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------ |
| Provider API key           | In an agent image, an agent env var, an event, an audit row, a log        | SPEC LLM-01, SEC-06: a leaked key is not recoverable by revoking an attempt.                                                               |
| Attempt token              | In an env var, a log, an event, `models.json` for longer than the session | [ADR-0041](../adr/0041-pi-rpc-runtime-adapter.md): it is the attempt's only model credential.                                              |
| Control Plane worker token | In an agent container's environment                                       | `/proc/<pid>/environ` is readable by the same uid; a sibling container is not ([ADR-0044](../adr/0044-supervisor-is-a-separate-image.md)). |
| Installation token         | In a plaintext column, an event, an audit row, a log                      | [ADR-0039](../adr/0039-installation-token-sealed-at-rest.md): sealed at rest so it can be revoked.                                         |
| Operator JWT               | Browser `HttpOnly` cookie                                                 | The Console never reads it; `GET /v1/auth/me` reports the actor and project ([ADR-0048](../adr/0048-console-session-cookie.md)).           |

## 3. Trust domains

[SPEC §8](../../SPEC.md#8-trust-boundaries) names the actors; this is how they map onto the picture.

```mermaid
flowchart LR
    subgraph T1["Trusted — enforces policy"]
        CP["Control Plane"]
        GW["LLM Gateway"]
        WC["Worker"]
    end
    subgraph T2["Trusted container, untrusted input"]
        SUP["Supervisor"]
        CKPT["Checkpoint Job"]
    end
    subgraph T3["Untrusted — arbitrary code"]
        AGT["Agent / Pi / shell"]
        CODE["Repository code, Dockerfiles, dependencies"]
    end
    T1 -->|"lease, command, budget"| T2
    T2 -->|"instruction"| T3
    T3 -.->|"cannot prove compliance"| T2
```

The line that matters: **the Supervisor's messages are not proof of policy compliance.** Limits,
credential revocation, Pod shutdown, and GitHub-result verification all happen in a trusted domain.
The Supervisor can report what Pi *said*; the platform decides what that means
([SPEC §11.4](../../SPEC.md#114-message-trust)).

## 4. Data and state ownership

Every durable fact has exactly one owner. This table is the short version of
[SPEC §10](../../SPEC.md#10-data-model).

| State                                   | Owner         | Stored in                                      | Read by                               |
| --------------------------------------- | ------------- | ---------------------------------------------- | ------------------------------------- |
| Project, task, task revision            | Control Plane | `control_plane` schema                         | Control Plane, Console                |
| Run state, outcome, cleanup status      | Control Plane | `control_plane` schema                         | Control Plane, Console, metrics       |
| Lease and its fencing epoch             | Control Plane | `control_plane.leases`                         | Worker, Supervisor                    |
| Command and its delivery                | Control Plane | `control_plane.commands`, `command_deliveries` | Worker, Supervisor, Console           |
| Agent event history                     | Control Plane | `control_plane.agent_events`                   | Console, event API                    |
| Audit trail                             | Control Plane | `control_plane.audit_events`                   | Audit API                             |
| Worker registration and readiness       | Control Plane | `control_plane.workers`                        | Control Plane, `GET /v1/workers`      |
| Grant, credential scopes, budget ledger | LLM Gateway   | `llm_gateway` schema                           | Gateway only                          |
| Sealed installation token               | Control Plane | `control_plane.agent_runs` (ciphertext)        | Control Plane revocation only         |
| Workspace, namespace, PVC               | Worker        | Kubernetes                                     | Worker, Control Plane (`WorkspaceId`) |
| Session process and its token dir       | Supervisor    | **In-process, ephemeral**                      | Nothing durable                       |

A row never crosses a service boundary as its EF class; a store returns a domain type. That is why
the Supervisor knows a `WorkerLease`, never a `LeaseRecord` ([AGENTS.md](../../AGENTS.md#working-with-the-database)).

## 5. A run, end to end

The vertical slice this repository is building toward, with the current gaps marked.

```mermaid
sequenceDiagram
    autonumber
    participant OP as Operator / bot
    participant CP as Control Plane
    participant GW as LLM Gateway
    participant WC as Worker
    participant SUP as Supervisor
    participant AGT as Agent (Pi)
    participant GH as GitHub

    OP->>CP: create project, task, run (operator JWT)
    CP->>CP: run = Pending, revision snapshot
    WC->>CP: claim lease (worker JWT)
    CP-->>WC: lease + attempt token + installation token + steer key
    Note over WC,SUP: Gap — the Supervisor is not wired into the Job yet<br/>(lease hand-over is #87)
    SUP->>CP: report Starting → Running (fenced by epoch)
    SUP->>AGT: start Pi in /workspace
    AGT->>GW: chat completion (attempt token)
    GW-->>AGT: streamed answer, metered
    AGT->>GH: push branch, open PR (installation token)
    OP->>CP: steer / kill / finalize (capability)
    CP-->>SUP: command on the pull
    SUP-->>CP: Applied / Failed
    CP->>CP: deadline reconciler → Finished + outcome
    CP->>GH: revoke installation token
```

| Step                               | Implemented?           | Proven by                                                                                                                                                            |
| ---------------------------------- | ---------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Create project / task / run        | **Yes**                | `ForgeFleet.ControlPlane.Tests`                                                                                                                                      |
| Claim a lease, mint credentials    | **Yes**                | `PostgresLeaseStoreTests`, `SupervisorAcceptanceTests`                                                                                                               |
| Worker creates the attempt Job     | **No**                 | — ([#74](https://github.com/forge-fleet/forge-fleet/issues/74), [#87](https://github.com/forge-fleet/forge-fleet/issues/87))                                         |
| Report `Starting → Running`        | **Yes**                | `RunStartEndpointTests`                                                                                                                                              |
| Supervisor starts Pi               | **Yes, adapter level** | `PiRpcAgentRuntimeTests` (child and bridge transports), real-Pi smoke                                                                                                |
| Agent calls the Gateway            | **Yes**                | `RealPi` opt-in test, [m0 gate 1](../m0-poc.md#gate-1--copilot-byok-through-the-gateway)                                                                             |
| Agent pushes to GitHub             | **No**                 | The installation token reaches no runtime ([#77](https://github.com/forge-fleet/forge-fleet/issues/77), [#79](https://github.com/forge-fleet/forge-fleet/issues/79)) |
| Steering / kill / finalize         | **Yes, adapter level** | `PiRpcAgentRuntimeTests`, `FakeSteerExtension`                                                                                                                       |
| Deadline reconciler finishes a run | **Yes**                | `RunReconcilerTests`                                                                                                                                                 |

## 6. Running it locally

`make dev-stack` is the recommended path: PostgreSQL in one container plus the Control Plane, the LLM Gateway, and
the Console as host processes under `dotnet watch` and Vite, so an edit reloads with no image build. Every port is on
`127.0.0.1`, the signing key and passwords are generated into the gitignored `.dev/` and console users are rows in
PostgreSQL ([ADR-0047](../adr/0047-console-users-in-identity.md)), and `make dev-stack-status`,
`dev-stack-restart`, `dev-stack-down`, and `dev-stack-reset` are the rest of the loop
([ADR-0046](../adr/0046-local-dev-stack.md), [dev-setup § Local stack](../dev-setup.md#local-stack)). The Worker and
Supervisor are not part of it; they are a cluster path.

The per-host procedure below still works and is the way to debug one host outside the stack. This is where the
components land either way:

| Component         | Local process                                                                           | Port  | How to start                                                         |
| ----------------- | --------------------------------------------------------------------------------------- | ----- | -------------------------------------------------------------------- |
| PostgreSQL        | `make dev-stack`, or `docker compose up -d` alone                                       | 54318 | [dev-setup § Local stack](../dev-setup.md#local-stack)               |
| Control Plane     | `make dev-stack`, or `dotnet run`                                                       | 5031  | [dev-setup § Local stack](../dev-setup.md#local-stack)               |
| LLM Gateway       | `make dev-stack`, or `dotnet run`                                                       | 5249  | [dev-setup § Local stack](../dev-setup.md#local-stack)               |
| Worker            | `dotnet run`                                                                            | —     | [dev-setup § Running the Worker](../dev-setup.md#running-the-worker) |
| Console           | `make dev-stack`, or `npm run dev` (proxies `/v1` to 5031)                              | 5173  | [src/ForgeFleet.Console](../../src/ForgeFleet.Console)               |
| Supervisor, agent | K3s Pod, or `docker run` per [examples/agent-pi-dotnet](../../examples/agent-pi-dotnet) | —     | [local K3s guide](../guides/local-macos-k3s.md)                      |

A host started by the stack reads no `appsettings.local.json`: its environment is the only configuration source,
which is why the two paths cannot drift ([ADR-0046](../adr/0046-local-dev-stack.md)). A host started by hand reads the
file, as [dev-setup § Secrets](../dev-setup.md#secrets) describes.

## 7. Keeping this page honest

- **SPEC wins.** If this page and [SPEC §6](../../SPEC.md#6-system-context) disagree, SPEC is right
  and this page is a bug.
- **Mark what is not built.** A *Stub* or *Designed* cell is deliberate; removing it without building
  the thing turns this page into a claim.
- **Link, do not restate.** A credential's lifetime, a capability's rule, or a state transition is
  defined once in SPEC or an ADR; this page points at it.
- **Update with the diagrams.** A new arrow between components belongs here and in
  [SPEC §6.2](../../SPEC.md#62-what-talks-to-what) in the same change.
