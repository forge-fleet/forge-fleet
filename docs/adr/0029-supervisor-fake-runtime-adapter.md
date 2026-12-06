# ADR-0029: The Supervisor, a fake runtime adapter, and the start report

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                                                                                                                                                                                                                |
| **Date**         | 2026-12-05                                                                                                                                                                                                                                                                                                                                                                                                                                                                          |
| **Spec**         | [§11.2 AgentRun](../../SPEC.md#112-agentrun) · [§11.3 Leases and fencing](../../SPEC.md#113-leases-and-fencing) · [§11.4 Message trust](../../SPEC.md#114-message-trust) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.3 Steering modes](../../SPEC.md#163-steering-modes) · [§16.4 Delivery](../../SPEC.md#164-delivery-and-reconciliation) · [§16.7 Supervisor and runtime adapter](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) · [§20.2 LC-02, LC-09](../../SPEC.md#202-lifecycle-lc) · [§25 Open decisions](../../SPEC.md#25-open-decisions-and-adr-backlog) |
| **Related**      | [ADR index](README.md) · [ADR-0003](0003-development-jwt-authentication.md) auth · [ADR-0021](0021-lease-lifecycle-and-expiry.md) leases · [ADR-0022](0022-command-delivery-pull.md) command delivery · [ADR-0023](0023-durable-agent-event-log.md) event log · [ADR-0025](0025-worker-registration-and-readiness.md) worker readiness · [ADR-0028](0028-worker-workspace-reconciler.md) workspace |
| **Verification** | [RuntimeCapabilityTests](../../tests/unit/ForgeFleet.Contracts.Tests/RuntimeCapabilityTests.cs) · [CommandDeliveryTests](../../tests/unit/ForgeFleet.Contracts.Tests/CommandDeliveryTests.cs) · [FakeAgentRuntimeTests](../../tests/unit/ForgeFleet.Supervisor.Tests/FakeAgentRuntimeTests.cs) · [AgentSupervisorTests](../../tests/unit/ForgeFleet.Supervisor.Tests/AgentSupervisorTests.cs) · [SupervisorControlPlaneOptionsTests](../../tests/unit/ForgeFleet.Supervisor.Tests/SupervisorControlPlaneOptionsTests.cs) · [SupervisorLoopTests](../../tests/unit/ForgeFleet.Supervisor.Tests/SupervisorLoopTests.cs) · [SupervisorAcceptanceTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/SupervisorAcceptanceTests.cs) · [RunStartEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/RunStartEndpointTests.cs) · [PostgresCommandDeliveryStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresCommandDeliveryStoreTests.cs) · [WorkerLoopTests](../../tests/unit/ForgeFleet.Worker.Tests/WorkerLoopTests.cs) |

## Context

[SPEC §16.7](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net) defines `IAgentRuntime` and a Supervisor that
is "a small process inside the agent image, not a coding engine", but until this change nothing implemented the
adapter, and the Worker reported every command `Acknowledged` with a hard-coded `applied: false`. Three questions were
open and none is answered by the spec text:

1. **Who moves `Starting → Running`?** The lease grants `Pending → Starting` (ADR-0021). §11.2 permits
   `Starting → Running`, and an expired lease may requeue only a run still in `Starting`. Nothing called the edge, so
   a run that began work could not be distinguished from one that never did.
2. **What report does a command's delivery carry when an adapter exists?** The delivery table had
   `Delivered → Acknowledged → Applied` and `Delivered → Delivered`. With an adapter the confirmation arrives with the
   hand-over, not after a separate "received" report.
3. **How does the Worker stay free of a cluster dependency while an adapter exists?** The Supervisor runs where the
   adapter does, in the agent image; the Worker must not import `KubernetesClient` to reach it.

## Decision

### `Starting → Running` is a fenced report from the leaseholder, and it is the only caller of the edge

A new `POST /v1/workers/{workerId}/runs/{runId}/started` takes `{ leaseId, leaseEpoch }` and moves the run
`Starting → Running` through `AgentRun.TryTransition`, under the run-then-lease lock order every lease-scoped write
uses. A repeat for a run already past `Starting` is accepted and changes nothing, so an unconfirmed report is safe to
retry; a stale epoch or wrong worker is `409` and changes nothing.

This is the report [issue #34](https://github.com/forge-fleet/forge-fleet/issues/34) names as the thing that lets a run
leave `Running` again: once the run is past `Starting`, an expired lease ends it by the reconciler
([ADR-0027](0027-run-deadline-reconciler.md)) instead of requeueing it. `SupervisorAcceptanceTests` drives the whole
path — claim, report, `Running` through inspection, deadline, `Finished`/`Lost` — so a new way to get stuck would fail.

**No event is appended.** The per-run vocabulary in `AgentEventNames` has no name for "the runtime started", and
inventing one would be the silent substitution [§16.3](../../SPEC.md#163-steering-modes) forbids. This is the same
recorded gap as the `Starting → Pending` requeue in [ADR-0023](0023-durable-agent-event-log.md).

### A delivery may move `Delivered → Applied`, and a permanent refusal stops the retries

With an adapter, the Supervisor reports the adapter's confirmation straight after the hand-over, so the table gains
`Delivered → Applied`. `Acknowledged` stays reserved for the case with no adapter — received but not yet handed over —
which the Worker still reports when no dispatcher is configured.

A `Failed` delivery is retried, because a transient transport failure may succeed next time. An adapter refusal
carrying a code in `RuntimeErrorCodes.PermanentCodes` (an unsupported mode or command) cannot succeed on a retry, so
the pull stops offering it. The predicate and the SQL filter share one list, so a code cannot be permanent in one and
transient in the other.

### The capability predicate is one function, and an unsupported mode is a refusal

`RuntimeCapabilities.Supports(DeliveryMode)` is the one predicate that decides whether a mode is offered at all, and it
is the predicate an adapter consults before accepting an instruction. The Supervisor passes the mode through unchanged
rather than checking it, so the refusal is the adapter's to make and cannot become a silent substitution on the way:
a mode outside the declared set is `false`, not a mapping onto a neighbour, so `Immediate` cannot silently become
`Enqueue`.
The fake adapter advertises `Queueing` only, which makes an `Immediate` steer a genuine refusal: `SteerAsync` returns
`Rejected` with `RuntimeErrorCodes.UnsupportedDeliveryMode`, the queue log stays empty, the Supervisor reports
`Failed`, and inspection shows `CommandFailed` with that code. [LC-02](../../SPEC.md#202-lifecycle-lc) passes on the
negative case, not on a happy path that never exercised the refusal.

### The Supervisor is its own host; the shared Control-Plane clients are one library

The three HTTP clients the Worker used (lease, command delivery, registration) move into
`src/ForgeFleet.ControlPlaneClients`, so the Supervisor reuses them without compiling the Worker's `KubernetesClient`
dependency into the agent image. `src/ForgeFleet.Supervisor` is a `Microsoft.NET.Sdk.Worker` host with its own
`SupervisorLoop`: register, claim, start the adapter, report running, pull, apply, report, release. It fails closed at
startup when the Control Plane cannot be reached, exactly as the Worker does
([LC-09](../../SPEC.md#202-lifecycle-lc)).

The Worker keeps its own loop: it provisions the namespace and owns cleanup, but it does not start a runtime and does
not report the run started. Its report for a command is now the dispatcher's answer — `Applied`, `Failed` with a code,
or `Acknowledged` when no dispatcher is configured — instead of a constant.

### Abort cannot claim the provider stopped billing

`IAgentRuntime.AbortTurnAsync` returns `RuntimeAbort`, whose type has no way to say "billing stopped":
`ProviderMayStillBeBilling` is a constant `true`. Stopping a turn is not the same as stopping inference the provider
already began ([LLM-04](../../SPEC.md#151-functional-requirements)). A fake adapter's test asserts the distinction
rather than a success that implies spend has ended.

### What this is not

- **Not a Copilot adapter.** `FakeAgentRuntime` proves the Supervisor's contract — capability refusal, command
  application, reporting — and nothing about Copilot's semantics, which a separate PoC must verify on pinned versions.
- **Not the mutual-TLS channel.** The transport between Worker and Supervisor stays in-process here; the Controller ↔
  Supervisor half of [§25](../../SPEC.md#25-open-decisions-and-adr-backlog) and mutual TLS remain open.
- **Not execution in a Job.** No Pod is created and no command reaches a real engine.

## Consequences

- [§27](../../SPEC.md#27-contract-status) moves the `IAgentRuntime` row from "Designed" to a PoC adapter with a
  deterministic fake and an end-to-end acceptance test; the run-state row gains the fact that a Supervisor now moves
  `Starting → Running`.
- A new run-start report moves `Starting → Running` and appends no event; the gap joins the ones
  [ADR-0023](0023-durable-agent-event-log.md) records.
- `ForgeFleet.ControlPlaneClients` becomes the shared HTTP layer for both hosts. `ForgeFleet.Worker` no longer compiles
  the shared source files itself.
- The delivery table gains `Delivered → Applied`; the Worker's tests assert the hand-over to the adapter instead of
  `applied: false`.

## Verification

`dotnet test ForgeFleet.sln`. The tests that would fail without the change:

- `RuntimeCapabilityTests` covers each declared mode plus one undeclared, and that `PermanentCodes` is exactly the set
  `IsPermanent` accepts.
- `FakeAgentRuntimeTests`: an unsupported mode is rejected with the capability error and the queue stays empty; a
  supported mode is applied and queued; abort reports the turn stopped but never that billing stopped; a
  Supervisor-sourced and an agent-sourced event are distinguishable.
- `AgentSupervisorTests` and `SupervisorLoopTests`: a claimed run starts the adapter, reports running, and the steer is
  applied and reported; an unsupported mode ends the delivery `Failed` with the adapter's code and the queue stays
  empty; a refused start report stops the session and releases the run; an unconfirmable registration stops the
  Supervisor before it claims.
- `SupervisorAcceptanceTests`: claim → report → `Running`, then the reconciler ends it → `Finished`/`Lost`.
- `SupervisorControlPlaneOptionsTests`: the Supervisor reads `Supervisor:ControlPlane` and not `Worker:ControlPlane`, so
  the documented configuration starts the host. `SupervisorLoopTests.TheSupervisorHeartbeatsItsRegistration_OnTheConfiguredInterval`
  proves the registration stays live past one interval.
- `RunStartEndpointTests.AReportForARunMovedOutOfStartingBeforeAnyStart_Is409_...`: a repeat is accepted only when the run
  has a `StartedAt`; a run the reconciler moved out of `Starting` before any start is refused rather than reported
  running.
- `AgentSupervisorTests.TheAttemptToken_ReachesTheAdapter_...` and `Stop_EndsTheAdapterSession_...`: the attempt-scoped
  token reaches the adapter, and stopping a run ends the adapter session rather than only the Supervisor's dictionary.
- `RunStartEndpointTests`: the report moves the run, a repeat is idempotent, a stale epoch is `409`, a body without the
  epoch is `400`.
- `PostgresCommandDeliveryStoreTests`: a delivery failed with a permanent code is not redelivered, a transient one is.
- `CommandDeliveryEndpointTests`: `CommandApplied` is written `Observed` only for an `Applied` report, and a refusal
  writes `CommandFailed` with the adapter's code; `CommandApplied` is absent for a refusal.
- `WorkerLoopTests`: a pulled command is handed to the dispatcher and reported `Applied` when it confirms, `Failed`
  with the adapter's code when it refuses, and `Acknowledged` when no dispatcher is configured.
