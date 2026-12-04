# ADR-0021: The lease lifecycle, its expiry trigger, and the expired-`Starting` requeue

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                            |
| ---------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| **Date**         | 2026-12-04                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| **Spec**         | [§10 Data model](../../SPEC.md#10-data-model) · [§11.2 AgentRun](../../SPEC.md#112-agentrun) · [§11.3 Leases and fencing](../../SPEC.md#113-leases-and-fencing) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [LC-09](../../SPEC.md#202-lifecycle-lc)                                                                                                                                                                                     |
| **Related**      | [ADR index](README.md) · [ADR-0003](0003-development-jwt-authentication.md) development auth · [ADR-0004](0004-postgresql-storage.md) storage · [ADR-0011](0011-stateless-services-and-grant-persistence.md) stateless services · [ADR-0012](0012-crash-safe-in-flight-request-accounting.md) expiry-as-trigger · [ADR-0020](0020-one-run-per-attempt.md) one run per attempt                                                                                              |
| **Verification** | [LeaseFenceTests](../../tests/unit/ForgeFleet.Contracts.Tests/LeaseFenceTests.cs) · [AgentRunTransitionTests](../../tests/unit/ForgeFleet.Contracts.Tests/AgentRunTransitionTests.cs) · [PostgresLeaseStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresLeaseStoreTests.cs) · [LeaseEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/LeaseEndpointTests.cs) · [WorkerLoopTests](../../tests/unit/ForgeFleet.Worker.Tests/WorkerLoopTests.cs) |

## Context

[§11.3](../../SPEC.md#113-leases-and-fencing) has always said what a lease is: an `attemptId`, a
`workerId`, a fencing epoch, and an expiry; a heartbeat that extends it "for the owning worker only";
and a rejection of "late results from an older epoch". It had no type, no table, and no component
that issued one, so `Pending → Starting` was an edge nothing could reach and
[§27](../../SPEC.md#27-contract-status) said so.

Three questions had to be answered to build it, and none is answered by the spec text:

1. **Where does the epoch live and who moves it?** `AgentRun.LeaseEpoch` existed but was `init`
   only, so the fence could not advance.
2. **What happens to a `Starting` run whose lease lapses?** §11.3 says "the task returns to the
   queue after lease expiry, and a new run receives a new namespace", but the closed transition
   table in [§11.2](../../SPEC.md#112-agentrun) has no backward edge. The honest options are to add
   one or to spend the attempt.
3. **Who notices an expiry?** A sweeper thread is the obvious answer and the wrong one: it is a
   process whose absence silently breaks the guarantee, and the codebase already answered this
   question once in [ADR-0012](0012-crash-safe-in-flight-request-accounting.md).

## Decision

### A lease is a row, and the run carries the fence

`control_plane.leases` holds one row per grant, kept after it ends so the history shows who held the
run. A filtered unique index (`"EndedAt" IS NULL`) makes **at most one live lease per run** a
database guarantee rather than a claim transaction's assumption; ending the old row and inserting the
new one are therefore an unavoidable pair in one transaction.

`AgentRun.LeaseEpoch` became a private setter with `AdvanceLeaseEpoch()`, called only in the claim
transaction under the run's row lock. The epoch is the run's own fence — the current holder is
whoever presents the run's epoch together with a live lease — so advancing it belongs next to the
transition table, not on a number the store happens to own.

`Contracts.Lease.CheckWrite` is the single fencing predicate, shared by the Control Plane and the
Worker's model of the run, and unit-tested directly: a wrong worker is refused *before* the epoch is
even considered, so a stranger learns nothing about the run from the answer; a presented epoch that
is not the run's current one is `StaleEpoch`; a live lease at the right epoch is `Accepted`; an
ended or past-expiry lease is `Lapsed`. Renewal keeps the epoch, because renewing an authority is not
re-granting it.

### Expiry is the trigger, not a sweeper

Every lease operation begins by ending the leases whose `ExpiresAt` has passed, in the same
transaction that is already going to decide something. A lease therefore stops being live by the
passage of time, and the next claim reclaims the run — the same choice
[ADR-0012](0012-crash-safe-in-flight-request-accounting.md) made for in-flight Gateway requests, so
there is one pattern for "an abandoned hold expires" rather than two.

The sweep reads candidate ids without locking, then takes the run lock and then the lease lock for
each one — the same order every other operation uses. Taking the lease locks up front would let a
sweeper hold a lease lock while waiting for a run lock the other holder is waiting for, which is the
deadlock the fixed order exists to prevent. A row another transaction already handled is skipped,
because that transaction is doing the same work.

### A run that never started goes back to the queue

**`Starting → Pending` was added to [§11.2](../../SPEC.md#112-agentrun), and it applies to one
case only.** When a lease ends while the run is still `Starting`, nothing was provisioned and nothing
ran, so the next claim reuses the same run at a higher epoch. Spending the attempt instead would
burn an attempt — and, once namespace provisioning exists, a namespace — on a worker crash before any
work began, which is not what "the task returns to the queue" means. The edge is deliberately
narrow: a run that has left `Starting` is never moved back, because it may have done work and only
the reconciler may end it. No component produces a run past `Starting` yet, so the guard is currently
unreachable in production and is asserted in contracts tests and again in the store test.

A release on shutdown takes the same path: a worker that gives a lease back before doing anything
must not make the run wait out the lease window.

### The worker takes one lease and does nothing with it

`WorkerLoop` polls, heartbeats while holding, and releases on shutdown with
`CancellationToken.None`. It creates no Job and no namespace: that needs a cluster and its own issue,
and acquiring a lease with no downstream action is the correct output of this step, exactly as a
`Pending` run was the correct output of run creation.

It **fails closed**. An unreachable Control Plane, or a refused heartbeat, means the worker stops
treating the run as held and asks again — it never continues on the strength of a local timer, and it
never invents a lease. A heartbeat it cannot confirm is not proof it still owns the run.

### What this does not solve

Worker identity is the Development JWT subject, and the path's `workerId` must equal it so one
caller cannot act for another ([ADR-0003](0003-development-jwt-authentication.md)). The outbound
mutual-TLS control channel of [§6.2](../../SPEC.md#62-what-talks-to-what) path 3 and a real worker
registration are **not** implemented; the fence is enforced against whoever the Development scheme
says the caller is. That is a PoC boundary, not a solved authentication story.

## Consequences

- `Pending → Starting` is reachable, so a created run can be assigned. It still does not execute, so
  `Starting → Running` is not reached by anything, and [§27](../../SPEC.md#27-contract-status) says
  that rather than claiming an end-to-end run.
- Two racing claims yield one lease, one epoch advance, and one `RunLeased` event; the loser answers
  `204`. `SKIP LOCKED` provides that, so the second claim skips the run the first holds instead of
  blocking behind it.
- A forced outbox failure leaves no lease, no transition, and no epoch advance, because all four
  writes — lease row, run state, epoch, event — share one commit.
- A lapsed lease is recoverable without an operator: the next claim ends it and reclaims the run one
  epoch higher. The cost is that a worker which is merely partitioned loses its run rather than
  getting it back, which is the intended direction — a partitioned worker must not keep a run it can
  no longer prove it holds.
- Release is idempotent for the owner (`AlreadyEnded`, answered `204`), because a shutdown genuinely
  cannot know whether its last heartbeat or the release won the race.
- Leases are never deleted by the Control Plane. The rows are bounded by reclamation attempts, not by
  time, and a reclaim leaves both rows with their `EndedAt`, which is the audit trail for
  "who held this run, at which epoch". Retention is not implemented and is out of scope.

## Verification

`dotnet test ForgeFleet.sln`. Against real PostgreSQL through Testcontainers:

- `Claim_MovesPendingToStarting_AdvancesTheEpoch_AndWritesOneOutboxEvent` — one transaction produces
  the lease, the transition, the epoch, and the event.
- `Claim_ForcedOutboxFailure_LeavesNoLeaseNoTransitionAndNoEpochAdvance` — a trigger refuses the
  event insert and nothing survives, which an endpoint-level exception could not prove.
- `TwoRacingClaims_YieldOneLeaseOneEpochAdvance_AndOneNoContent` — two independent contexts race one
  pending run.
- `Heartbeat_FromTheOwner_...`, `Heartbeat_FromAnotherWorker_...`, `Heartbeat_WithAStaleEpoch_...` —
  only the owner at the current epoch extends the expiry, and a refusal extends nothing.
- `AnExpiredLease_MakesTheRunClaimableAgain_AtAHigherEpoch_AndTheOldEpochIsRejected` — the fence in
  both directions: reclaim one epoch higher, then a heartbeat *and* a release carrying the old epoch
  are both refused. Removing `CheckWrite` fails this test.
- `ReleasingALeaseBeforeAnyWork_ReturnsTheRunToTheQueue_AndItIsClaimableAtOnce` and
  `ReleasingTwice_IsIdempotent_ForTheOwner` — the release path, including the requeue edge.

`LeaseEndpointTests` drives the same paths through HTTP, so the contract a worker calls is the path
under test: `201`/`204` on claim, `200` on heartbeat, `409` with a `reason` on a fenced beat,
`403` when the path's worker id is not the token's subject, `400` when the epoch is omitted, and
`401` when no identity is configured.

`WorkerLoopTests` proves the worker's side with a scripted Control Plane: it takes no work while the
Control Plane is unreachable, renews a claimed lease, drops a fenced or unconfirmed lease, releases
on shutdown, and waits between polls instead of spinning.

What these tests do not prove: behaviour against a real K3s cluster, a real network partition, or a
multi-worker pool, because none of those exist yet.
