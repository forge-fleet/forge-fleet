# ADR-0023: The durable event log — agent_events replaces the outbox

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                        |
| ---------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope); retention extended by [ADR-0042](0042-event-retention-by-run-age.md)                                                                                                                                                                                                                                                              |
| **Date**         | 2026-12-04                                                                                                                                                                                                                                                                                                                                                                                                             |
| **Spec**         | [§10 Data model](../../SPEC.md#10-data-model) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.11 Events and observability](../../SPEC.md#1611-events-and-observability) · [§19 Reliability, data, and operations](../../SPEC.md#19-reliability-data-and-operations) · [§27 Contract status](../../SPEC.md#27-contract-status)                                                      |
| **Related**      | [ADR index](README.md) · [ADR-0004](0004-postgresql-storage.md) storage and outbox · [ADR-0011](0011-stateless-services-and-grant-persistence.md) stateless services · [ADR-0022](0022-command-delivery-pull.md) command delivery pull · [ADR-0025](0025-worker-registration-and-readiness.md) worker registration · [SPEC §25](../../SPEC.md#25-open-decisions-and-adr-backlog)                                       |
| **Verification** | [AgentEventTests](../../tests/unit/ForgeFleet.Contracts.Tests/AgentEventTests.cs) · [AgentEventEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentEventEndpointTests.cs) · [PostgresAgentEventStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresAgentEventStoreTests.cs) · [PostgresAgentRunStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresAgentRunStoreTests.cs) |

## Context

[§27](../../SPEC.md#27-contract-status) recorded `Checkpoint` / `AgentEvent` as *"Designed — no type
exists yet"*, while the platform already behaved as if an event stream existed:
[`AgentEventNames`](../../src/ForgeFleet.Contracts/Events/AgentEventNames.cs) is a 15-name contract
that clients and tests match on, every command and lease write appended to `control_plane.outbox`,
and [§12.3](../../SPEC.md#123-control-plane-api--agent-runs) lists `GET /v1/agent-runs/{id}/events`
— an endpoint that did not exist. The outbox had **no reader**. There were therefore two histories
of one run — the outbox and the command rows — and no way to ask "what happened to this run, in
order", which is the artifact QA needs ([AC-09](../../SPEC.md#201-platform-ac)) and the input to the
[§16.11](../../SPEC.md#1611-events-and-observability) metrics.

Three questions were open and none is answered by the spec text:

1. **Does the outbox become the event log, get projected into one, or stay a separate dispatch
   queue?** Keeping two stores of one event that must be edited in lockstep is the copy-paste DRY
   warns about.
2. **What orders a run's stream?** A timestamp ties under two writers.
3. **What does "self-reported" mean, concretely, and how does retention work on a bounded disk?**

## Decision

### One store: `control_plane.agent_events` is the event log, and the outbox is retired

The outbox was, in shape, already an event log: one row per event, keyed by run, written in the same
transaction as the change it described, and read by nobody. It was missing exactly the two things
this work needs — a per-run order and a source — and it carried a `DispatchedAt` column for a
dispatcher that never existed.

Rather than keep the outbox as a *dispatch queue* and project it into a second history table, the
outbox **becomes** the event log:

- `control_plane.agent_events` is the one durable history. It is keyed by `EventId`, indexed uniquely
  on `(RunId, Sequence)`, and carries the [§10](../../SPEC.md#10-data-model) fields `Type`, `Source`,
  `OccurredAt`, `Payload`.
- `control_plane.outbox` is dropped in the same migration. Its rows are **projected first**, ordered
  per run by the outbox's monotone identity, so a run accepted before this change keeps its history.
  Every such row was written by the platform, so its projected `Source` is `Observed`.
- No dispatcher, no `DispatchedAt`, no second copy. A future consumer — an observability exporter,
  an SSE stream — reads `agent_events`; it does not get its own table.

This is the ADR-0022 pattern applied one table over: the pull reads `commands` because that table has
the cursor natively, and the event history reads `agent_events` for the same reason. The two tables
are *different facts* — commands are instructions and their delivery decisions; events are what
happened — so they are not duplicates of one another, but neither is the event log a projection of
the command table. The writers are the same transitions; the row that is *the history* is the event
row.

### The sequence is per run, assigned at the write, and unique by index

`Sequence` is a per-run stream, dense from 1 at the write, assigned by the writer. Ordering is therefore a
property of the write rather than of a timestamp two writers can tie, and the unique index on
`(RunId, Sequence)` makes "no two writers produce the same number" a database guarantee rather than
an application convention. Retention may later delete a prefix and leave a gap; it never renumbers a
survivor, and the pruned high-water mark keeps a later append above a deleted number (ADR-0042).
This is the same shape `commands` already uses.

Two kinds of writer share one run's stream: a command submission, and a lease claim or delivery
transition. A command submission takes the run's row lock (`RowLocks.LockRunAsync`) before it reads or
writes the sequence, so it serializes with a claim or a delivery pull rather than racing it — including
a submission the applier rejects, which still holds that lock. A collision can still arise from a
lease operation that appends to the run's stream in its own transaction without taking that lock, and
it presents in two shapes, both an ordinary retry, not a server fault:

- **Unique violation (`23505`)** on `IX_agent_events_RunId_Sequence` when the lock-less writer read the
  same free number and inserted after the winner committed.
- **Deadlock (`40P01`)** when a lock-less writer already holds part of what another writer needs while
  that writer holds the run row. PostgreSQL aborts one side with `40P01`.

`AgentEventLog.IsSequenceCollision` recognizes both, and **every** writer — submit, pull, acknowledge,
and claim — rolls back and retries once; a second collision is surfaced, because it would mean
something other than this known interleaving is wrong. Two tests reproduce the interleaving and fail
without the retry:
`PostgresLeaseStoreTests.Claim_ThatLosesTheEventSequenceToARejectedCommand_RetriesInsteadOfFailing`
(unique violation) and `PostgresCommandDeliveryStoreTests.Pull_ThatDeadlocksWithACommandSubmission_RetriesRatherThanFailing`
(deadlock).

### One state change emits no event, and that is recorded rather than hidden

Every writer above appends an event, with **one** exception: `PostgresLeaseStore.RequeueIfNeverStarted`
moves a run from `Starting` back to `Pending` and writes no event. This is reached from three places —
the expiry sweep, a heartbeat that finds the lease lapsed, and a release — and all three end the lease
and bump the run's `Version` without recording it, so `GET …/events` shows a `RunLeased` and then no
trace of the run returning to the queue.

The vocabulary in `AgentEventNames` has no name for a requeue, and adding one is a SPEC change
([AGENTS.md](../../AGENTS.md): the type names come from that one place, and a contract change goes to
the spec first). Rather than emit an event under an invented name — the silent substitution
[SPEC §16.3](../../SPEC.md#163-steering-modes) forbids — the invariant is stated narrowly: **every
transition a writer produces emits an event, except the `Starting → Pending` requeue, which has none
because the vocabulary has no name for it.** That narrowing is what [§27](../../SPEC.md#27-contract-status)
and the AGENTS.md rule now say, so the promise matches the code rather than contradicting it. It is the
one event an operator reading a stalled run's history would most want, so it is the leading candidate
for the next vocabulary addition.

Worker registration ([ADR-0025](0025-worker-registration-and-readiness.md)) is a **second** recorded
gap of the same kind. `control_plane.workers` is written by its own transaction and appends nothing
here, because this log is a per-run ordered stream and a worker belongs to no run; a synthetic run id or
an invented name would be the silent substitution [§16.3](../../SPEC.md#163-steering-modes) forbids.
`AgentEventNames` has no registration name, so none is emitted. That is stated in
[§27](../../SPEC.md#27-contract-status) too.

Recording a run's `WorkspaceId` when the Worker reports a created namespace
([ADR-0028](0028-worker-workspace-reconciler.md)) is a **third** gap of the same kind, and the same
reasoning applies: the vocabulary has no name for "the workspace was adopted", and inventing one would
be the substitution [§16.3](../../SPEC.md#163-steering-modes) forbids. The run's own cleanup steps do
append `CleanupCompleted`; only the adoption itself is silent.

So the invariant is: **every writer appends in its change's transaction except the `Starting → Pending`
requeue, worker registration, workspace adoption, and the Supervisor's start report, none of which has a
vocabulary name in a stream it belongs to.**

The Supervisor's start report ([ADR-0029](0029-supervisor-fake-runtime-adapter.md), `Starting → Running`) is a
**fourth** gap of the same kind and for the same reason: `AgentEventNames` has no name for "the runtime started",
and inventing one would be the substitution [§16.3](../../SPEC.md#163-steering-modes) forbids. The transition is
observable through inspection and through the run's later `AgentTerminated`/`RunFinished`, but the start itself
is silent.

### The event is written in the same transaction as the change it describes

Every writer appends through `AgentEventLog` on its own `DbContext` and commits it together with the
run, command, delivery, or lease row. An event for a change that never committed, or a change that
committed without the event it should carry, is the bug — with the exceptions recorded above (the
`Starting → Pending` requeue, worker registration, and workspace adoption). The forced-failure tests prove the pairing at the database level: a trigger
that rejects the event insert leaves neither the row nor the change.

The run-state change a command produced travels in the `CommandAccepted` event's payload (`state`), not
as a separate invented event name: the vocabulary has no `RunStateChanged`, and a name invented here
would be a spec change. `RunFinished` is in the vocabulary but no transition reaches `Finished` yet, so
nothing emits it.

### `Source` separates an observation from a claim

`AgentEventSource` is a closed enum of `Observed` and `SelfReported`, and it is a column, not a
convention. An agent's claim that it finished is evidence of the claim, not of the outcome
([§11.4](../../SPEC.md#114-message-trust), the "agent forges its status" failure mode in
[§16.12](../../SPEC.md#1612-failure-modes)). Consumers filter on it. Every event the current writers
produce is `Observed`, because every one of them is a fact the platform itself recorded; the
`SelfReported` value exists so the runtime-adapter work can record an agent's report *as a claim*
rather than promote it to state. `AgentEvent.IsAuthoritative` is the one predicate a consumer should
use before treating an event as proof.

### The endpoint returns history, not a stream

`GET /v1/agent-runs/{id}/events` implements the **history** half of
[§12.3](../../SPEC.md#123-control-plane-api--agent-runs)'s "history **or** SSE with cursor". It is
paged by `?after=` (exclusive) with a bounded `?max=` (default 50, cap 200), returns
`nextSequence` and `hasMore`, and distinguishes the three answers [§12.3](../../SPEC.md#123-control-plane-api--agent-runs)
requires: an unauthenticated caller is `401`, an unknown run is `404`, and an existing run with no
events is an **empty page**, not a `404`. SSE is deliberately not built: delivering history correctly
is worth more than a partial stream, and a stream can be layered on this log later without changing
the storage.

The read is a query per request against PostgreSQL with no in-process ring buffer
([ADR-0011](0011-stateless-services-and-grant-persistence.md)): a second instance behind a load
balancer sees the same history.

### Retention: none yet, and this is why

The event log is currently **unbounded**. That is a deliberate, recorded gap rather than an
oversight: [§19](../../SPEC.md#19-reliability-data-and-operations) names a disk-full incident as a
failure mode, and an event row is small relative to a checkpoint or an image but is not free at scale.

> **Status note:** the gap recorded in this section is now closed by
> [ADR-0042](0042-event-retention-by-run-age.md), which implements a bounded, configuration-driven
> sweep over finished runs and an explicit history-expired marker. The operational procedure is the
> [event-retention runbook](../runbooks/event-retention.md). The shape below is kept as the record of
> what was deferred and why.

- **Why not prune now:** nothing has run long enough to produce retention data, and a pruning policy
  chosen without it would either delete evidence an operator was reading or fail to bound the table.
  Pruning is a separate change with its own runbook.
- **What bounds it today:** the run deadline bounds a run's *life*, not its row count; the control
  plane is not yet carrying production traffic.
- **The shape a policy will take:** retain by run age (`agent_events` joined to `agent_runs.FinishedAt`
  plus a grace window), never deleting rows for a run that is not terminal. Terminal outcome and
  cleanup must survive the event log, because they live on `agent_runs`, not here — so pruning events
  loses history, not state.

This ADR states the policy as "no pruning yet" so the gap is explicit in [§27](../../SPEC.md#27-contract-status),
not discovered during an incident.

## Consequences

- [§27](../../SPEC.md#27-contract-status) moves `AgentEvent` from "no type exists" to a persisted,
  tested event log with a history endpoint. `Checkpoint` remains designed and is not implemented here.
- The outbox and its `DispatchedAt` dispatcher are gone. ADR-0004's "outbox written though nothing
  consumes it" and ADR-0022's "the outbox is written as before but not drained here" are superseded in
  that one respect: there is no outbox; the event log is written and read.
- The event vocabulary stays in [`AgentEventNames`](../../src/ForgeFleet.Contracts/Events/AgentEventNames.cs),
  as a `varchar(64)` column and not a `TypeId` lookup table. It is a closed contract, so a name outside
  the set must be a compile error, a consumer must be able to switch on the wire value, and §27 must be
  verifiable from the tree; a table would trade all three for a join on every read. A lookup table is
  worth revisiting only if a measured cross-run query needs it, and that is a SPEC §10 change first.
  Only the transitions that exist emit. `BudgetWarning`, `CheckpointSaved`, and `AgentTerminated` are
  named but nothing produces them, so nothing emits them — emitting an event nothing observed would
  be the "claim a capability works" failure [AGENTS.md](../../AGENTS.md) forbids.
- A collision on the per-run sequence is retried once at the store. The retry is bounded so a genuine
  concurrency defect surfaces instead of looping.
- No OpenTelemetry, Prometheus, or metrics exporter is added. This is the durable history those would
  be derived from ([§16.11](../../SPEC.md#1611-events-and-observability), [§19.2](../../SPEC.md#192-observability-and-operations)),
  not the observability stack.

## Verification

`dotnet test ForgeFleet.sln`. The tests run against real PostgreSQL and cover:

- creating a run and applying a command produce `RunStarted` then `CommandAccepted` with sequences 1
  and 2, both `Observed`;
- `?after=` resumes a page without duplicate or missing sequences, and `hasMore` is honest;
- a forced failure on the event insert leaves neither the run/command nor the event (create and
  submit), and a forced failure in the delivery path leaves no delivery row;
- two direct inserts at the same `(RunId, Sequence)` — with no run lock — collide on the unique
  index, which fails if the index is dropped;
- a lease claim that loses the sequence to a concurrent rejected command retries and is granted,
  rather than surfacing the index violation; the test interleaves the two writers and fails without
  the claim's retry;
- the page size defaults to 50 and clamps `?max=1000` to 200 against 202 seeded rows;
- an unauthenticated caller is `401`, an unknown run is `404`, an empty run is an empty page, and a
  negative cursor or `max` is `400`;
- a `SelfReported` event is returned with its source and is not authoritative, so a consumer can tell
  it from an `Observed` one.
