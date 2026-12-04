# ADR-0004: PostgreSQL storage for run and command state

|                  |                                                                                                                                                                                                                                                                                                      |
| ---------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (the outbox row is superseded in part by [ADR-0023](0023-durable-agent-event-log.md))                                                                                                                                                                                                       |
| **Date**         | 2026-12-01                                                                                                                                                                                                                                                                                           |
| **Spec**         | [§10 Data model](../../SPEC.md#10-data-model) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.4 Delivery and reconciliation](../../SPEC.md#164-delivery-and-reconciliation) · [§19.1 Non-functional targets](../../SPEC.md#191-non-functional-targets-mvp-goals) |
| **Related**      | [ADR index](README.md) · [ADR-0001](0001-dotnet-modular-monolith.md) · [ADR-0007](0007-command-application-layer.md)                                                                                                                                                                                 |
| **Verification** | [PostgresAgentRunStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresAgentRunStoreTests.cs) · [AgentCommandEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentCommandEndpointTests.cs)                                                                                |

## Context

[§10](../../SPEC.md#10-data-model) requires optimistic concurrency, unique keys, and a
transactional outbox for commands and events; [§16.4](../../SPEC.md#164-delivery-and-reconciliation)
step 1 requires the command and its outbox event to be persisted atomically in PostgreSQL;
[§20.1](../../SPEC.md#20-acceptance-criteria) requires PostgreSQL integration testing. A
process-local store cannot satisfy any of that: it cannot express a unique constraint across
two concurrent requests, and its lock dies with the process.

The specific guarantees that must be the database's, not the application's:

- Two concurrent deliveries of the same idempotency key must collapse to one row, not race in
  the applier.
- A stale `ExpectedRunVersion` must fail the write, not overwrite a newer state.
- A crash between writing the run and writing the command must be impossible to observe.

## Decision

EF Core with Npgsql over PostgreSQL 18, schema owned by migrations in
`src/ForgeFleet.ControlPlane/Persistence/Migrations`, with three tables:

| Table        | Purpose                                                                                                                          | Constraint that does the work                                |
| ------------ | -------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------ |
| `agent_runs` | Run lifecycle state, `Version` concurrency token                                                                                 | `Version` is an EF concurrency token                         |
| `commands`   | Instruction **and** the decision reached for it                                                                                  | unique `(RunId, IdempotencyKey)`, unique `(RunId, Sequence)` |
| ~~`outbox`~~ | ~~Pending events, written in the same transaction~~ — superseded by `agent_events` ([ADR-0023](0023-durable-agent-event-log.md)) | ~~`DispatchedAt` index for the not-yet-existent dispatcher~~ |

Decisions worth recording because they are not obvious:

- **A stored command keeps its decision, not just its instruction.** A replay must return the
  original answer, so the row records `Rejected`, `ConflictReason`, `RejectionReason`, and
  `ResultingState`. Replay is therefore a read, never a re-decision.
- **`RunBudget` is not a column on `agent_runs`.** The Gateway mutates budget accounting
  ([§15.2](../../SPEC.md#152-gateway-musts-lifecycle-accounting)) while the Control Plane mutates
  this row. Sharing one row would make both contend on the same `Version`, so an ordinary budget
  update would surface as a lost lifecycle command. The Gateway owns the budget row; in the
  implemented schema that row is `llm_gateway.llm_grants`, keyed by the credential's `TokenHash`
  with `AttemptId` as an indexed column ([ADR-0011](0011-stateless-services-and-grant-persistence.md)),
  not by `RunId` as this ADR first assumed. Either way it is not part of this service, so no budget
  columns exist on `agent_runs`.
- **`AgentRun` keeps private setters; loading a row goes through `AgentRun.Restore(AgentRunSnapshot)`.**
  The snapshot is a value object carrying the persisted fields, so reconstruction takes one
  parameter instead of one per column, and the state machine remains the only way to *move* a
  run while persistence can still *recreate* one.
- ~~**The outbox is written though nothing consumes it.**~~ Superseded by
  [ADR-0023](0023-durable-agent-event-log.md): the outbox had no reader and was, in shape, the event
  log. It is now `agent_events`, ordered per run and read by the history endpoint. Its rows were
  projected into the new table before it was dropped.

`docker-compose.yml` runs PostgreSQL 18 on port **54318**. Note that the 18+ image moved its
data directory, so the volume mounts `/var/lib/postgresql`, not `/var/lib/postgresql/data`;
the old mount point makes the container exit at startup.

## Consequences

- Idempotency and concurrency are enforced by unique indexes and a concurrency token, so they
  hold across processes and restarts, not just within one app's lock.
- Tests need Docker. Testcontainers starts a throwaway PostgreSQL per test class, so `dotnet
  test` requires a Docker daemon but no `docker compose up`.
- The store is still synchronous-with-the-request. The outbox makes eventual delivery possible,
  but delivery itself, leases, and the scheduler remain not built.
- Migration-at-startup is fine for one instance and is not a deployment strategy: several
  replicas would race. [ADR-0002](README.md) and the deployment work own that.

## Verification

`dotnet test ForgeFleet.sln`. The store tests run against real PostgreSQL and cover: a new
command persisting exactly one outbox event; a duplicate replaying from the stored row without a
second command or event; a stale version persisting nothing; a rejection retaining its reason; a
terminal command persisting its outcome; per-run sequence numbering; and two concurrent
deliveries of one idempotency key collapsing to a single row.
