# Forge Fleet

**Self-hosted, Kubernetes-native execution platform for autonomous software engineering teams.**

Forge Fleet is not another coding agent. It is the control plane that *runs* existing agents —
Copilot CLI and friends — inside bounded, disposable environments, and governs what they may
spend, reach, and change. Bring your own agent, your own model, your own Kubernetes.

|                   |                                                                                             |
| ----------------- | ------------------------------------------------------------------------------------------- |
| **Status**        | Early. Skeleton plus the M0 proof of concept — see [what actually runs](#what-runs-today).  |
| **Specification** | [SPEC.md](SPEC.md) — the source of truth for every requirement, invariant, and contract.    |
| **Decisions**     | [docs/adr](docs/adr/README.md) — architecture decision records, superseded never rewritten. |
| **License**       | [Apache-2.0](LICENSE).                                                                      |

---

## Why it exists

An autonomous agent running with the same credentials, network access, and lifetime as a human
developer is an unbounded risk: it can spend an unknown amount on a model, reach any host it likes,
and never stop. Forge Fleet makes every work attempt a **bounded unit**:

- **Bounded authority** — an attempt gets short-lived, scope-limited credentials, never a provider
  key and never a cluster admin.
- **Bounded spend** — the [§15](SPEC.md#15-llm-gateway-and-budget-accounting) gateway reserves budget
  *before* forwarding, reconciles actual usage after, and treats unknown usage as spend rather than
  as free.
- **Bounded egress** — every packet out of the cluster passes a deny-by-default proxy with a compiled
  allowlist per [egress profile](docs/egress-profiles.md).
- **Bounded lifetime** — a lease, a deadline, and a hard-kill path that does not depend on the model
  cooperating.
- **Human ownership** — the owner merges. The platform prepares and verifies; it never ships to
  production and cannot widen its own trust boundaries.

## How a task flows

Each step names its actor and whether a human gate applies
([SPEC §5](SPEC.md#5-core-value-scenario)).

```mermaid
flowchart TB
    A["Intake — issue or Telegram"] --> B["Plan — PM agent"]
    B --> C{"Plan changes<br/>acceptance criteria?"}
    C -- "yes — human gate" --> D["Owner approves revision"]
    C -- "no" --> E
    D --> E["Schedule — worker takes a lease"]

    subgraph DEV["Dev attempt — fresh namespace, own credentials"]
        direction LR
        F["Agent works<br/>build · test · logs"] --> G["Push branch<br/>open PR"]
    end

    E --> F
    G --> H["QA attempt — separate creds, exact SHA"]
    H --> I["Report — observed evidence, not claims"]
    I --> J{"Owner decision"}
    J -- merge --> K["Done"]
    J -- rework --> L["New task revision"]
    L --> E
```

Everything the report shows is **observed by the platform** — build and test results, the QA verdict
bound to a commit SHA, denied egress attempts, token usage — because an agent's own status message is
never proof that anything happened ([§8](SPEC.md#8-trust-boundaries)).

Underneath, a run moves through a closed state machine. Anything not in this table is rejected, and a
lease that expires before any work began requeues the *same* run at a higher fencing epoch rather than
burning the attempt ([§11.2](SPEC.md#112-agentrun), [§11.3](SPEC.md#113-leases-and-fencing)).

```mermaid
stateDiagram-v2
    direction TB
    [*] --> Pending
    Pending --> Starting: lease claimed
    Starting --> Pending: lease lapsed, no work done
    Starting --> Running
    Running --> Pausing: Pause
    Pausing --> Paused: safe point confirmed
    Paused --> Running: Resume
    Running --> Finalizing: complete / soft limit / cancel
    Paused --> Finalizing: Finalize / cancel
    Finalizing --> Terminating: grace expired
    Running --> Terminating: hard limit / Kill
    Paused --> Terminating: hard limit / Kill
    Terminating --> Checkpointing: workspace available
    Terminating --> Finished: no checkpoint possible
    Checkpointing --> Finished: saved / failed / timeout
    Finished --> [*]
```

Outcome (`Completed`, `BudgetExceeded`, `Cancelled`, `Killed`, `Failed`, `Lost`) and cleanup status are
stored separately from the state, so a run can be `Finished` while its namespace deletion is still
retrying.

## Architecture

Two hosts and one cluster. The cloud host is plain .NET processes plus PostgreSQL; everything
Kubernetes lives in a single K3s cluster. The only path between them is a connection the worker opens
**outbound** — the cloud never dials into the cluster ([§6](SPEC.md#6-system-context)).

```mermaid
flowchart TB
    subgraph CLOUD["Cloud host — trusted"]
        CP["Control API + scheduler<br/>ASP.NET Core"]
        PG[("PostgreSQL<br/>state · event log")]
        LLMG["LLM Gateway<br/>budgets · reservations"]
        BRK["Credential broker<br/>GitHub App tokens"]
        CP --- PG
        CP --- LLMG
        CP --- BRK
    end

    subgraph K3S["K3s cluster — Linux VM"]
        subgraph PLAT["platform — trusted"]
            WC["Worker controller"]
            WAPI["Workspace API"]
            PXY["Egress proxy"]
            REG[("Registry")]
        end
        subgraph WS["ws-per-attempt — untrusted"]
            AGT["Agent pod<br/>Copilot CLI · gh · git"]
            BLD["Builder job<br/>rootless BuildKit"]
        end
        WC --> AGT
        WC --> BLD
        AGT --> WAPI
        AGT --> PXY
    end

    WC -. "mTLS · outbound only" .-> CP
    AGT -. "attempt token" .-> LLMG
    PXY -. "allowlisted domains" .-> INTERNET(["Internet"])
```

Outside its own namespace an agent's pod may reach **only** the LLM Gateway, the Workspace API, the
egress proxy, and its own test services. It has no route to the Control API, no route to PostgreSQL,
no kubeconfig, and no provider key — and every external request it makes is filtered by the proxy.

## Core components

| Component                  | Where          | Responsibility                                                                                                                   |
| -------------------------- | -------------- | -------------------------------------------------------------------------------------------------------------------------------- |
| `ForgeFleet.ControlPlane`  | Cloud          | Runs, commands, leases, workers, and the durable per-run event log.                                                              |
| `ForgeFleet.Console`       | Browser        | React operator console: project task list and task detail with run timeline, events, commands, and permission-driven steer/kill. |
| `ForgeFleet.LlmGateway`    | Cloud          | Attempt-scoped tokens, budget reserve/reconcile, per-credential request caps, usage records.                                     |
| `ForgeFleet.Worker`        | Cluster        | Registers, claims a lease, provisions the attempt namespace, pulls commands, drains and deregisters.                             |
| `ForgeFleet.Workspace.Api` | Cluster        | Fixed-template workspace operations — no arbitrary PodSpec. *(stub)*                                                             |
| `ForgeFleet.Workspace.Cli` | Cluster        | Agent-facing CLI. *(stub)*                                                                                                       |
| `ForgeFleet.Integrations`  | Cloud          | GitHub App JWT → short-lived, allowlisted installation tokens.                                                                   |
| `ForgeFleet.Contracts`     | Shared library | Domain model, state machine, budget arithmetic, adapter interface. No I/O, no package references.                                |

## What runs today

This repository is a **skeleton plus the M0 proof of concept**. The specification describes the whole
platform; the table below is the honest snapshot, kept in sync with
[SPEC §27](SPEC.md#27-contract-status) and [M0 evidence](docs/m0-poc.md).

| Area                | State                                                                                                                                                                                                                                                                                                         |
| ------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Domain contracts    | **Implemented and unit-tested** — `AgentRun` state machine, budget accounting, command delivery, worker readiness, egress profile model.                                                                                                                                                                      |
| Control Plane       | **PoC** — create/inspect runs, submit/inspect commands, worker leases, command delivery and acknowledgement, event history, worker registration. PostgreSQL-backed.                                                                                                                                           |
| Operator console    | **PoC** — React/TypeScript SPA: JWT sign-in from configured credentials, project task list, and task detail with run timeline, event history, command delivery status, permission-driven steer/kill, offline lease state. Served by the Control Plane image as one origin; tested with Vitest; polls the API. |
| LLM Gateway         | **PoC** — `POST /v1/chat/completions` proxy serving JSON and `stream: true` event streams, reservations, finalization credential, usage records. Tool-call fidelity against a real provider is unverified.                                                                                                    |
| Worker              | **PoC** — register → claim → provision namespace → heartbeat → pull → drain → release → deregister; deletes a finished run's namespace. Creates no Job and applies no command.                                                                                                                                |
| GitHub App tokens   | **PoC** — RS256 JWT, allowlisted permissions, private-key location guard. No broker, no refresh.                                                                                                                                                                                                              |
| Images and sandbox  | **PoC** — digest-pinned multi-arch gateway image; rootless BuildKit profile with isolation assertions.                                                                                                                                                                                                        |
| Deployment          | **P1 foundation only** — Helm namespaces, Pod Security, quotas, default-deny networking, and an asserted egress chart. Nothing is deployed or verified.                                                                                                                                                       |
| Workspace API / CLI | Stub.                                                                                                                                                                                                                                                                                                         |

What the M0 gates did and did not demonstrate is recorded in [docs/m0-poc.md](docs/m0-poc.md) — read it
before assuming a real provider or a real GitHub installation was exercised.

## Getting started

### Prerequisites

- .NET SDK **11.0.100** or later (pinned in [global.json](global.json)).
- Docker — for the local PostgreSQL and the Testcontainers-backed integration tests.

K3s is **not** needed for the current skeleton or the M0 checks.

### Build, test, format

```bash
dotnet build ForgeFleet.sln -warnaserror
dotnet test  ForgeFleet.sln
dotnet format ForgeFleet.sln --verify-no-changes
```

All three must be clean; CI runs exactly these, plus a changed-files analyzer gate. Build output goes
to `artifacts/`.

### Run it locally

```bash
make dev-stack                            # PostgreSQL, Control Plane, Gateway, Console on 127.0.0.1
make dev-stack-status                     # each process and its health
```

`make dev-stack` runs the .NET hosts under `dotnet watch` and the Console under Vite, so an edit reloads with no
image build, generates its secrets into the gitignored `.dev/` on first start, and provisions the console operator as a
row in PostgreSQL. It prints the console URL and the operator to sign in with
([ADR-0046](docs/adr/0046-local-dev-stack.md), [dev-setup](docs/dev-setup.md#local-stack)).

Console users are ASP.NET Core Identity rows, created and deleted by the Control Plane host's own verb
([ADR-0047](docs/adr/0047-console-users-in-identity.md)):

```bash
make users-list                                   # who can sign in, and their claims
make users-provision USERNAME=alice               # a user and the project it owns, together
make users-create USERNAME=bob ACTOR_ID=alice PROJECT_ID=<id>  # into an existing project the actor owns
make users-delete USERNAME=alice
```

The per-host procedure remains below and in [dev-setup](docs/dev-setup.md).

Development uses locally issued JWTs; create one from the project directory and pass it as a bearer
token:

```bash
cd src/ForgeFleet.ControlPlane
dotnet user-jwts create --name local-operator \
  --audience forgefleet-control-plane --valid-for 1h
```

Then create a run against `http://localhost:5031`, start the Worker with a token whose subject is its
own worker id, and watch a lease get claimed at epoch 1. The full walkthrough — worker token, gateway
grants, and GitHub App configuration — is in [docs/dev-setup.md](docs/dev-setup.md).

### Operator console

The React console in `src/ForgeFleet.Console` lists a project's tasks and opens a task detail page with
the run timeline, event history, command delivery status, and the actions the API's
`command-permissions` read allows. It signs in at `POST /v1/auth/login`, which sets an `HttpOnly`
session cookie; a `401` from any later read returns it to sign-in. Run it against the Control Plane in another
terminal:

```bash
cd src/ForgeFleet.Console
npm ci
npm run dev                    # proxies /v1 to http://127.0.0.1:5031
```

`make dev-stack` starts it with the other three, bound to `127.0.0.1` ([ADR-0046](docs/adr/0046-local-dev-stack.md)).

The Control Plane checks the user in `control_plane.users` and sets an `HttpOnly` session cookie, so a reload stays
signed in and the page never reads the token ([ADR-0048](docs/adr/0048-console-session-cookie.md)). Put a local operator and its
password in the ignored `src/ForgeFleet.ControlPlane/appsettings.local.json` (see
[dev-setup](docs/dev-setup.md#operator-console-sign-in)); the Development signing key is the one
`dotnet user-jwts` owns. The production issuer remains deferred ([ADR-0003](docs/adr/0003-development-jwt-authentication.md)).

```json
{
  "ControlPlane": {
    "Auth": {
      "Enabled": true,
      "Credentials": [
        {
          "Username": "local-operator",
          "Password": "choose-a-local-password",
          "ActorId": "local-operator",
          "ProjectId": 1,
          "Capabilities": ["steer", "checkpoint", "budget", "finalize", "kill", "tasks"]
        }
      ]
    }
  }
}
```

The page reads actions from `GET /v1/agent-runs/{id}/command-permissions`; it does not keep a local
state-to-action table. It polls the run, events, and commands, so a `Kill` updates to `Terminating`
without a reload, and a command's delivery status advances from `Accepted` through the adapter's
`Applied`. A stale live lease renders the run as offline. The Control Plane image serves the Vite
build as `wwwroot`, so a deployed console and API share one origin; the
[control-plane chart](charts/forgefleet-control-plane/README.md) is the in-cluster form of that choice.

To see only the analyzer findings your change introduced, the way your IDE shows them:

```bash
./scripts/ci/check-analyzers.sh            # diffs against origin/main
```

### M0 proof-of-concept checks

Docker only; no cluster and no credentials:

```bash
./scripts/m0/verify-multiarch.sh          # gateway image for amd64 + arm64
./scripts/m0/verify-agent-image.sh        # agent images: pinned Pi, no secrets, reuse
./scripts/m0/verify-buildkit-sandbox.sh   # rootless builder + isolation assertions
./scripts/m0/check-base-images.sh         # have the digest pins drifted?
```

### Agent image

[images/agent-pi](images/agent-pi) is the base: Pi, `gh`, `helm`, `git`, a shell, Node, and
Python 3, on a non-root user, for amd64 and arm64. [images/agent-pi-dotnet](images/agent-pi-dotnet) and
[images/agent-pi-java](images/agent-pi-java) add the .NET SDK and a Temurin 25 JDK. The flavours build
`FROM` the base, so the Pi pin and the entrypoint exist once.

Python is the scripting baseline, not a toolchain: an agent writes a program when a shell one-liner
will not do, and a Python *project* still gets its own flavour image the way .NET and Java do.

`helm` is there so an agent editing [charts/](charts) can run `helm lint` and `helm template` on its
own work — both are offline and need no cluster. It is pinned by version and per-architecture
checksum, like `gh`, and the build fails if the resolved version drifts.

The base also carries the `@forge-fleet/agent` app at `images/agent-pi/agent`: one Node package with two
process roles. The **bridge** starts Pi as its child and exposes the adapter's JSONL protocol on the Pod's
loopback, so a sidecar Supervisor with a separate PID namespace can drive it
([ADR-0045](docs/adr/0045-lease-owner-and-supervisor-transport.md)); the **steering extension** is the module
Pi loads with `-e` ([ADR-0043](docs/adr/0043-pi-immediate-steering-extension-channel.md)). The two are one
package because they are one image's code with one loopback constant (`loopback.mjs`) between them, but they
stay separate modules and separate processes: the bridge is Pi's parent and owns the start-frame allowlist and the
process-group reaper, and the extension runs inside Pi and imports only the loopback constant. The C# `PiEnvironment` allowlist and the
bridge's `BASE_ENVIRONMENT` are two separate lists for two different operating environments — a Linux container needs
`USER`/`LOGNAME`/`SHELL`, a Windows host needs its own names — and both apply the same policy: no name that holds a
credential.

The **Supervisor** is a separate image, [images/supervisor](images/supervisor), and the agent images do
not contain it. It runs as its own container beside the agent in the attempt Pod, so the untrusted agent
process never shares a PID namespace — or an environment — with the process that holds the Control Plane
credential. It compiles once, as a self-contained single-file binary on a digest-pinned `runtime-deps`
base, so no .NET SDK enters an agent image. Its `Supervisor:Runtime:Transport` selects `Process` (Pi as its
own child, the in-container shape) or `Bridge` (the agent container's loopback bridge).

```bash
# The Supervisor, built on its own. The repository is a named context: this directory is the
# default one, and the SDK stage needs the source tree.
docker buildx build --build-context repo="$PWD" -t forgefleet/supervisor:local images/supervisor

# The agent base: Pi, gh, git, a shell — no Supervisor and no SDK.
docker build -t forgefleet/agent-pi-base:local images/agent-pi

# Pick a flavour.
docker build --build-arg BASE_IMAGE=forgefleet/agent-pi-base:local \
  -t agent-pi-java images/agent-pi-java
```

The Supervisor reads its Control Plane bearer token from a file (`Supervisor:ControlPlane:TokenFile`), not
an environment variable: a mounted Secret is not in `/proc/<pid>/environ`, is not inherited by a child, and
does not appear in `docker inspect`.

The image ships **no provider configuration** — no key, endpoint, model id, or vendor name. Supply it
at start, either as a mounted directory or through environment variables:

```bash
# Your own config, mounted read-only. models.json is Pi's own format; a provider Pi knows by name
# works too, but the entry below declares any OpenAI-compatible endpoint instead.
mkdir -p pi-config && chmod 700 pi-config
cat > pi-config/models.json <<'JSON'
{
  "$schema": "https://pi.dev/schemas/models.schema.json",
  "providers": {
    "local": {
      "baseUrl": "http://host.docker.internal:11434/v1",
      "api": "openai-completions",
      "apiKey": "ollama",
      "models": [{ "id": "qwen2.5-coder:7b" }]
    }
  }
}
JSON

docker run --rm -it --network host \
  -v "$PWD/pi-config:/home/agent/.pi/agent:ro" \
  -v "$PWD/project:/workspace" \
  agent-pi-java
```

`PI_CODING_AGENT_DIR` names a different config directory. A supplied directory is never written to
and never deleted; `--no-approve` is still added, so a cloned repository cannot load `.pi/extensions`
from it either.

Without a mounted directory, the configuration is generated from the environment, and then all three
of these are required — there is no default endpoint or model:

| Variable                              | Meaning                                                                            |
| ------------------------------------- | ---------------------------------------------------------------------------------- |
| `PI_API_KEY`                          | Provider key. Required only when generating.                                       |
| `PI_BASE_URL`                         | OpenAI-compatible base URL. Required only when generating.                         |
| `PI_MODEL`                            | Model id. Required only when generating.                                           |
| `PI_CONTEXT_WINDOW`                   | Context window in tokens. Optional; unset leaves Pi's default of 128000.           |
| `PI_MAX_OUTPUT_TOKENS`                | Maximum output tokens. Optional; unset leaves Pi's default of 16384.               |
| `PI_PROVIDER_ID`                      | Provider id written into the generated `models.json`. Defaults to `forge-fleet`.   |
| `PI_CODING_AGENT_DIR`                 | Use this config directory instead of generating one.                               |
| `REPOSITORY_URL`, `REPOSITORY_BRANCH` | Clone into the workspace on first start; a second start reuses it.                 |
| `GITHUB_TOKEN`                        | Installation token for `git` and `gh`. Never passed to Pi as its model credential. |
| `GIT_AUTHOR_NAME`, `GIT_AUTHOR_EMAIL` | Commit identity.                                                                   |

```bash
docker run --rm -it --network host \
  -e PI_API_KEY=ollama \
  -e PI_BASE_URL=http://localhost:11434/v1 \
  -e PI_MODEL=qwen2.5-coder:7b \
  -v "$PWD":/workspace \
  agent-pi
```

A generated `models.json` and `settings.json` live in a `0700` directory as `0600` files, the provider
key is removed from the environment before Pi starts, and the directory is deleted when the process
exits. Both `pi`'s own flags and the container arguments pass through: `docker run … agent-pi pi --print "…"`.

The generated model entry declares no context window, so Pi's own defaults apply — **128000 tokens of
context and 16384 output tokens**. Those are safe for a model with a 128k window and wrong for one
with more: a larger window is never autodetected, because neither the Gateway nor an
OpenAI-compatible endpoint returns one in a discovery call Pi could read. Declare it when the served
model is bigger:

```bash
docker run --rm -it --network host \
  -e PI_API_KEY=ollama \
  -e PI_BASE_URL=http://localhost:11434/v1 \
  -e PI_MODEL=deepseek-v4.1-flash:cloud \
  -e PI_CONTEXT_WINDOW=262144 \
  -e PI_MAX_OUTPUT_TOKENS=32768 \
  -v "$PWD":/workspace \
  agent-pi
```

Set `PI_CONTEXT_WINDOW` to what the model actually accepts (`ollama show <model>` reports it), never
above it: an over-declared window turns graceful compaction into a provider "context length exceeded"
error. It is a model capability, not a budget grant — the Gateway still caps an attempt's total input
at `LlmGateway:InputTokenLimitPerAttempt` (500000 by default), so one 262144-token request spends over
half of it. Both variables are validated as positive integers and a malformed value refuses to start.

Published builds are `ghcr.io/forge-fleet/forge-fleet/agent-pi[-dotnet|-java][:<sha>|:latest]`, from
`main` only, and only the images a merge actually affects are rebuilt.

A published package starts **private**, which inherits from the repository's *access* but not its
visibility, so an anonymous `docker pull` is `denied`. Pull it with a token that has `read:packages`
until package visibility is set to public in the package's settings:

```bash
gh auth refresh -s read:packages          # add the scope to your existing gh token
gh auth token | docker login ghcr.io -u "$(gh api user --jq .login)" --password-stdin
docker pull ghcr.io/forge-fleet/forge-fleet/agent-pi-dotnet:latest
docker run --rm --entrypoint dotnet ghcr.io/forge-fleet/forge-fleet/agent-pi-dotnet:latest --version
```

The image runs the agent, not a Forge Fleet task: the Supervisor is its own image, not a layer here, so
nothing in an agent image has a Control Plane client or a lease. What you can exercise is the image
contract — Pi answering a prompt, the .NET SDK building a project in a mounted workspace, and the bridge
carrying a JSONL exchange from a second container in the same network namespace
([examples/pod-loopback](examples/pod-loopback)). The assigned-mode lease hand-over and the Kubernetes Job
are [#87](https://github.com/forge-fleet/forge-fleet/issues/87) and [#74](https://github.com/forge-fleet/forge-fleet/issues/74).

### Local cluster

```bash
make vm-create     # Lima VM with Ubuntu + K3s on Apple Silicon
make kubeconfig    # install the forgefleet kubectl context
make doctor        # verify VM, arch, disk, memory, K3s
```

See [docs/guides/local-macos-k3s.md](docs/guides/local-macos-k3s.md).

## Repository layout

```
src/ForgeFleet.Contracts       domain model and invariants (no I/O)
src/ForgeFleet.ControlPlane    run API, leases, commands, events
src/ForgeFleet.LlmGateway      budget enforcement and metering
src/ForgeFleet.Worker          lease holder inside the cluster
src/ForgeFleet.Workspace.Api   fixed-template workspace operations (stub)
src/ForgeFleet.Workspace.Cli   agent-facing CLI (stub)
src/ForgeFleet.Integrations    GitHub App token minting
images/                        gateway, BuildKit sandbox, and agent (Pi) images
charts/                        Helm charts: platform foundation, egress proxy, LLM Gateway policies
deploy/                        EgressProfile CRD and profile catalogue
infrastructure/local/          Lima VM config and nftables egress
docs/                          ADRs, architecture, guides, threat model
tests/unit/                    xUnit suites, one per host project
```

## Documentation map

| Start here                                                                                       | For                                                                               |
| ------------------------------------------------------------------------------------------------ | --------------------------------------------------------------------------------- |
| [SPEC.md](SPEC.md)                                                                               | Every requirement, invariant, and contract. **Authoritative.**                    |
| [docs/adr](docs/adr/README.md)                                                                   | Why the code is shaped this way, decision by decision.                            |
| [docs/dev-setup.md](docs/dev-setup.md)                                                           | Building, running, and configuring each host locally.                             |
| [docs/m0-poc.md](docs/m0-poc.md)                                                                 | What the PoC actually proved, and what it did not.                                |
| [docs/architecture/component-map.md](docs/architecture/component-map.md)                         | What runs where, how each arrow authenticates, and what is built versus designed. |
| [docs/security/threat-model.md](docs/security/threat-model.md)                                   | Threat model, trust boundaries, and which controls are still design only.         |
| [docs/egress-profiles.md](docs/egress-profiles.md)                                               | How outbound access is catalogued and enforced.                                   |
| [docs/architecture/infrastructure-management.md](docs/architecture/infrastructure-management.md) | Cluster installation, GitOps, and ownership.                                      |
| [AGENTS.md](AGENTS.md)                                                                           | How work is done here: build gate, non-negotiable rules, design principles.       |

## Roadmap

| Stage  | Gate                                                                                                 |
| ------ | ---------------------------------------------------------------------------------------------------- |
| **M0** | PoC: Copilot BYOK through the gateway, `gh` App token, cross-architecture images, BuildKit sandbox.  |
| **M1** | Worker, namespace lifecycle, first agent image, lease/cancel, logs — one Job completes reproducibly. |
| **M2** | Workspace CLI, context store, BuildKit, registry, services, deployment.                              |
| **M3** | Egress profiles, LLM reservations, hard limits, security regressions, browser.                       |
| **M4** | PM/Dev/QA roles, GitHub issues and PRs, Telegram, durable workflow and recovery.                     |
| **M5** | Helm quickstart, examples, AMD64/ARM64 CI, docs, threat model, v0.1 release.                         |

Estimates and acceptance criteria are in [SPEC §21](SPEC.md#21-roadmap) and
[§20](SPEC.md#20-acceptance-criteria). They are a planning hypothesis, not a promise.

## Contributing

Read [AGENTS.md](AGENTS.md) first — it is the working agreement for humans and agents alike. In short:
find the requirement ID in the spec, put shared vocabulary in `ForgeFleet.Contracts` with tests, keep
I/O in the host project, and do not claim a capability works unless something tests it.

## License

[Apache-2.0](LICENSE). "Forge Fleet" is a working title and has not been trademark-checked.
