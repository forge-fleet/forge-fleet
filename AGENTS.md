# AGENTS.md

Guidance for AI agents and new contributors working in this repository.

**Consult [SPEC.md](SPEC.md), don't read it end to end.** It is the source of truth for
requirements, but it is ~1,100 lines. Retrieve the section a task needs by heading
(`grep -n '^## 11' SPEC.md`, then read that range) and stop. This file only covers how to
work in the codebase; it does not restate the specification.

Architectural decisions are recorded in [docs/adr](docs/adr/README.md). Order of authority:
**SPEC wins, then an accepted ADR, then this file.** If this file conflicts with either, this
file is wrong. An ADR may never contradict a MUST, and a security, trust, or behavioral rule
stated here must exist in SPEC first — see [the ADR policy](docs/adr/README.md#when-to-write-one).

## Working rhythm: settle the design, then write

Reading is the expensive phase with the models this repo uses. Budget it:

1. Read the issue, then the code the change actually touches — not every file that shares a
   noun with it.
2. Retrieve at most the SPEC sections and ADRs the requirement IDs point at.
3. **Stop reading at eight tool calls, and make it a checkpoint.** Count the calls, not the files:
   eight is roughly eight greps, and a reading loop does not feel long while it is running. At eight,
   either write the design with what you have, or state **one named question and the single targeted
   read that answers it**, make that read, and write the design. "One more grep to be sure" is the
   loop this limit exists to break. A session that logs sixty reads before its first edit has already
   lost the context it needed to write the change.
4. **A sibling is not context.** Do not read another issue, another feature's test class, or a
   whole ADR index. Read the issue you were given, the SPEC sections it cites, and the files the
   change edits. Another issue is a different task.
5. Once the design is settled, **start editing**. Do not keep reading for reassurance, and do
   not re-derive a rule this file already states below. After the first edit, a read is allowed only
   when something names the file — a compiler error, a failing test, or the stale-claim sweep the
   implementer performs ([Custom agents](#custom-agents)).
6. If a genuine decision remains, state it in one sentence and proceed — or ask. Silence while
   deliberating is worse than a stated assumption.

## Current state — read this before writing code

The repository is a **skeleton plus the M0 PoC**. Do not assume a feature exists because
the spec describes it.

| Area                                    | Actual state                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| --------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `src/ForgeFleet.ControlPlaneClients`    | **PoC.** The Worker's and Supervisor's shared HTTP clients for the Control Plane: lease claim/heartbeat/release, command pull/acknowledgement, worker registration, and the run-start report. Extracted from the Worker so the agent image does not compile its `KubernetesClient` dependency ([ADR-0029](docs/adr/0029-supervisor-fake-runtime-adapter.md)).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| `src/ForgeFleet.Contracts`              | **Real.** Domain model, state machine, budget accounting, adapter interface. Unit-tested.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                |
| `src/ForgeFleet.ControlPlane`           | Project creation (`POST /v1/projects`, owner taken from the token) and task intake (`POST /v1/projects/{projectId}/tasks`, a `Proposed` task at revision 1, with intake and revision writes — `POST /v1/tasks/{taskId}/revisions` — gated by a `tasks` capability whose allow is audited; an append-only revision history whose current revision is read on the task via `GET /v1/tasks/{taskId}` and `GET /v1/projects/{projectId}/tasks`, cursor-paged; the instruction is stored as untrusted text that nothing executes) and run creation and inspection (`POST /v1/agent-runs`, `GET /v1/agent-runs/{id}`) bound to a project, a project-scoped, cursor-paged run list (`GET /v1/agent-runs`, [ADR-0032](docs/adr/0032-run-list-cursor-paging.md)) derived from the token's `project` claim, command submission (`POST /v1/agent-runs/{id}/commands`), inspection (`GET /v1/agent-runs/{id}/commands/{commandId}`), and the run's command list with derived delivery status (`GET /v1/agent-runs/{id}/commands`, cursor-paged, [ADR-0036](docs/adr/0036-command-list-delivery-status.md)), command delivery (`GET /v1/workers/{workerId}/runs/{runId}/commands`, acknowledgement), the command-permission read (`GET /v1/agent-runs/{id}/command-permissions`, the submit path's verdict and confirmation policy per command, `deliveryModes` `unknown` until an adapter exists, [ADR-0035](docs/adr/0035-command-permission-read.md)), event history (`GET /v1/agent-runs/{id}/events`, history only — no SSE), and the worker lease API (`POST /v1/workers/{workerId}/leases`, heartbeat, release) persisted in PostgreSQL with a durable `agent_events` log written in the same transaction as each change ([ADR-0023](docs/adr/0023-durable-agent-event-log.md)). A claim moves a `Pending` run to `Starting` and advances its fencing epoch ([ADR-0021](docs/adr/0021-lease-lifecycle-and-expiry.md)); delivery persists one `CommandDelivery` row per command per epoch and advances it only through `CommandDelivery.TryAdvance` ([ADR-0022](docs/adr/0022-command-delivery-pull.md)); the worker registration API (`PUT`/`POST`/`DELETE /v1/workers/{workerId}`) persists a `Worker` row and a claim is refused `409` for a worker that is unknown, draining, unready, or past its heartbeat timeout ([ADR-0025](docs/adr/0025-worker-registration-and-readiness.md)); `GET /v1/workers` lists the registry with readiness computed at the read instant and filterable by verdict, gated by a `workers` capability because a worker belongs to no project and the read is platform-wide ([ADR-0033](docs/adr/0033-worker-list-is-a-platform-wide-read.md)). A background `RunReconcilerService` enforces each run's absolute deadline, drives a stopped run `Terminating → Finished` with an outcome, and records `CleanupStatus` and the `AgentTerminated`/`RunFinished`/`CleanupCompleted` events ([ADR-0027](docs/adr/0027-run-deadline-reconciler.md)); a `Finalize`/`Cancel` is bounded by the command's `GracePeriod` or the configured default. Development-only JWT authentication with capabilities enforced as named authorization policies — `budget`, `kill`, `steer`, `checkpoint`, `finalize`, task intake's `tasks`, and the platform-wide `workers` and `metrics` — so a missing capability is refused `403` before the handler runs and a command type with no policy fails closed ([ADR-0031](docs/adr/0031-capabilities-as-authorization-policies.md)); no production issuer; every capability refusal and every allow that persists a change is recorded in `control_plane.audit_events` and read by `GET /v1/audit-events` — a refusal committed on its own, an allow in the mutation's transaction ([ADR-0034](docs/adr/0034-durable-audit-trail.md)) — so [LC-08](SPEC.md#202-lifecycle-lc)'s "403 and audit" holds end to end; no audit retention, no capability-based scheduling, no Checkpoint Job or resource deletion, and no budget-driven termination. Event retention is a bounded sweep over finished runs ([ADR-0042](docs/adr/0042-event-retention-by-run-age.md)), configurable through `ControlPlane:EventRetention` with a 30-day default window and `CredentialRevoked` exempt. `GET /metrics` reports runs by state, queue age, command-delivery status, lease ends split into expiry versus release, cleanup status, cleanup lag, and the event-row total, each a read over a durable table so two instances agree on every durable family (queue age is host-clock-relative), and is gated by the `metrics` capability because the counters are platform-wide ([ADR-0037](docs/adr/0037-metrics-from-durable-tables.md)); `agent_runs.CleanupCompletedAt` records the cleanup instant; OpenTelemetry traces the existing endpoints with the one allowlist in `Contracts.Observability.ObservabilityAttributes`, and every counter a status view shows that is not derivable is listed in [docs/observability.md](docs/observability.md). Runs are project-scoped since [ADR-0030](docs/adr/0030-project-binding-and-scoped-run-reads.md): a token names one project it owns, and a run in another project is `404` for the run, its events, and its commands; worker and lease surfaces are not yet tenant-isolated ([#43](https://github.com/forge-fleet/forge-fleet/issues/43)). |
| `src/ForgeFleet.LlmGateway`             | **PoC.** Attempt-scoped tokens, `POST /v1/chat/completions` proxy serving both a JSON body and a `stream: true` event stream through one admission sequence (a broken or disconnected stream charges its reservation, [ADR-0038](docs/adr/0038-gateway-streams-and-charges-a-broken-stream.md)), budget reserve/reconcile, usage records. Grants, usage, and claim-scoped budget reservations in PostgreSQL ([ADR-0011](docs/adr/0011-stateless-services-and-grant-persistence.md), [ADR-0012](docs/adr/0012-crash-safe-in-flight-request-accounting.md), [ADR-0015](docs/adr/0015-claim-scoped-budget-reservations.md), [ADR-0017](docs/adr/0017-lapsed-lease-holds-the-reservation.md), [ADR-0018](docs/adr/0018-finalization-credential-spends-the-reserve.md), [ADR-0019](docs/adr/0019-per-credential-request-counting.md), [ADR-0038](docs/adr/0038-gateway-streams-and-charges-a-broken-stream.md)). Streams forward each event's payload and are metered from the provider's trailing `usage`; tool-call fidelity against a real provider is unverified. No project attribution.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| `src/ForgeFleet.Worker`                 | **PoC.** Registers before its first claim and refuses to start if registration cannot be confirmed, heartbeats the registration, polls for a lease, heartbeats it while holding it, pulls the commands for that run with a sequence cursor and acknowledges them as received, then on shutdown drains, releases the lease, and deregisters; fails closed when the Control Plane is unreachable. With `Worker:Workspace:Enabled` it provisions the per-attempt namespace, workspace PVC, quota, LimitRange, token-less ServiceAccount, and default-deny network policies from a fixed template after a claim (with the LLM Gateway as a configured direct peer, alongside the egress proxy and DNS), converges on retry, and deletes the namespace of a finished run, reporting each step to the Control Plane ([ADR-0028](docs/adr/0028-worker-workspace-reconciler.md)); RBAC denial fails closed at startup and on apply. Creates no Job and applies no command to a runtime.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| `src/ForgeFleet.Supervisor`             | **PoC.** A small host in its own image ([images/supervisor](images/supervisor), [ADR-0044](docs/adr/0044-supervisor-is-a-separate-image.md)), not a coding engine; no agent image contains it. Registers and fails closed when the Control Plane is unreachable, claims one run, starts the adapter, reports it started (the only caller of `Starting → Running`, fenced by the lease epoch), pulls the run's commands, and reports the adapter's answer — `Applied` only on a real confirmation, `Failed` with the adapter's code on a refusal ([ADR-0029](docs/adr/0029-supervisor-fake-runtime-adapter.md)). One adapter is selected by `Supervisor:Runtime:Adapter`: `FakeAgentRuntime`, which advertises `Queueing` only so an `Immediate` steer is a genuine capability refusal ([LC-02](SPEC.md#202-lifecycle-lc)), or `PiRpcAgentRuntime`, which runs Pi's JSONL RPC protocol in the configured workspace over one of two transports — a child process (`Supervisor:Runtime:Transport: Process`, the in-container shape) or the loopback bridge in the agent container (`Bridge`, the sidecar shape, [ADR-0045](docs/adr/0045-lease-owner-and-supervisor-transport.md)), where an unreachable bridge is a refused start rather than a supervisor that reports running with nothing started, and the per-session `models.json` is written on a volume both containers mount so the frame names a path Pi can open (no run assignment or worker lease carries `AgentTask.WorkspacePath` yet), gives the child only an allowlisted non-credential environment, presents only the attempt token through a `0700` per-session `models.json`, advertises queueing but not resume; immediate steering is advertised only when the pinned extension package is present, consumed the one-shot key file, and its loopback health check accepts the attempt's steer key, and is then delivered over the extension rather than stdin (no queued fallback), reports `Applied` only for Pi's `queued` disposition, relays agent events through a bounded buffer, keeps only a copied 256-event / 2 Mi-character tail for a late subscriber after the session finishes (the durable log has no consumer of it yet), drops a malformed or over-bound record rather than killing the session, reaps an exited process or a dead stdout pump, and kills the process tree on stop ([ADR-0041](docs/adr/0041-pi-rpc-runtime-adapter.md), [ADR-0043](docs/adr/0043-pi-immediate-steering-extension-channel.md)). An unknown adapter name fails at startup rather than falling back to the fake. Adapters are registered in `SupervisorRuntimeAdapterCatalog`, so adding one is a registration rather than another host branch. No Copilot adapter, no Job, no cluster, no mutual TLS.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| `src/ForgeFleet.Console`                | **PoC.** React/TypeScript SPA: sign in with an operator JWT held in memory, list a project's tasks, and open a task detail page with the run timeline, event history, command delivery status, and the actions `GET /v1/agent-runs/{id}/command-permissions` allows. Confirmation is data-driven and bound to the command and actor; `Accepted`/`Applied`, `Observed`/`SelfReported`, and a heartbeat-expired offline run are rendered distinctly. Polls instead of streaming; does not create tasks or runs.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| `src/ForgeFleet.Workspace.Api`          | Stub. `501` everything.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                  |
| `src/ForgeFleet.Workspace.Cli`          | Stub. Prints help.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| `src/ForgeFleet.Integrations`           | **PoC.** GitHub App installation tokens: RS256 App JWT, allowlisted permissions, private-key location guard, and one `IGitHubTokenBroker` that both the one-shot `issue` CLI and the Control Plane resolve, so the mint sequence has one implementation. The broker also revokes a token, because GitHub revokes only the token it is handed. No refresh, no caching, and no real installation has ever been exercised.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                  |
| `images/gateway`                        | **PoC.** Digest-pinned multi-arch (amd64/arm64) gateway image, non-root. Verified by `scripts/m0/verify-multiarch.sh`. Pins are digest-only; run `scripts/m0/check-base-images.sh` to see whether a tag has moved since the pin.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| `images/buildkit-sandbox`               | **PoC.** Rootless BuildKit profile + isolation assertions. Verified by `scripts/m0/verify-buildkit-sandbox.sh`.                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| `images/supervisor`                     | **PoC.** The Supervisor compiled once, as a self-contained single-file binary on a digest-pinned `runtime-deps` base, for amd64 and arm64. No agent image contains it, so no .NET SDK enters an agent layer ([ADR-0044](docs/adr/0044-supervisor-is-a-separate-image.md)); the Control Plane bearer token comes from a mounted file (`Supervisor:ControlPlane:TokenFile`). Verified by `scripts/m0/verify-supervisor-image.sh`. The sidecar wiring is [#87](https://github.com/forge-fleet/forge-fleet/issues/87).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| `images/agent-pi` + `-dotnet` + `-java` | **PoC.** One base image and one Dockerfile per runtime, so the Pi pin, the `gh` and `helm` checksums, and the entrypoint exist once: `agent-pi` (Pi 1.8.0, `gh`, `helm`, `git`, a shell, Node, Python 3), `agent-pi-dotnet` (+ .NET SDK 11), `agent-pi-java` (+ Temurin 25 JDK). Each flavour does `FROM` the base; the shared `verify-runtime` helper in the base rejects a runtime whose libraries do not resolve or whose version is unexpected. Non-root, digest-pinned, multi-arch. **No provider is baked in** — no key, endpoint, model id, or vendor name; the configuration comes from a mounted `~/.pi/agent` (or `PI_CODING_AGENT_DIR`), or is generated from `PI_API_KEY`/`PI_BASE_URL`/`PI_MODEL` into a `0700` directory and removed on exit. The entrypoint strips the key from the environment, clones the workspace once, and runs `pi --no-approve` so a cloned repository cannot load `.pi/extensions`; it is root-owned `0755`, so the agent cannot rewrite it. The base also carries the pinned Apache-2.0 `@forge-fleet/agent` app at `/opt/forge-fleet/agent`: one package with two process roles, the loopback bridge that starts Pi and relays its JSONL records to a sidecar Supervisor ([ADR-0045](docs/adr/0045-lease-owner-and-supervisor-transport.md)), and the steering extension the Supervisor loads with `-e` only when the steering channel is enabled. The verify script asserts its version, syntax, root ownership, immutability, loopback-only binding, and that a container outside the Pod's network namespace cannot reach it; [`examples/pod-loopback`](examples/pod-loopback) runs the same check with two containers sharing one network namespace. Verified by `scripts/m0/verify-agent-image.sh` (including a negative control for the secret scan and one real completion). Published to GHCR from `main` by `.github/workflows/agent-images.yml`, which republishes only the images a change affects. The Supervisor is not inside the image and the Copilot image is [#77](https://github.com/forge-fleet/forge-fleet/issues/77).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| Deployment                              | **P1 foundation exists.** Helm chart (`charts/forgefleet`) installs namespaces, Pod Security, quotas, and default-deny networking; `charts/forgefleet-egress` renders a deny-by-default Squid proxy chart asserted by `make egress-chart-check`, and `charts/forgefleet-gateway` renders the LLM Gateway's ingress and egress policies asserted by `make gateway-chart-check`; EgressProfile CRD and profile manifests in `deploy/`; Lima VM config and nftables egress in `infrastructure/local/`. No Worker or registry chart yet, the egress proxy has no compiled-policy reconciler or per-workload identity, and no cluster deployment is verified. Design in `docs/architecture/infrastructure-management.md`, guide in `docs/guides/local-macos-k3s.md`. Observability — `/metrics`, its derivable counters, and the trace attribute allowlist — is in [docs/observability.md](docs/observability.md).                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |

SPEC §27 tracks contract status. Keep it honest: **do not claim a capability works in
documentation, comments, or commit messages unless something tests it.**

## Layout

```
src/ForgeFleet.Contracts      shared domain; no I/O, no PackageReference
src/ForgeFleet.ControlPlaneClients  shared HTTP clients for the Control Plane (Worker + Supervisor)
src/ForgeFleet.ControlPlane   trusted cloud: run API, deadline reconciler, persistence
src/ForgeFleet.Console        React operator console: task list, run timeline, events, commands
src/ForgeFleet.LlmGateway     trusted cloud: budget enforcement, metering
src/ForgeFleet.Worker         trusted cluster: leases, namespace lifecycle, command hand-over
src/ForgeFleet.Supervisor     agent image: runtime adapter host, start report
src/ForgeFleet.Workspace.Api  trusted cluster: fixed-template workspace operations
src/ForgeFleet.Workspace.Cli  agent-facing CLI
src/ForgeFleet.Integrations   GitHub App token minting; separate process for credentials
images/gateway                PoC gateway image, multi-arch
images/control-plane          Control Plane API + console SPA, one image and one origin, multi-arch
images/agent-pi               Agent base image (Pi, gh, git, shell, Node), multi-arch
images/supervisor             Supervisor image, compiled once; no agent image contains it
images/agent-pi-dotnet        Agent image: base + .NET SDK
images/agent-pi-java          Agent image: base + Temurin JDK
images/buildkit-sandbox       Rootless BuildKit profile + isolation assertions
scripts/m0                    Reproducible M0 gate checks
scripts/local                 Local-cluster scripts: egress checks, kubeconfig, tunnel, CRD schema
charts/forgefleet             P1 Helm chart: namespaces, Pod Security, quotas, default-deny
charts/forgefleet-egress      P1 Helm chart: deny-by-default Squid proxy + its own NetworkPolicies
charts/forgefleet-gateway     P1 Helm chart: LLM Gateway policies (attempt namespaces in, DNS + provider out)
charts/forgefleet-control-plane  Vertical-slice chart: Control Plane API + bundled console, one image and one origin
scripts/egress                Helm-template assertion gate for the egress proxy chart
scripts/gateway               Helm-template assertion gate for the LLM Gateway chart
deploy/                       EgressProfile CRD, egress profile manifests, egress limits
infrastructure/local          Lima VM config, nftables node egress allowlist
src/Shared                    source files compiled into hosts, not a package
                              (LocalSettingsFileExtensions, EndpointUrl)
tests/unit/                   xUnit
```

Folder name matches the `.csproj` name. Add new projects accordingly.

Deployment — the P1 foundation chart and CRDs exist, but nothing is deployed or verified — is in
[docs/architecture/infrastructure-management.md](docs/architecture/infrastructure-management.md)
with the local cluster guide in [docs/guides/local-macos-k3s.md](docs/guides/local-macos-k3s.md).
The GitOps choice is [ADR-0013](docs/adr/0013-argocd-gitops.md).

[docs/architecture/component-map.md](docs/architecture/component-map.md) is the one-page answer to
"what runs where, how does each arrow authenticate, and what is actually built": start there when a
change touches a boundary between components.

Observability — the `/metrics` counters, the trace attribute allowlist, and what a status view shows that is
not derivable yet — is in [docs/observability.md](docs/observability.md); the decision that every metric is a
read over a durable table and that one allowlist serves both surfaces is
[ADR-0037](docs/adr/0037-metrics-from-durable-tables.md).

## Build and test

```bash
dotnet build ForgeFleet.sln -warnaserror
dotnet test ForgeFleet.sln
dotnet format ForgeFleet.sln --verify-no-changes
```

All three must be clean before you call work done. Build output goes to `artifacts/`.

A change to an agent, a skill, or their frontmatter also runs
`ruby scripts/ci/check-frontmatter.rb`. CI runs it in the required job; the failure it prevents is a
skill that silently does not load.

A change to the agent container's Node app ([images/agent-pi/agent](images/agent-pi/agent)) also runs
`node --test tests/agent-pi/*.test.mjs`. An explicit glob, not the directory: Node 24 resolves a directory argument as a module path and fails with `MODULE_NOT_FOUND`. It needs Node and nothing else — no Docker, no cluster, no Pi — and it asserts
what a .NET test cannot see: the start-frame environment allowlist and the address the bridge binds. CI runs
it in the required job.

`dotnet build -warnaserror` is also the analyzer gate. [SonarAnalyzer.CSharp](Directory.Packages.props)
runs the same rules SonarLint reports standalone in the IDE, so there is no SonarQube server and no
analysis token: `.editorconfig` elevates the whole `Sonar` category to `warning`, and `-warnaserror`
turns every finding into a build error. `SonarAnalyzer.CSharp` is licensed under the **Sonar
Source-Available License v1.0**, not an OSI license; it is a build-time analyzer with
`PrivateAssets="all"`, is not redistributed, and `ForgeFleet.Contracts` ships no reference to it.

To see only the findings your change introduced — the IDE's view — run:

```bash
./scripts/ci/check-analyzers.sh            # diffs against origin/main
./scripts/ci/check-analyzers.sh HEAD~1     # or any ref
```

CI runs it as its own step on pull requests, after the whole-solution build, so a failure names the
changed files rather than the whole build.

The M0 PoC checks need Docker but no cluster or credential:

```bash
./scripts/m0/verify-multiarch.sh          # gateway image for amd64 + arm64, manifest inspected
./scripts/m0/verify-multiarch.sh --flavour java  # a flavour plus its base, both architectures
./scripts/m0/verify-agent-image.sh        # agent images: pins, no secrets, config perms, reuse
./scripts/m0/verify-buildkit-sandbox.sh   # rootless builder, isolation assertions, negative controls
./scripts/m0/check-base-images.sh         # are the digest pins still the current tag?
```

`verify-agent-image.sh --with-completion` additionally calls a real OpenAI-compatible endpoint
(`PI_API_KEY`, `PI_BASE_URL`, `PI_MODEL`); it is the only check that proves Pi can reach a provider.

What those gates did and did not demonstrate is recorded in [docs/m0-poc.md](docs/m0-poc.md).

CI runs the same three commands — plus the changed-files analyzer gate and the agent/skill
frontmatter check — with coverage collected, on every pull request and on every push to `main`, so a
green local run means a green pipeline. The gate lives in
[.github/workflows/ci.yml](.github/workflows/ci.yml); change both together or not at all. The console's
type-check, Vitest suite, and Vite build run in that required workflow, because the console is a
required product surface and its build is what the Control Plane image serves.

**`ci.yml` must never gain a `paths` filter.** Its job, "Build, test, format", is the required
status check in the `main` ruleset. A filtered workflow reports no status on an unmatched change,
so a required check would sit pending forever and block the merge. Expensive work that only
matters for some changes goes in its own workflow with its own filter — the multi-arch image check
is [.github/workflows/images.yml](.github/workflows/images.yml), the egress chart check is
[.github/workflows/egress-chart.yml](.github/workflows/egress-chart.yml), the gateway chart check is
[.github/workflows/gateway-chart.yml](.github/workflows/gateway-chart.yml). A
new filtered workflow must not be added to the ruleset's required checks unless it also runs on
every change.

### The advisory AI review

[.github/workflows/ai-review.yml](.github/workflows/ai-review.yml) runs the
[Reviewer agent](.github/agents/reviewer.agent.md) on a pull request and posts its findings as a
**one comment per pull request**, which every run edits in place: it starts as a run notice with
a link to the logs, and the reviewer replaces the body with its findings, whose **first visible
line is `## AI review` followed by `❌` or `✅`** — two outcomes only, so the verdict is scannable
from the PR list. The finding body **ends with a `Run: [logs](…)` line** pointing back at the
Actions run that produced it, so the acknowledgement's link survives the body being replaced and
a reader can open the run and return to the PR. Every run link carries `?pr=<number>`, the query
that makes the run page show GitHub's "back to pull request" banner. The **run's own summary page** carries the mirror
of that link — a `Link this run back to the pull request` step writes the PR number, its URL, and
the head SHA to `$GITHUB_STEP_SUMMARY` immediately after the review is posted, so a reader who
arrived from the Actions list has a way back to the pull request. `❌` means a P1 or a red gate;
`✅` means neither. It is **advisory and must never become a required check**: a model that posts
a wrong finding cannot be allowed to block a merge, and a model that fails to run cannot be
allowed to leave a required check pending. The deterministic gate above is what protects `main`.

It does not run on every push. Start one of three ways, each of which shows up as the
**AI review** check on the pull request:

- comment `/ai-review` on the PR,
- apply the `ai-review` label (the workflow removes it when done, so re-applying it
  starts another review),
- run **AI review** from the Actions tab with a PR number.

Seven constraints make it safe to run with a provider key:

- **`pull_request`, never `pull_request_target`.** Under `_target` the job gets base-repository
  secrets while the tree is the contributor's code, so any fork PR could read the key.
- **Fork PRs are refused twice, and the second check is the load-bearing one.** The
  `pull_request` arm sees the head repository in its payload; the `issue_comment` arm does not,
  so `Resolve pull request` compares `headRepository.nameWithOwner` against the base repository
  after the API lookup and **fails before any secret is read or the checkout happens**. This is
  what stops a `/ai-review` comment on a fork PR from executing that fork's prompt with this
  repository's `OLLAMA_API_KEY`. Removing it is not a cleanup — it is the vulnerability.
- **Every trigger is authorised, before any spend.** `Check the requester is a repository
  member` asks the API for `github.actor`'s permission and refuses anything below `write`.
  This is why the label arm cannot be left to the event payload: `labeled` does not record who
  applied the label, and `ready_for_review` is fired by the PR author, so neither proves a
  member asked. `triage` is enough to label but not to spend, and a public-repo stranger
  resolves to `read`. `workflow_dispatch` is exempt because starting a workflow already needs
  write access. The check runs at step 2, before the provider key is written at step 10.
- **The key reaches the runner only as `secrets.OLLAMA_API_KEY`**, from an organisation or
  repository secret. Copilot CLI's `providers.json` stores it as plain text — `$VAR` is not
  expanded — so the file is written in one step and removed in an `always()` cleanup step.
- **`timeout-minutes: 20` on the review step, 30 on the job.** A review is 10–30 model calls at
  40–120 s each *plus* whatever gate work it cannot reuse. It reads the "Build, test, format"
  result for the reviewed SHA first and runs the gate itself only when that result is missing; a
  local gate run is restore, build, and the Postgres tests that need Docker. The step gets 20 and
  the job 30. The job must stay above the step: if the job timeout fired first, the `always()`
  steps — fallback post, status comment, summary, label release, credential cleanup — would all be
  skipped.
- **`checks: read` is on the job, and load-bearing.** The reviewer reads the deterministic gate's
  conclusion through the Checks API instead of re-running it. Without the permission that call is
  `403`, and the review would report the gate as unverified on every run.
- **Docker is required, and checked.** `PostgresFixture` uses Testcontainers, so the test half of
  the gate needs a daemon. The workflow verifies it with `docker info` and pre-pulls
  `postgres:18-alpine` before the reviewer starts: without that, a runner change would surface as
  "tests failed" and produce a false P1 instead of an honest tooling error.

The review procedure itself lives in [.github/skills/pr-review](.github/skills/pr-review/SKILL.md),
not in the workflow's prompt. Change the skill to change how reviews are done.

## Non-negotiable rules

1. **No package versions in any `.csproj`.** Versions live only in
   [Directory.Packages.props](Directory.Packages.props). Add a `PackageVersion` there,
   then reference the package without a version.
2. **`ForgeFleet.Contracts` stays dependency-free.** No `PackageReference`, no logging,
   no HTTP, no database. If you need a dependency, the code belongs in a host project.
3. **No secrets in the repository.** `appsettings.local.json` files are gitignored.
   Put local values in the owning project's `appsettings.local.json` (one file per
   project, only the keys that project needs) or in user-secrets; see
   [docs/dev-setup.md](docs/dev-setup.md). Never print a key, echo it in an endpoint, or
   log it.
4. **Services are stateless. Request state belongs in PostgreSQL** ([SPEC §7](SPEC.md#7-deployment-topology-and-sizing)).
   A service MUST be able to run as several instances behind a load balancer, so a field on a singleton, a `static`
   dictionary, `IMemoryCache`, or a `ConcurrentDictionary` of live state is a bug, not an
   optimization: the next request may land on another instance and see a different ledger.
   Persist to PostgreSQL and make each read-modify-write one transaction with the row locked.
   The only permitted in-process state is a cache that is *derivable* from the database and
   whose loss changes no decision — and even then, prefer not having one.
5. **The upstream model key never reaches an agent.** Agents get an opaque
   attempt-scoped token (SPEC LLM-01). Do not shortcut this "just for the PoC".
6. **Security properties are not deferred.** SPEC §21: minimum security from day one.
7. **Do not silently substitute behavior.** An unsupported steering mode, capability,
   or action returns an explicit error (SPEC §16.3). Never downgrade quietly.
8. **A persistence row never crosses a service boundary.** A store interface returns a domain
   type, never the class EF maps to a table — map at the store's edge, in both directions. A
   handler that receives a `*Record` depends on the schema, so a column rename becomes an
   endpoint change. SPEC §10.
9. **A field's type, key, and index are part of the contract.** A key this platform mints is
   `bigint`; an external identity stays `varchar`; the migration, the EF mapping, the domain
   value, and the wire shape agree. A foreign key is declared when a child cannot outlive its
   parent, and a filtered or composite index is declared when a concurrency rule depends on it
   (SPEC §11.3, §16.4) — an index is a correctness guarantee, not a speed hint. A migration that
   reshapes a column recreates the indexes and constraints that referenced it, and one that adds
   a required column backfills before it tightens. SPEC §10.

## Domain rules that are easy to get wrong

These are implemented in `Contracts` and enforced by tests. Consult the code rather than
re-deriving them. Read this list as the summary; open the linked ADR only when you are about
to change that rule.

- **An identifier is `long` only when this platform mints it.** `RunId`, `ProjectId`, and `TaskId`
  are database-generated `bigint` identities: this repository assigns them and only ever compares
  them, and task intake is what mints a `TaskId`. `AttemptId` and `AgentId` stay `string` because
  they are **external identities** — the correlation key the LLM Gateway mints as its grant-ledger
  key and an `AgentDefinition` CRD object name. `agent_runs.TaskId` is the minted `bigint`, with a
  composite foreign key to `(TaskId, RequirementsRevision)`, so a run is bound to the revision it
  executes and snapshots that revision's instruction, repository URL, and branch. Do not convert an
  external id to an integer to "speed up indexing": a `varchar(200)` and a `bigint` are indexed by the
  same B-tree, so the only thing a conversion buys is a second mapping and a broken cross-service key.
  SPEC §10, [ADR-0030](docs/adr/0030-project-binding-and-scoped-run-reads.md).

- **State transitions** are a closed table (SPEC §11.2). `AgentRun.TryTransition` returns
  `false` rather than throwing, so a duplicate delivery is a no-op, not a crash. A `Task` follows
  its own closed table (SPEC §11.1) through `Task.TryTransition`, and the store — not an endpoint —
  is what refuses an edge that table does not permit.

- **A task revision is immutable.** `control_plane.task_revisions` is keyed by
  `(TaskId, RequirementsRevision)`; a changed instruction is a new row at the next number, and the
  current revision is the highest number for the task. Never update a revision to "revise" it.
- **`Outcome` and `CleanupStatus` are separate from `State`** on purpose: a run can be
  `Finished` while cleanup is still `Failed` and retrying.
- **`Paused` accepts steering but not ordinary LLM work.** A paused run has confirmed
  cessation of new turns.
- **Steering is rejected once `Finalizing` begins.** `Kill` outranks everything except a
  terminal run (SPEC §9.1).
- **Budget thresholds use committed usage** (actual + outstanding reservations), so an
  in-flight request cannot slip past a limit unnoticed.
- **Unknown usage is never treated as free.** It is held at the reserved amount and
  surfaced through `UnknownInputTokens` / `UnknownOutputTokens`.
- **Budget arithmetic is a pure function over an immutable snapshot.** `RunBudgetState`
  returns a new state from `TryReserve`, `ReleaseReservation`, `RecordUsage`,
  `ChargeReserved`, and `Settle`; the store persists it. Do not add mutable accounting back
  onto a long-lived object — that is how two instances end up disagreeing.
- **A reservation lives on the claim that holds it, and the outcome decides its fate.** The
  amounts a request reserved are recorded on `llm_grant_claims`, so a crash between reserve
  and settle returns the budget when the claim is genuinely abandoned, exactly as the concurrency
  slot already does (ADR-0012, ADR-0015). `TryBeginRequestAsync` reserves and claims in one
  transaction; do not reintroduce a separate reserve call whose hold nothing can release.
- **A lapsed lease reclaims the slot, not the reservation.** A claim whose lease passes stops
  counting against the concurrency cap and cannot be renewed, but its row is not deleted and its
  budget is not returned until a second, longer deadline (`LapsedHoldDuration`) passes: the
  request may still be running and may still settle, and releasing early is the under-count in
  issue #15 (ADR-0017). The invariant is that a reservation is released only when nothing can
  later report usage for it.
- **Settle, charge, and release are three different outcomes.** Settling reconciles a claim
  against usage the provider reported. Charging spends the reservation as actual for a call
  the provider was handed but did not answer — a client cancel or a transport failure — because
  the reservation is the only evidence of cost (ADR-0016). Only a request that never reached
  the provider is released as unused. Never `Settle(null, null)` a forwarded request: that is
  the cancellation under-count issue #12 fixed.
- **The finalization reserve is reachable only through the finalization credential.** An attempt has
  two credentials over one ledger: the ordinary token the agent holds, which cannot touch the reserve,
  and a finalization token the operator mints on the transition, which can. The scope is on the
  credential row, never on the request, so an agent cannot raise its own ceiling; a finalization mint
  attaches to the existing grant row rather than opening a second one, so both credentials reserve from
  the same budget counters (ADR-0018).
- **The request allowance is per credential; the attempt total is one ceiling.** The request counter
  and its allowance live on `llm_grant_credentials`, so a finalizing run can still spend its own
  requests after ordinary work exhausted the ordinary cap — which is the soft-limit path the spec
  names. `llm_grants.RequestLimit` is recomputed as the sum of the credentials' allowances and checked
  in the same locked claim transaction, so ordinary plus finalization cannot exceed the attempt's
  ceiling. A finalization mint's `RequestLimit` is its own allowance; it takes effect rather than being
  discarded (ADR-0019).
- **A GitHub installation token is sealed, because GitHub only revokes a token you present.** `control_plane.agent_runs`
  keeps `GitHubTokenCiphertext` + `GitHubTokenExpiresAt`: AES-256-GCM under a key from configuration, never the
  plaintext, never in an event, an audit row, or a log. This is the one deliberate exception to ADR-0026's
  "the raw token is never persisted" — the Gateway can revoke by attempt id, GitHub cannot — and it exists so a
  release, a `Kill`, or the reconciler on another instance can withdraw the token before its hour is up
  ([ADR-0039](docs/adr/0039-installation-token-sealed-at-rest.md)). `Finalizing` deliberately keeps repository
  access because the agent still pushes its branch; the LLM scope is revoked there, the GitHub one is not.

- **`Starting → Running` is the Supervisor's fenced report, and the only caller of the edge.** A run that reports
  started has left the state an expired lease may requeue, so the deadline reconciler ends it instead of stranding
  it; a repeat report is idempotent and a stale epoch is `409`. The report appends no event (no vocabulary name), the
  fourth such gap [ADR-0023](docs/adr/0023-durable-agent-event-log.md) records ([ADR-0029](docs/adr/0029-supervisor-fake-runtime-adapter.md)).
- **A delivery that the adapter confirmed may move `Delivered → Applied` directly.** With an adapter the confirmation
  arrives with the hand-over; `Acknowledged` is reserved for "received, not yet handed over", which is the
  no-adapter case. A `Failed` delivery is retried unless its error code is permanent
  (`RuntimeErrorCodes.PermanentCodes`), in which case the pull stops offering it.
- **A delivery is a row per command per epoch, advanced only through its table.** `control_plane.command_deliveries`
  is keyed by `(CommandId, LeaseEpoch)` and written when a command first becomes deliverable, not at
  submit time, so `Accepted` (persisted) and `Delivered` (handed over) stay distinct. The store composes
  `CommandDelivery.TryAdvance`; it never re-derives an allowed move. `Delivered → Delivered` is the one
  at-least-once redelivery edge and it counts a retry
  ([ADR-0022](docs/adr/0022-command-delivery-pull.md)).
  The pull reads the command table, not the event log: the log is a mixed-event history, while `Sequence` is
  already a per-run cursor.
- **An event is a row, written with the change it describes, ordered per run.** `control_plane.agent_events`
  is the one durable history — the outbox was retired into it ([ADR-0023](docs/adr/0023-durable-agent-event-log.md)).
  `Sequence` is a per-run stream, dense from 1 at the write and unique by index, so ordering is the
  write's property, not a timestamp's. Retention may later delete a prefix and leave a gap; it never
  renumbers a survivor, and the pruned high-water mark keeps the next append above it (ADR-0042). Every writer appends through `AgentEventLog.Append` in the same transaction as its state
  change: an event without its change, or a change without its event, is the bug — except the
  `Starting → Pending` lease requeue, worker registration, and recording a run's `WorkspaceId`, none of
  which has a vocabulary name in the per-run stream it would have to join; the two gaps are recorded in
  ADR-0023 and the third in ADR-0028. `Source` distinguishes
  `Observed` (the platform's own record) from `SelfReported` (an agent's claim, never proof of state) —
  a consumer uses `AgentEvent.IsAuthoritative`. A command submission takes `SELECT … FOR UPDATE` on the
  run row, so it serializes with a claim or a pull rather than racing their sequence; a sequence
  collision can still arise only from a writer that appends without that lock (for example, a lease
  expiry ending in another transaction), and presents as a unique violation or a deadlock — either is an
  ordinary retry (`AgentEventLog.IsSequenceCollision`), not a fault. The log is bounded by the event
  retention policy ([ADR-0042](docs/adr/0042-event-retention-by-run-age.md)): a periodic sweep deletes
  events of finished runs older than the configured window, `CredentialRevoked` is exempt by default,
  and a pruned run keeps its original sequences and reports `historyExpired` rather than an empty list.
- **A worker is a row, and readiness is judged on every read.** `control_plane.workers` is keyed by
  `WorkerId`, so re-registration refreshes rather than duplicates and a restart is not a new worker.
  `Worker.IsReadyAt` / `ReadinessAt` is the one readiness predicate the Control Plane and the Worker
  share; a non-positive timeout throws. A heartbeat moves liveness and never changes the declared
  state — only a fresh registration sets `Ready` — and `Unready` is refused as a registration state
  because it is the platform's verdict, then kept sticky against a refresh, a heartbeat, **and a
  deregister/register cycle** — deregistration tombstones the row rather than deleting it, so the
  refused party cannot clear it. Nothing writes `Unready` yet; it waits for the registration reconciler. Expiry is the
  trigger, not a sweeper: a stale registration stops being ready by the passage of time, and a lease
  claim from an unknown, draining, unready, or stale worker is `409` rather than served
  ([ADR-0025](docs/adr/0025-worker-registration-and-readiness.md)).
- **A lease is a row, and the run carries the fence.** `control_plane.leases` has a filtered unique
  index on the live grant (`"EndedAt" IS NULL`), so at most one lease per run is a database
  guarantee; `Lease.CheckWrite` is the one fencing predicate both sides use. Expiry is the trigger,
  not a sweeper: every lease operation ends lapsed leases in its own transaction
  ([ADR-0021](docs/adr/0021-lease-lifecycle-and-expiry.md)).
- **`Starting → Pending` exists for one case.** A lease that ends before any work began requeues the
  same run at a higher epoch; a run past `Starting` is never moved back. Do not reuse the edge for
  anything else (SPEC §11.2, §11.3).
- **A store operation that reads then writes is one atomic call.** `IGrantStore` exposes
  `TryBeginRequestAsync` rather than a getter and a setter, because a caller composing two
  calls cannot be atomic across processes.
- **`Accepted` means persisted, not executed.** `Applied` means the adapter applied the
  instruction, not that the agent complied.

## Working with the database

These are the rules an implementer is most likely to break, because the breakage compiles and only
shows up as a schema drift, a missing index, or a caller that now depends on a column name.

- **Map at the store edge.** A store method takes domain values (or a purpose-built request) and
  returns domain values — `AgentRun`, `Project`, `AgentEvent`, or a `Result` record that says what
  happened. It never returns `AgentRunRecord`, `CommandRecord`, or any other EF class. The row is
  private to the store; an endpoint or a handler that needs a field reads it from the domain value.
- **Types are the schema contract.** Use `long` for a key this platform mints (`RunId`, `ProjectId`,
  `TaskId`) and `string` for an external identity (`AttemptId`, `AgentId`); `agent_runs.TaskId` is the
  minted key, bound with `RequirementsRevision` to the immutable revision the run executes. The
  migration, the EF property, the domain value, and the DTO must all agree. A `string`-typed `long` at
  one boundary is an untested conversion waiting to fail.
- **Declare the keys and indexes the queries and rules need.** A child that cannot outlive its parent
  gets a foreign key; a concurrency rule gets the index that makes it a database guarantee (the
  filtered unique index on a live lease, the unique `(RunId, Sequence)` on events), and the index's
  column order matches the query's `ORDER BY` so paging does not sort in memory.
- **Migrations are reversible in the sense that matters.** Adding a required column backfills before
  it tightens; reshaping or dropping a column recreates the indexes and constraints that referenced
  it; and the migration is tested against a database that already holds rows, not only an empty one.
- **A closed vocabulary is a `Contracts` constant, not a lookup table.** `AgentEventNames`,
  `AgentCommandType`, `AgentRunState`, and the other closed sets are `string`/enum columns with the
  vocabulary in code, because the compiler then rejects a name that is not in the set and the wire
  value stays readable (`"RunFinished"`). A `TypeId` foreign key would turn the vocabulary into data:
  a writer could insert an id outside the set, a reader could no longer `switch` exhaustively, and the
  API would need a join to say what an event is. Introduce a lookup table only when a *measured* need
  — cross-run filtering or aggregation over a large table — justifies it, and change
  [SPEC §10](SPEC.md#10-data-model) first. The vocabulary is tracked by
  [§27](SPEC.md#27-contract-status), which a database cannot be verified against.
- **A table holds facts, not the platform's own name for a fact.** The same test decides both this and
  the rule above: if the value is a fixed part of the contract, it belongs in `Contracts`; if it is
  something a caller supplies or that changes at runtime, it is a row.

## When adding a feature

1. Find the requirement ID in SPEC.md and cite it in the code comment where the rule
   lives.
2. Put shared vocabulary and invariants in `Contracts`, with tests.
3. Put I/O in the owning host project.
4. Update the §27 status table **only** when the behavior is actually tested.
5. Write an ADR in [docs/adr](docs/adr) only for decisions the criteria in
   [the ADR policy](docs/adr/README.md#when-to-write-one) admit. If a decision would contradict
   SPEC, propose the SPEC edit instead of writing the ADR — SPEC changes first. Supersede, do not
   rewrite, prior ADRs.

## Design principles

Follow **SOLID**, **DRY**, and **KISS**. They are the default, not an optional style
preference.

- **Single responsibility.** One reason to change per type. `RunBudget` does accounting,
  `AgentRunTransitions` owns the transition table — do not grow a type into a second job
  because it is convenient.
- **Open/closed.** Extend behavior through the adapter boundary
  ([`IAgentRuntime`](src/ForgeFleet.Contracts/Runtime/IAgentRuntime.cs)) and advertised
  capabilities, not by editing every caller of an existing type.
- **Liskov substitution.** Any `IAgentRuntime` implementation must honour the documented
  contract, including returning an explicit rejection rather than silently substituting
  a mode (SPEC §16.3).
- **Interface segregation.** Keep interfaces narrow enough that an adapter can implement
  what it really offers. No adapter should be forced to stub a method it cannot support.
- **Dependency inversion.** Hosts depend on `Contracts` abstractions. `Contracts` depends
  on nothing — see rule 2 above.
- **DRY where the knowledge is shared, not where the code merely looks alike.** Duplicate
  a rule when two contexts genuinely differ; factor it out when a single change must
  reach both places. Copy-paste that must be edited in lockstep is the bug DRY prevents.
- **Keep it simple.** Choose the smallest design that satisfies the requirement and the
  constraints in this file. No speculative abstraction, no layer that exists only to pass
  a call through, no configurability nobody asked for. If a plain method or a closed
  table does the job, prefer it over a pattern. Complexity must be justified by a
  requirement — cite it when it is.

## Style

- File-scoped namespaces, 4-space indent, `var` where the type is apparent. Enforced by
  `.editorconfig`.
- Comment only what needs clarification — typically *why* a rule exists and which SPEC
  section mandates it. Do not narrate obvious code.
- Prefer `await` over blocking calls (`RunAsync`, not `Run`).
- No nested ternaries.
- **Do not use the null-forgiving operator (`!`) to silence a nullable that carries an invariant.**
  Pattern-match it (`is { } value`, `is Foo.Case c`) or make the type a closed result the compiler can
  discriminate, so the check is in the code. Two exceptions: an EF entity's `= null!` initializer, which
  is the framework convention for a value EF assigns on materialization, and a test asserting a case it
  built itself. Everywhere else, `!` on a domain or request member is a finding.
- **One type per file.** Each file declares exactly one top-level type, and its name
  matches the file name. Never group several enums, records, or classes in one file
  —
  split them, even when they are closely related. Nested types and private helpers
  inside a type are fine; multiple top-level types are not.

## Output: brief prose, full evidence

Written output — a chat reply, a report, a PR body — is read once by someone who already knows the
question. Cut everything that does not answer it.

- **Do not narrate what you are about to do.** "I'll start by reading the issue" is not information;
  do it. The same applies to a closing summary that repeats the steps.
- **One claim per sentence.** Short sentences. No preamble, no restating the question, no
  "Great question".
- **Three or more items is a list**, not a paragraph. A PR body section is one to three sentences or
  a bullet list.
- **Never pad to look thorough.** A two-line answer to a two-line question is correct.

This is brevity of *prose*, not of *evidence*. A rule reference, a `file:line`, a command and its
output, an acceptance criterion mapped to a test — those stay, however long. A finding without its
evidence is not short, it is unproven.

When asked to explain: answer in the main context if you did the work, because you hold the
conversation. If the answer needs more than eight files you have not opened, that is research — use
a search subagent and summarise the result.

## Cross-linking

Every document in this repository is reachable from every other document that depends on
it. When you write or edit a doc, link — do not just name.

- **Link outward, not inward.** A document links to what it depends on: its spec sections,
  the code it describes, and the ADRs that constrain it. Do not try to keep back-links in
  every other file; that rots immediately.
- **Never write a bare path in prose.** `src/ForgeFleet.Contracts` is a hint; a link is a
  destination. Same for SPEC sections: link `[§11.3](SPEC.md#113-leases-and-fencing)`
  rather than writing "SPEC §11.3".
- **Cite requirement IDs as links** the first time they appear in a section. After that,
  plain text is fine.
- **Every ADR** opens with the `Spec`, `Related`, and `Verification` rows in its header table,
  and links its own tests. Use [ADR-0001](docs/adr/0001-dotnet-modular-monolith.md) as
  the template.
- **Docs point at code; code points at spec.** Source comments cite the rule's spec section
  by number (a code comment cannot carry a working relative link — use `SPEC §11.2`), while
  docs carry real links.
- **Check before you finish.** Relative links must resolve from the file's own directory;
  SPEC anchors must match the generated heading anchors.

### Anchor format

SPEC headings become anchors by lowercasing, dropping punctuation, and hyphenating spaces.
`### 15.2. Gateway MUSTs (lifecycle accounting)` becomes
`#152-gateway-musts-lifecycle-accounting`. Numbers run into the next word with no
separator, which is the easy part to get wrong.

## Editor integration

`.vscode/tasks.json` provides `build` (default, warnings-as-errors), `build:fast`,
`test` (default), `format:verify`, `format:fix`, and `clean`.

`.vscode/launch.json` launches each host directly from `artifacts/bin/<project>/debug/`.
Those paths depend on `ArtifactsPath` in [Directory.Build.props](Directory.Build.props);
if you change the output layout, update the `program` fields too. Launch configs use
`Development` so `appsettings.local.json` loads, and set `cwd` to the project directory
because the file is resolved relative to it. Supply local keys per project in that
project's `appsettings.local.json` ([docs/dev-setup.md](docs/dev-setup.md)).

Terminal approval rules (`chat.tools.terminal.autoApprove`) are only read from **User**
settings, not workspace settings — a rule added here does nothing. Read-only inspection
(`cat`, `grep`, `sed -n`, `awk`, `git diff`) is pre-approved at user level so a reading phase
does not stall on a prompt; mutating commands (`git push`, `gh pr merge`, `rm`, `sudo`) are
explicitly set to ask.

## Custom agents

Four roles have their own agent definitions under [.github/agents](.github/agents). The preferred
model for each lives in the agent body and in the table below, not in frontmatter — see
[portability](#portability) for why.

| Agent                                                            | Preferred model                                                  | Use                                                                                                                          |
| ---------------------------------------------------------------- | ---------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------- |
| [Implementer](.github/agents/implementer.agent.md)               | `deepseek-v4.1-flash:cloud`, fallback `minimax-m3.1-flash:cloud` | Writes and changes source, tests, migrations. Owns the design-then-edit loop and the build/test gate.                        |
| [Scribe](.github/agents/scribe.agent.md)                         | `glm-5.3-flash:cloud`, fallback `mimo-v2.6-flash:cloud`          | Maintains ADRs, guides, and cross-links. Has no rights outside Markdown.                                                     |
| [Reviewer](.github/agents/reviewer.agent.md)                     | `deepseek-v4.1-pro:cloud`, else `deepseek-v4.1-flash:cloud`      | Runs the [PR review skill](.github/skills/pr-review/SKILL.md). Read-only: reports findings, never edits.                     |
| [Solution Architect](.github/agents/solution-architect.agent.md) | `deepseek-v4.1-pro:cloud`, else `deepseek-v4.1-flash:cloud`      | Decides whether an issue is one PR or several, and returns the slices with their dependency edges. Read-only: files nothing. |

The main agent may run any of them as a subagent — the architect before a large issue is filed, the
implementer for a bounded code change, the scribe after behaviour settles, the reviewer before a
merge. Each body carries only the role-specific loop and points at [AGENTS.md](AGENTS.md) rather than
restating it.

**Do not rely on inheritance.** Under Copilot CLI a custom agent run as a subagent does **not** follow
`AGENTS.md` by default; only an agent selected for the session itself does. A delegation that assumes
inheritance is a delegation to a model that has not read the authority order, so every agent body
names [AGENTS.md](AGENTS.md) as binding and tells the role to read it before acting.

The client-side opt-in is Copilot CLI's `include-custom-instructions: true` frontmatter key, which
keeps repository instructions in effect for that agent as a subagent. It is **not** set in this
repository: it is a Copilot CLI key, and these files must also load under the editor and the GitHub
Copilot harness ([Portability](#portability)). Set it in a personal copy of an agent if you delegate
under Copilot CLI and want both guarantees.

### Frontmatter is checked in CI

The `name`/`description`/`tools` block is YAML, and nothing else parses it at build time: an unquoted
`: ` inside a plain `description` makes the whole file a parse error, which the editor and GitHub
report as a broken agent or a skill that does not load. `scripts/ci/check-frontmatter.rb` parses every
`.github/agents/*.agent.md` and `.github/skills/*/SKILL.md`, checks the required keys, the tool
aliases below, and that a skill's `name` matches its directory. CI runs it in the required "Build,
test, format" job, before restore.

What it does not prove: that the client discovers the file. Discovery is a client property — a
successful CI review proves the CI prompt's path works, not that a skill appears in your client's
list. Check discovery in the client you use.

```bash
ruby scripts/ci/check-frontmatter.rb
```

### Reasoning levels

`ollama.thinkingLevels` in the DOTNET profile binds a thinking effort to a model id, because the
provider default is expensive: on a 7-rule task the same model emitted **15,340 tokens at the
default and 397 at `low`**, with identical rule coverage and 47.8 s → 3.1 s. The measured floors:

| Model                         | Level    | Evidence                                                    |
| ----------------------------- | -------- | ----------------------------------------------------------- |
| `deepseek-v4.1-flash`         | `low`    | score 1.00; `off` is faster still but the margin is thin    |
| `glm-5.3-flash`               | `low`    | score 1.00 at 347 tokens / 1.4 s; `off` drops a rule (0.86) |
| `deepseek-v4.1-pro`           | `medium` | a reviewer benefits from reasoning; not yet benchmarked     |
| `mimo-v2.6-flash`             | `low`    | fallback for bulk doc work                                  |
| `minimax-m3.1-flash`          | `low`    | 124 s at default for a task deepseek does in 55 s           |
| `glm-5.3`, `nemotron-3-ultra` | avoid    | 260 s and 219 s for that same task                          |

Treat `low` as the default floor here and raise it only for a role whose job is finding what a test
misses. Re-measure before adding a model: the level a provider honours is not portable between
models, and `medium` was *slower* than default on two of the three tested.

### Portability

Two constraints keep the files portable across harnesses:

- **`tools` uses the [tool aliases](https://docs.github.com/en/copilot/reference/custom-agents-configuration#tool-aliases)**
  `execute`, `read`, `edit`, `search`, `agent`. The per-client names (`bash`, `view`) are rejected
  when the editor validates against the GitHub Copilot harness.
- **`model` is left unset.** The GitHub Copilot harness refuses ids from local providers (`…:cloud`),
  so a pinned model breaks the file for that harness. The preferred model lives in this table and in
  the agent body; pick it in the model dropdown when you start the session.

A pinned `model:` is still fine on a machine that only ever uses a local provider — add it there if
you never validate against the Copilot harness — but it is not worth the split file.

Two rules keep delegation from costing more than it saves:

- **Delegate a bounded unit of work, not an open question.** A subagent that must rediscover
  the repository re-reads what the parent already read.
- **Never delegate the edit you already diagnosed.** Writing the change yourself is cheaper
  than describing it to another model.

## Planning the next work

[.github/skills/project-manager](.github/skills/project-manager/SKILL.md) is the planning procedure:
read [§21](SPEC.md#21-roadmap) and [§27](SPEC.md#27-contract-status) against the code, then write each
issue as a **user story** (`As a <role>, I want …, so that …`) with observable acceptance criteria.
**Planning and filing are separate requests**: a plan is a ranked draft in the session, and nothing
reaches GitHub until the user asks for it to be filed. A filing creates every issue first, records each
number before the next command, then applies the project, priority, and dependency fields and reads
them back — so a partial failure resumes from those numbers instead of filing the set twice.

Ordering lives only in the issue view: the milestone and GitHub's native issue dependencies.
`gh issue create` takes `--blocked-by`; `gh issue edit` takes `--add-blocked-by`. For a batch,
`POST /issues/{n}/dependencies/blocked_by` takes the blocker's database `id` and a typed `-F`. A
dependency means the blocked issue cannot be *finished* without the blocker — not that two issues
touch the same files. There is no "why this is next" section and no prose "Blocked by" list: both
duplicate a field and go stale.

Every issue carries the fields its view shows — type, milestone, labels, project, and priority where
the board has one — set at creation with `gh issue create` and the GraphQL field mutation the skill
documents. A blank field is an unfinished ticket.

**Size the work before filing it.** If an issue may not fit one pull request — more than two `src/`
projects, or roughly ten new types — start the
[Solution Architect](.github/agents/solution-architect.agent.md) with the draft, the SPEC sections it
cites, and the code paths it touches, then file one issue per slice it returns. If it returns
`INSUFFICIENT CONTEXT`, supply what it names and ask again; that answer is not a `ONE PR`. The
architect owns the counting method and the split rules; do not restate them here. An invariant keeps
the work in one issue however large it is: never split a transitions table, one transaction, one
fencing predicate, or one budget rule to hit a file count.

## Reviewing a pull request

[.github/skills/pr-review](.github/skills/pr-review/SKILL.md) is the review procedure in both modes:
run or reuse the same gate as CI, trace every claim in the PR body to a test that would fail without
the change, probe the paths the tests do not cover, and post in the mode's shape — one review plus
inline threads locally, one edited status comment in CI. The body it reviews is
[the pull request template](.github/pull_request_template.md): a PR whose acceptance criteria are not
mapped to tests is incomplete, not merely terse.

A reviewer is **read-only**. It does not edit, fix, commit, stage, or push anything — not the defect
it found, not its test, not a typo in the doc under review. The branch is left exactly at the PR head,
and any probe used to prove a finding runs in a throwaway worktree at the reviewed SHA, so the tree
under review is never written. Fixing is a separate task for whoever owns the change.
