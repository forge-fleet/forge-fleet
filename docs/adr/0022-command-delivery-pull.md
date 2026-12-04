# ADR-0022: Command delivery to the worker — a pull over the command table, fenced by the lease

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                           |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                                                                                                                                                      |
| **Date**         | 2026-12-04                                                                                                                                                                                                                                                                                                                                                                                                                |
| **Spec**         | [§10 Data model](../../SPEC.md#10-data-model) · [§11.3 Leases and fencing](../../SPEC.md#113-leases-and-fencing) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.4 Delivery and reconciliation](../../SPEC.md#164-delivery-and-reconciliation) · [§16.11 Events](../../SPEC.md#1611-events-and-observability) · [§25 Open decisions](../../SPEC.md#25-open-decisions-and-adr-backlog) |
| **Related**      | [ADR index](README.md) · [ADR-0003](0003-development-jwt-authentication.md) development auth · [ADR-0004](0004-postgresql-storage.md) storage and outbox · [ADR-0007](0007-command-application-layer.md) command applier · [ADR-0011](0011-stateless-services-and-grant-persistence.md) stateless services · [ADR-0021](0021-lease-lifecycle-and-expiry.md) leases and fencing                                            |
| **Verification** | [CommandDeliveryTests](../../tests/unit/ForgeFleet.Contracts.Tests/CommandDeliveryTests.cs) · [CommandDeliveryEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/CommandDeliveryEndpointTests.cs) · [PostgresCommandDeliveryStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresCommandDeliveryStoreTests.cs) · [WorkerLoopTests](../../tests/unit/ForgeFleet.Worker.Tests/WorkerLoopTests.cs)  |

## Context

[§16.4](../../SPEC.md#164-delivery-and-reconciliation) step 1 — "the Control Plane checks access,
validates the command, and atomically persists it with an outbox event" — was implemented with an outbox
that [ADR-0023](0023-durable-agent-event-log.md) has since replaced with the event log. Steps 2–6 had
nothing beneath them: nothing read the command stream, so `Accepted` was permanently the end of the
story, [LC-01](../../SPEC.md#202-lifecycle-lc) could not pass, and the delivery statuses
[§12.3](../../SPEC.md#123-control-plane-api--agent-runs) names were unreachable strings. The
`CommandDelivery` type existed in `Contracts` with a tested transition table and was written nowhere.

Three questions had to be answered, and none is answered by the spec text:

1. **Where does a pull read from — `commands` or the event log (then the outbox)?** The issue names this as one decision, the
   same one [#10](https://github.com/forge-fleet/forge-fleet/issues/10) left open.
2. **What does "at-least-once with a cursor" mean for a command already handed over?** A worker that
   loses the response asks again; the answer must be a redelivery, not a second side effect.
3. **How are two workers of one run kept apart?** [§11.3](../../SPEC.md#113-leases-and-fencing) says a
   stale epoch is refused, but a delivery endpoint is a new fence-consulting path.

[§25](../../SPEC.md#25-open-decisions-and-adr-backlog) records "command transport Controller ↔ Supervisor
(polling, stream, mTLS)" as open. **This ADR settles the cloud ↔ worker half only.** The Controller ↔
Supervisor half — how a received command reaches the runtime — remains open, as does mutual TLS.

## Decision

### The pull reads the command table, not the event log

The pull source is `control_plane.commands`, filtered by run and by what has already been delivered. The
event log ([ADR-0023](0023-durable-agent-event-log.md); formerly the outbox) is written as before but not
drained here.

The reason is that the two tables are shaped differently. The event log carries **every** event — run
lifecycle, budget, checkpoints, commands — so a consumer must filter by event type to find commands, and
its rows are a per-run history rather than a queue of work. The command table already has, natively, the
two things a cursor pull needs: a per-run monotone `Sequence`, unique within the run, and the command body
itself. Draining the event log would mean reconstructing a cursor over a log that the command table
already provides. The event log is still written on every transition, so a history consumer is
unaffected; it just is not the delivery transport.

### A delivery is a row per command per epoch, advanced only through the contract

`control_plane.command_deliveries` holds one row per `(CommandId, LeaseEpoch)`, carrying exactly the
fields [§10](../../SPEC.md#10-data-model) names: `Status`, `Attempt`, `DeliveredAt`, `AcknowledgedAt`,
`Result`, `ErrorCode`. A row is written **when a command first becomes deliverable to a worker**, not at
submit time, which is what keeps `Accepted` (persisted) and `Delivered` (handed over) distinct — the
distinction [§12.3](../../SPEC.md#123-control-plane-api--agent-runs) draws in its first sentence.

The store never re-derives which moves are legal. It calls `CommandDelivery.TryAdvance` and reports that
verdict; [ADR-0007](0007-command-application-layer.md) made the same choice for command application. One
transition was added to the table to express at-least-once: `Delivered → Delivered`, a redelivery that
increments `Attempt` and refreshes `DeliveredAt`. That is the retry counter the field exists for and does
not claim idempotency. `Acknowledged → Delivered` is still refused, because a worker that has the command
owes an outcome rather than another copy.

### Cursor, epoch, and expiry on the pull

`GET /v1/workers/{workerId}/runs/{runId}/commands` takes `leaseId`, `leaseEpoch`, `afterSequence`, and an
optional `max`:

- the lease, its epoch, and the cursor are each **required**; a missing epoch would accept a call that
  never presented the fence, and a missing cursor would silently replay the whole stream;
- the server returns `nextSequence` and `hasMore`; an empty batch with `hasMore: false` is a normal `200`,
  so a worker can long-poll without an error path;
- the cursor advances **only past a command this grant delivered**, so a command that could not be handed
  over is offered again rather than skipped;
- a command past its `ExpiresAt` is marked `Expired` and never handed over — the window is enforced on
  every hand-over, so a redelivery loop cannot outlive it;
- a command that already reached `Applied`, `Rejected`, or `Expired` in any epoch is never delivered again,
  so a successor worker does not redo completed work even when its cursor is zero.

The fence is consulted before anything is read. A wrong worker is `403` before the fence is reached (the
path's id must equal the token's subject); a stale epoch or a lapsed lease is `409` with the `fence` named
in the problem extension, and **nothing is returned**. A refused pull is not an empty batch, because an
empty batch would let a partition survivor keep polling a run it has lost.

### Reporting back is the same fence, and writes its event in the same commit

`POST /v1/workers/{workerId}/runs/{runId}/commands/{commandId}/acknowledgement` advances the row the
grant was delivered on. A wrong worker, stale epoch, a report for a command this grant never received, or
a move the table does not allow are each refused explicitly rather than applied. The row and its event
share one transaction: a delivery transition is not a fact until its event is recorded.

The event vocabulary of [§16.11](../../SPEC.md#1611-events-and-observability) has names for `Delivered`,
`Applied`, and `Failed`. `Acknowledged` has no core event name and is observed through inspection;
`Expired` is reported as `CommandFailed` with its status in the payload, because no `CommandExpired` name
exists. Adding names would be a spec change and is not made here.

### The worker pulls, acknowledges, and does not apply

`WorkerLoop` polls between heartbeats, advances its cursor only after an acknowledgement succeeds, and
reports `Acknowledged` / `Refused` — never `Applied`, because nothing applies a command yet. A fenced pull
drops the lease exactly as a fenced heartbeat does. An unreachable Control Plane leaves the cursor where it
was, so the next successful pull re-offers what was not acknowledged.

### What this is not

- **Not exactly-once.** At-least-once with a cursor is what [§16.4](../../SPEC.md#164-delivery-and-reconciliation)
  names; a duplicate is a redelivery of one row and one counted attempt.
- **Not the mutual-TLS channel.** Authentication is the Development JWT of
  [ADR-0003](0003-development-jwt-authentication.md); [§6.1](../../SPEC.md#61-what-runs-where) wants a
  mutual-TLS outbound channel, which is not implemented. The fence is enforced against whoever the
  Development scheme says the caller is, and that is a PoC gap, stated rather than implied.
- **Not execution.** No command reaches a runtime; the worker receiving and acknowledging is the correct
  output of this step, as acquiring a lease with no downstream action was the correct output of
  [ADR-0021](0021-lease-lifecycle-and-expiry.md).

## Consequences

- [§27](../../SPEC.md#27-contract-status) moves `CommandDelivery` from "not persisted" to persisted and
  delivery-tested, and the run API row gains the inspection route.
- The pull and the acknowledgement each lock the run then its lease — the order every lease-scoped write
  uses — so a worker's command traffic and lease traffic cannot deadlock. A pull's delivery rows, their
  events, and the locks they were decided under share one commit.
- Two polls for one run serialize on the run lock, so they cannot race two delivery rows into existence;
  the composite key makes the second an update to the same row regardless.
- A worker that loses its lease stops receiving commands without an operator doing anything: the fence
  refuses the pull and the loop drops the hold.
- Delivery history is kept per epoch and never deleted. Retention is not implemented and out of scope.

## Verification

`dotnet test ForgeFleet.sln`. Against real PostgreSQL through Testcontainers:

- `ASubmittedCommand_ReachesDelivered_ThenAcknowledged_ThenApplied_AsInspectionReportsEach` and
  `ACursorPastADeliveredCommand_ReturnsAnEmptyBatchRatherThanRepeatingIt` — the happy path and the cursor.
- `ARedeliveryAfterALostAcknowledgement_AnswersTheSameDeliveryRow_NotASecondOne` — one row, `Attempt == 2`,
  and one `CommandDelivered` event per hand-over.
- `AStaleEpoch_Is409_AndObservesNoCommands_TheFenceInTheNegative` and
  `AnAcknowledgementFromAStaleEpoch_Is409_AndDoesNotAdvanceTheDelivery` — removing `Lease.Write` from the
  path fails these.
- `ACommandThatExpiredBeforeDelivery_IsReportedExpired_AndNeverHandedOver` and
  `ADeliveredCommandPastItsWindow_IsNotRedelivered_AndIsReportedExpired` — expiry, before and after a first
  hand-over.
- `ASecondAppliedReport_Is409_...`, `AcknowledgingACommandThisGrantNeverReceived_Is409_...`,
  `AcknowledgingAStatusAWorkerDoesNotReport_Is400`,
  `AcknowledgingWithAnUnknownField_Is400_NotSilentlyIgnored` — the table and the request guards.
- At the store: `Pull_HandsOverOnOneRow_AndWritesTheDeliveredEventInTheSameCommit`,
  `Pull_ForcedOutboxFailure_LeavesNoDeliveryRow` (a trigger refuses the event and no row survives),
  `ASuccessorEpoch_IsHandedNoCommandThePreviousEpochAlreadyApplied`,
  `Pull_FromAWrongWorkerOrALapsedLease_IsRefused`,
  `Pull_SkipsARejectedOrFailedSubmit_SoTheWorkerNeverActsOnADecision`.
- `WorkerLoopTests`: `APulledCommand_IsAcknowledgedAsReceived_NotAsApplied`,
  `TheCursorAdvancesOnlyPastWhatWasAcknowledged`, `AFencedPull_DropsTheLease_...`,
  `AnUnacknowledgedCommand_IsPulledAgain_InsteadOfSkipped`, `NoCommandsArePulled_WhileNoLeaseIsHeld`.

What these tests do not prove: delivery against a real cluster, a real network partition, or a
multi-worker pool, none of which exist yet.
