# ADR-0027: A deadline reconciler that terminates a run, and the grace bound on finalization

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| ---------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| **Date**         | 2026-12-05                                                                                                                                                                                                                                                                                                                                                                                                                                                  |
| **Spec**         | [§3 Required properties](../../SPEC.md#3-required-properties) · [§11.2 AgentRun](../../SPEC.md#112-agentrun) · [§11.3 Leases and fencing](../../SPEC.md#113-leases-and-fencing) · [§16.5 Budgets and soft termination](../../SPEC.md#165-budgets-and-soft-termination) · [§16.11 Events and observability](../../SPEC.md#1611-events-and-observability) · [LC-13](../../SPEC.md#202-lifecycle-lc) · [§27 Contract status](../../SPEC.md#27-contract-status) |
| **Related**      | [ADR index](README.md) · [ADR-0011](0011-stateless-services-and-grant-persistence.md) stateless services · [ADR-0021](0021-lease-lifecycle-and-expiry.md) leases and expiry · [ADR-0023](0023-durable-agent-event-log.md) durable event log · [ADR-0026](0026-control-plane-attempt-credential-lifecycle.md) credential lifecycle                                                                                                                           |
| **Verification** | [RunReconcilerTests](../../tests/unit/ForgeFleet.Contracts.Tests/RunReconcilerTests.cs) · [PostgresRunReconcilerStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresRunReconcilerStoreTests.cs) · [RunReconcilerServiceTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/RunReconcilerServiceTests.cs) · [RunReconcilerAcceptanceTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/RunReconcilerAcceptanceTests.cs)                  |

## Context

[SPEC §3](../../SPEC.md#3-required-properties) says "every attempt has a bounded lifetime", and every
run is created with a deadline. Until this change nothing acted on that deadline: `AgentRun.IsPastDeadline`
had exactly one caller, its own unit test, so a run that reached `Terminating` — by `Kill`, `Cancel`, or a
deadline — sat there forever, and `Finished` was unreachable. `CleanupStatus` was frozen at `Pending`, so
[§11.2](../../SPEC.md#112-agentrun)'s "a run can be `Finished` while cleanup is still `Failed` and retrying"
was not representable, and `AgentTerminated`, `RunFinished`, and `CleanupCompleted` had no producer.

The spec states the invariants but leaves the component to the implementation:

1. **Who ends an expired run, and how does a second instance not do it twice?** Nothing in the spec names a
   sweeper, and a sweeper thread is exactly what [ADR-0012](0012-crash-safe-in-flight-request-accounting.md)
   and [ADR-0021](0021-lease-lifecycle-and-expiry.md) rejected for leases: a process whose absence silently
   breaks the guarantee.
2. **What is the deadline's outcome, and where is the grace?** A deadline is not an operator's `Cancel` and
   not a `Kill`, so it must not borrow their outcomes. §11.2 names `Finalizing --> Terminating: Done / grace
   expired` but fixes no bound and says where the bound lives.
3. **Is `Terminating → Checkpointing` taken?** §16.6 describes a Checkpoint Job, but no workspace and no Job
   exist yet, so the honest path today is `Terminating → Finished`.

## Decision

### A background `BackgroundService` sweeps per-run transactions, and the rule is pure

`RunReconcilerService` (Control Plane) is a `BackgroundService` that wakes every
`ControlPlane:Reconciler:Interval` and calls `IRunReconcilerStore.ReconcileAsync` with a bounded
`MaxRunsPerPass`. The decision for one run lives in `RunReconciler.Decide` in `Contracts`: pure, no database,
so two instances and every test agree on the order of the rules. Each run is handled in **its own**
row-locked transaction (run first, as every lease-scoped write does), and the change and its event share one
commit — the shape [ADR-0023](0023-durable-agent-event-log.md) already fixed. A slow dependency cannot hold a
run lock because no Gateway or worker call happens under one; the credential revoke for a run that may no
longer use one is committed first and performed after the lock is released.

Two instances sweeping one run is safe by construction: the second blocks on the row lock, re-reads the moved
run, and its `TryTransition` returns `false` — the same "returns `false` rather than throwing, so a duplicate
is a no-op" rule `AgentRun` already uses. A per-run sequence collision is retried once, as every other writer
does. The store's candidate query returns the same due work every pass, so a bounded pass drains a backlog
over several passes instead of starving a run — see "orders by what is due" below for why that is true even
when a Gateway outage keeps older rows eligible.

**Expiry is the trigger, but time alone cannot be a trigger without a reader.** The lease path can rely on
the next claim to notice an expiry; a deadline has no next request that must happen, so a periodic pass is the
reader. It is a `BackgroundService` rather than a column flipped on read because the terminal events must be
recorded even when no one is looking — the run's history is the platform's own record, not an inference a
reader makes ([§16.11](../../SPEC.md#1611-events-and-observability)).

### The deadline is `Lost`; the transition is `Pending → Starting → Terminating`

An expired run is moved to `Terminating` with `RunTerminationReason.Deadline`, and the outcome `Lost` is
stamped when it reaches `Finished`, not before. The grace this records is a bound on the platform's own
graceful stop, so an operator's `Kill` — which records no termination reason — is finished as soon as a pass
reaches it, even if it interrupted a `Finalizing` run whose grace has time left; waiting would be the "Kill
waits on the agent" failure [§9.1](../../SPEC.md#91-command-authorization-and-precedence) forbids. A run still `Pending` takes `Pending → Starting → Terminating`,
the "startup failure" path the closed table in [§11.2](../../SPEC.md#112-agentrun) documents, because there is no
direct `Pending → Terminating` edge; the start is bookkeeping inside the one call, no epoch advances, and no
worker is involved. A **claim refuses a run past its deadline** — the check lives in the claim's SQL, in the
same statement that already excludes leased runs — so a worker is never handed a run the sweep is about to
end.

The termination's grace is **zero** for a deadline: the run has already spent its whole lifetime, so the same
pass finishes it. The reason is recorded on the row (`control_plane.agent_runs.TerminationReason`) so a crash
between "terminate" and "finish" leaves the next pass knowing which outcome to stamp, and so an operator's
`Killed` or `Cancelled` — already on the row — is never overwritten.

### `Finalizing` is bounded by a grace the command supplies or policy defaults

`AgentRun.GraceExpiresAt` is set in the transaction that enters `Finalizing`, from the command's
`GracePeriod` when it supplied one and `ControlPlane:Lifecycle:DefaultGracePeriod` otherwise. It is written
once and adopted thereafter, so an agent that never reports back cannot postpone its own deadline. A pass
that finds `Finalizing` past the bound moves it to `Terminating` with
`RunTerminationReason.FinalizationGraceExpired`, and the next step finishes it as `Failed`. The applier takes
the default as a parameter rather than reading configuration, keeping `Contracts` free of I/O (ADR-0001).

### Only the platform settles the outcome

`Kill` and `Cancel` stop a run outright, so their outcome is final the moment the command applies. `Finalize`
does not: it *asks* the agent to finish, and only the platform observes whether it did. So the applier stamps
no outcome for a `Finalize`, and the terminal step decides between `Completed`, `Failed` (the grace expired)
and `Lost` (the deadline arrived first) from what actually happened. `Killed` and `Cancelled` are the only
outcomes the terminal step refuses to overwrite. Stamping `Completed` at `Finalizing` would make a
finalization the platform had to force read as a success, which is the opposite of what the reconciler exists
to report.

A `gracePeriodSeconds` that is zero or negative is refused as a `400` at the endpoint rather than surfacing as
an unhandled fault from the pure contract, so the bound is always one the server can apply.

### The bounded pass orders by what is due, not by age

A credential still recorded after a run may no longer use one is how an unreachable Gateway's revoke is
retried, and those rows are candidates in every pass until the Gateway answers. Ordering every candidate by
`CreatedAt` would let an older backlog of such rows fill the batch and postpone a run whose deadline has just
passed by however long their credentials live. The candidate query sorts due work — a passed deadline, an
expired finalization grace, a `Terminating` run — ahead of the revoke retry, and only the oldest first within
each class.

### `Terminating → Finished`, and the checkpoint branch is left dead on purpose

No workspace and no Checkpoint Job exist, so `Terminating → Checkpointing` is not reachable and the honest
path is `Terminating → Finished`; `RunReconciler.Decide` takes a `checkpointAvailable` flag so the branch
becomes live when [§16.6](../../SPEC.md#166-checkpoint-and-emergency-save) lands rather than being a comment.
`CleanupStatus` then moves `Pending|Failed → InProgress → Succeeded` through `CleanupTransitions`. Because
there is nothing to delete yet, `Succeeded` is correct — but `InProgress → Failed` and `Failed → InProgress`
are representable, and a test drives a forced failure to show the outcome is kept while cleanup retries
(LC-13). The reconciler never manufactures a failure a real reclaim did not produce.

### What this deliberately does not do

- **No Checkpoint Job or workspace preservation** ([§16.6](../../SPEC.md#166-checkpoint-and-emergency-save)).
- **No actual resource deletion.** There is no namespace, PVC, or Job to delete, so "cleanup" is the state
  field and its event. This does not satisfy [AC-08](../../SPEC.md#201-platform-ac).
- **No budget-driven termination** (`BudgetExceeded`). The Gateway has no path to notify the Control Plane.
- **No revocation inside the lock.** The deadline path revokes the attempt's credential after the run's
  transition commits, retried on a later pass if the Gateway is unreachable; the credential also expires at its
  own TTL. The forced-stop issue that follows this one is where the deadline's stop is enforced on the worker.

## Consequences

A run can now terminate: the deadline is enforced, `Finished` is reachable, and the three terminal events are
produced. Two sweepers are safe, each operation is one locked transaction, and the pass is bounded. The cost is
a periodic database read and the requirement that every instance run the same version, so enabling the pass on
one deploy and not another only changes how promptly a deadline is noticed, not what happens. The `Lost` outcome
is now reachable without an operator, which is the correct reading of §11.2 but means a client must expect
`Lost` and not only `Completed`/`Cancelled`/`Killed`.

The pass is off in a test host that pins run state (`ControlPlane:Reconciler:Enabled=false`) so a sweep cannot
move a row a test is asserting on; the reconciler's own tests drive it directly or boot a host with it on.

## Verification

`RunReconcilerTests` proves the pure decisions and the cleanup table; `PostgresRunReconcilerStoreTests` proves
the edges against real PostgreSQL, including two instances racing one run (one `RunFinished`, one
`CleanupCompleted`), a `Kill` while `Starting` finishing rather than stranding, and an unreachable Gateway not
blocking the termination. `RunReconcilerServiceTests` proves the loop sweeps, survives a failing pass, and uses
the clock and the configured bound. `RunReconcilerAcceptanceTests` proves a deadline run reads back as
`Finished`/`Lost` with its events in order through `GET /v1/agent-runs/{id}/events`, and that the sweep does not
hold the run lock across the Gateway call. The Checkpoint Job, resource deletion, and budget-driven terminal
states remain unimplemented and are recorded in [§27](../../SPEC.md#27-contract-status), not claimed here.
