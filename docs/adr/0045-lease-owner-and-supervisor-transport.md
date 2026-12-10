# ADR-0045: The Worker holds the lease; the Supervisor reaches the Control Plane through it

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| ---------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted; slice 4 (the bridge) implemented and tested                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| **Date**         | 2026-12-10                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| **Spec**         | [§6.2 What talks to what](../../SPEC.md#62-what-talks-to-what) · [§11.2 AgentRun](../../SPEC.md#112-agentrun) · [§11.3 Leases and fencing](../../SPEC.md#113-leases-and-fencing) · [§16.7 Supervisor](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) · [§16.8 Kubernetes lifecycle](../../SPEC.md#168-kubernetes-lifecycle) · [§20.2 LC-09](../../SPEC.md#202-lifecycle-lc) · [§27 Contract status](../../SPEC.md#27-contract-status)                                                                                                                                              |
| **Related**      | [ADR-0021](0021-lease-lifecycle-and-expiry.md) leases · [ADR-0029](0029-supervisor-fake-runtime-adapter.md) the Supervisor and its start report · [ADR-0041](0041-pi-rpc-runtime-adapter.md) the Pi RPC adapter · [ADR-0043](0043-pi-immediate-steering-extension-channel.md) the steering channel · [ADR-0044](0044-supervisor-is-a-separate-image.md) the Supervisor image · [ADR-0028](0028-worker-workspace-reconciler.md) the workspace reconciler · [issue #74](https://github.com/forge-fleet/forge-fleet/issues/74) · [issue #87](https://github.com/forge-fleet/forge-fleet/issues/87) |
| **Verification** | Slice 4 is implemented: `images/agent-pi/agent` is the agent-side app, `PiBridgeTransport` is the Supervisor side, `PiRpcAgentRuntimeBridgeTests` re-runs the adapter's protocol suite over the bridge, `PiBridgeContractTests` asserts loopback-only binding, the start-frame allowlist, and a refused start when the bridge is unreachable, and [`examples/pod-loopback`](../../examples/pod-loopback) proves the two-namespace shape with Docker. The Worker-side slices stay `Designed` in [§27](../../SPEC.md#27-contract-status).                                                         |

## Context

[Issue #87](https://github.com/forge-fleet/forge-fleet/issues/87) asked one question: when the Worker claims a lease and then creates the attempt Job, and the Supervisor also claims, whichever claims first leaves the run in `Starting` and the other can never claim it. Two things have changed since the issue was written, and a third was never true.

**The Supervisor is no longer inside the agent image.** [ADR-0044](0044-supervisor-is-a-separate-image.md) made it its own container, so the issue's phrase "the Job *is* the Supervisor" no longer holds: the Job is a Pod of two containers, one of which is the Supervisor.

**The two containers cannot simply keep the current adapter.** [ADR-0041](0041-pi-rpc-runtime-adapter.md)'s adapter spawns `pi` as a child and speaks JSONL over the child's stdin and stdout ([`PiProcessTransport`](../../src/ForgeFleet.Supervisor/PiProcessTransport.cs)). A separate container has a separate PID namespace, so it cannot hold those pipes; and Pi 1.8.0 has no listen or socket mode (`pi --mode rpc` is pipes only). The sidecar shape therefore cannot start Pi at all until the transport changes. That is a blocker for the vertical slice, not a wiring detail.

**Three sub-decisions are entangled and the issue only named one.** Who claims, how the Supervisor starts Pi, and how the Supervisor authenticates to the Control Plane are decided together or not at all: a claiming Supervisor needs its own credential, while an assigned Supervisor needs none if the Worker speaks for it.

### What constrains the answer

- **`Starting → Running` is a fenced report from the leaseholder.** [ADR-0029](0029-supervisor-fake-runtime-adapter.md) made the report the only caller of the edge, and the report is fenced by `(workerId = token subject, leaseEpoch, leaseId)`. A Supervisor that holds no credential cannot make it.
- **A run's claim mints its attempt credential.** The claim response carries the attempt token, the installation token, and the steer key ([ADR-0026](0026-control-plane-attempt-credential-lifecycle.md)). Whoever claims sees them first.
- **Nothing in `ws-per-attempt` talks to the cloud host directly** ([SPEC §6.2](../../SPEC.md#62-what-talks-to-what)). A same-Pod route to the Control Plane is inherited by the agent container, because NetworkPolicy is per-Pod and not per-container.
- **The Development JWT has no production issuer** ([ADR-0003](0003-development-jwt-authentication.md)). "The Control Plane mints a lease-scoped token" is, today, minting with a key that no production deployment has.

## Decision

### The Worker holds the lease, and the Supervisor never claims

The Worker claims `Pending → Starting` as it does today, provisions the namespace, creates the attempt Job, and keeps the lease for the whole run. The Supervisor is *assigned* a run; its claim branch is deleted, not gated. There is no second claimant to arbitrate, so the deadlock in the issue cannot occur rather than being avoided by a rule someone has to remember.

This rejects the "Supervisor claims and the Worker provisions on a signal" option. It would make the Worker react to a claim it cannot see, and it would put the attempt's credentials in the Supervisor's hands before the namespace exists to run it in. Its cost is that the Worker must create the Job, which is [#74](https://github.com/forge-fleet/forge-fleet/issues/74)'s scope.

### The Worker speaks for the Supervisor: one in-cluster control surface, no cloud credential in `ws-per-attempt`

The Worker exposes a control surface inside its own namespace, and the Supervisor reaches the Control Plane only through it. The Supervisor presents `(runId, leaseId, leaseEpoch)`; the Worker checks that tuple against the lease it *holds* and then makes the Control Plane call itself, with the Worker's credential. The calls are the four the Supervisor makes today: report started, pull commands, acknowledge a command, and the registration heartbeat the Worker already owns.

```mermaid
sequenceDiagram
    participant CP as Control Plane
    participant WC as Worker
    participant SUP as Supervisor
    participant AGT as Agent (Pi)

    WC->>CP: claim (worker JWT) → Pending → Starting
    CP-->>WC: lease + attempt token + installation token + steer key
    WC->>WC: create namespace, Secret, Job (2 containers)
    SUP->>WC: report started (runId, leaseId, epoch)
    WC->>CP: POST …/started (worker JWT, leaseId, epoch)
    WC-->>SUP: 200 Running
    SUP->>AGT: bridge: spawn pi, relay JSONL
    SUP->>WC: pull commands, acknowledge
    WC->>CP: GET …/commands, POST …/acknowledgement (worker JWT)
```

What this buys, and why it is the decision rather than an implementation choice:

1. **No exception to SPEC §6.2.** The only arrow out of `ws-per-attempt` is `→ platform:Worker`, the same class as the existing Agent → Workspace API arrow. The agent container cannot reach the Control Plane because nothing in the Pod needs to, so the NetworkPolicy is default-deny with one peer, and the same-Pod caveat the issue asked us to document has nothing to caveat.
2. **No new credential, and no new issuer.** The Worker already authenticates; the Supervisor holds a tuple, not a token. This is the only option that works with the Development issuer and remains correct when ADR-0003 is replaced.
3. **The fence is unchanged.** The Worker's credential is the leaseholder's credential by construction, and it forwards the `(leaseId, leaseEpoch)` the Supervisor presented. A Supervisor with the wrong epoch is refused *by the Worker* before a request leaves the cluster, and again by the Control Plane.
4. **One place can be wrong about who holds a run.** A lapsed lease is the Worker's to notice; there is no second loop with a second opinion.

The rejected options, and their cost:

- **Lease-scoped token minted at claim.** The most conventional answer, and the one the issue assumed. It requires a mint on a Development-only issuer, and it puts a Control Plane route in the attempt namespace that the agent inherits. It is the fallback if the Worker surface proves unworkable.
- **Handing down the Worker's full JWT.** Smallest code, and wrong: a compromised Supervisor could claim *other* runs, which the fence exists to prevent.
- **One container, two uids.** Keeps the pipes, and a cross-uid read of `/proc/<pid>/environ` fails, so it is not insecure. It does not remove the cloud route from the agent's Pod, it needs `CAP_SETUID`, and it reverses ADR-0044. Rejected in favour of the sidecar.

### Pi is driven over the Pod's loopback by a bridge inside the agent container

Containers in a Pod share a network namespace, so `127.0.0.1:<port>` reaches the agent container. The agent container runs a small bridge that starts `pi --mode rpc` as its own child and exposes exactly the adapter's protocol: one JSONL request per line in, one record per line out, correlated by the `id` field the adapter already sends. The Supervisor's `PiSession` keeps its job; only the transport beneath it changes from a child's pipes to a socket, behind [`PiTransport`](../../src/ForgeFleet.Supervisor/PiTransport.cs).

The bridge is the adapter's transport, not Pi's protocol, so it belongs to the Supervisor's repository. It listens on loopback only and is unreachable from another Pod. It ships as one role of the `@forge-fleet/agent` package in the agent container, beside the Pi steering extension ([ADR-0043](0043-pi-immediate-steering-extension-channel.md)); the two are separate process roles — the bridge is Pi's parent, the extension runs inside Pi — so the package shares the loopback constant between them without merging what they do. The bridge alone owns the start-frame allowlist and the process-group reaper; the extension imports only the constant.

### The attempt credentials reach the containers as files, not environment variables

The Worker creates one Secret per attempt and mounts it into both containers. The Supervisor reads the attempt token from its file when it writes `models.json`; the agent container reads the installation token the way its entrypoint expects it. This keeps [ADR-0039](0039-installation-token-sealed-at-rest.md)'s rule (never a literal in a Job spec, never in an image) and [ADR-0044](0044-supervisor-is-a-separate-image.md)'s rule (the Control Plane bearer token is a file, not an environment variable).

## Consequences

- **`SupervisorLoop` loses its claim branch.** It starts in assigned mode and refuses to start when no assignment was handed in. The claim path and its tests are deleted, not kept behind a flag: a code path nobody exercises is the defect the issue was filed about.
- **The Worker gains a control surface and a Job.** The surface is new code in the trusted domain, and it is the only new attack surface this decision adds. The Job creation is [#74](https://github.com/forge-fleet/forge-fleet/issues/74) and is a prerequisite, not part of this decision.
- **ADR-0029 is superseded in part**, not rewritten: its "the Supervisor claims a run" sentence becomes "the Supervisor is assigned a run", and its `Starting → Running` report is now made by the Worker on the Supervisor's behalf. The endpoint, the fence, and the idempotence are unchanged.
- **[SPEC §6.2](../../SPEC.md#62-what-talks-to-what) gains one arrow** — Supervisor → Worker inside the cluster — and keeps its "nothing in `ws-per-attempt` talks to the cloud host directly" rule with no exception text. The diagram change is part of the first slice.
- **[§27](../../SPEC.md#27-contract-status)** stays `Designed` for the Pod shape until the bridge and the Worker surface are tested against a fake Control Plane.
- **The adapter's external contract does not change.** `IAgentRuntime` still starts a session, steers, aborts, and reports; only the transport under [`PiTransport`](../../src/ForgeFleet.Supervisor/PiTransport.cs) moves. A second engine is unaffected.

## Verification

This ADR is a decision; each slice names the test that proves its half. Until the first lands, the Pod shape is `Designed`, and the existing `SupervisorLoopTests` keep passing against the current in-process shape.

- **Worker claims, Supervisor does not.** A test asserts a second claim for the same run is refused while the Worker holds it, and that the Supervisor's startup with no assignment throws rather than claiming. The lease-fence tests in `ForgeFleet.ControlPlane.Tests` cover the refusal; the Supervisor half replaces `SupervisorLoopTests`' claim cases.
- **The Worker speaks for the Supervisor.** A fake Control Plane observes exactly one client with the Worker's credential, and a Supervisor call with a stale epoch is refused before it reaches that client.
- **The bridge carries the adapter's protocol.** The existing `PiRpcAgentRuntimeTests` run against a scripted `pi` reached over the bridge instead of a pipe, so the framing, handshake, steering refusal, and process-tree reaping assertions are re-run, not rewritten. Implemented as `PiRpcAgentRuntimeBridgeTests`, a subclass of `PiRpcAgentRuntimeProcessTests` that changes only `ConfigureTransport`.
- **No cloud route from the attempt namespace.** A rendered NetworkPolicy test asserts the `ws-per-attempt` policies name the Worker peer and no cloud host, and a negative control removes the Worker peer and requires the render to fail.

## Slices this decision does not implement

Filed separately, in dependency order, because each is one pull request:

1. **Worker creates the attempt Job** — [#74](https://github.com/forge-fleet/forge-fleet/issues/74); the prerequisite.
2. **Worker control surface for an assigned run** — the four calls, the tuple check, and the fake-Control-Plane test.
3. **Supervisor assigned mode** — delete the claim branch, read the assignment, point its clients at the Worker surface.
4. **Pi bridge over Pod loopback** — **implemented** ([#124](https://github.com/forge-fleet/forge-fleet/issues/124)): the
   agent-side app at [`images/agent-pi/agent`](../../images/agent-pi/agent), `PiBridgeTransport` and
   `Supervisor:Runtime:Transport: Bridge` in the Supervisor, the re-run of `PiRpcAgentRuntimeTests` as
   `PiRpcAgentRuntimeBridgeTests`, and [`examples/pod-loopback`](../../examples/pod-loopback). The bridge is the default
   *transport* when configured, but the Supervisor still claims a run until slice 3, so a deployed Pod is not yet
   assigned-mode.
5. **Job template with both containers** — the Secret mounts and the NetworkPolicy peer.

Slices 2 and 3 change one contract together and are not split further; slice 4 was independent of them and landed on its own.
