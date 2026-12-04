# ADR-0020: A run exists once per attempt, guarded by a unique index

|                  |                                                                                                                                                                                                                                                                     |
| ---------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted                                                                                                                                                                                                                                                             |
| **Date**         | 2026-12-04                                                                                                                                                                                                                                                          |
| **Spec**         | [§10 Data model](../../SPEC.md#10-data-model) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.4 Delivery and reconciliation](../../SPEC.md#164-delivery-and-reconciliation)                                                      |
| **Related**      | [ADR index](README.md) · [ADR-0004](0004-postgresql-storage.md) storage · [ADR-0011](0011-stateless-services-and-grant-persistence.md) stateless services · [ADR-0007](0007-command-application-layer.md) command application |
| **Verification** | [PostgresAgentRunStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresAgentRunStoreTests.cs) · [AgentRunEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentRunEndpointTests.cs) · [AgentRunCreateTests](../../tests/unit/ForgeFleet.Contracts.Tests/AgentRunCreateTests.cs) |

## Context

[§12.3](../../SPEC.md#123-control-plane-api--agent-runs) needs a way to create a run, and the
issue that asked for it required an `Idempotency-Key` so "a retried create cannot mint two runs for
one attempt". Two mechanisms were available and they answer different questions:

- **An idempotency table keyed by the request key** answers "is this the same HTTP request I
  already handled?" It needs a second table, a key scope, and a stored response body to replay.
- **A unique index on the attempt** answers "has this attempt already been given a run?" It is the
  [§10](../../SPEC.md#10-data-model) model's own statement — a run is one attempt's execution, and a
  single task may have many attempts — so the index *is* the invariant, not a proxy for it.

The two are not equivalent. A retry can carry the same key (obvious duplicate) or a fresh key
(a client that lost its key and started over). The first case a key column catches; the second only
the attempt does. Choosing only the key would let the second case mint a second run for the same
attempt, which [§11.3](../../SPEC.md#113-leases-and-fencing) cannot then reason about: two runs
would race for one lease epoch and one namespace.

## Decision

`control_plane.agent_runs` has a **unique index on `AttemptId`**, and the run row carries the
`CreateIdempotencyKey` of the request that created it. There is no separate idempotency table.

- The endpoint returns `201` plus `Location` when it inserts, and `200` with the original run when
  the same create arrives again. A create that never created a resource must not claim one.
- A create for an attempt that already has a run is `409`, whether the key matches or not, unless it
  matches the stored key *and* the task and agent it was created with. Only then is it a replay.
- The [ADR-0004](0004-postgresql-storage.md) transactional outbox is reused unchanged: the run row
  and its single `RunStarted` event are written in one transaction, so a forced failure leaves
  neither. The store's fast-path read is a convenience; the unique index is what makes the rule hold
  against two concurrent creates, and losing that race is answered as a duplicate rather than an
  error.
- The server assigns `RunId`, `State = Pending`, `Version = 0`, and `LeaseEpoch = 0`. None of them
  is expressible in the request body, and an unknown field is a `400` rather than being ignored
  ([§16.3](../../SPEC.md#163-steering-modes)), so a client cannot believe it set its own state.

Creation produces `Pending` and nothing more. Assigning a lease and moving `Pending → Starting` is
the scheduler's job ([§11.3](../../SPEC.md#113-leases-and-fencing)), and building it here would put
a lease decision in the endpoint that owns no lease.

## Consequences

- "One run per attempt" holds across processes and restarts because it is a database constraint, not
  an application convention. A second create is a conflict to surface, never a silent second run.
- A client that loses its idempotency key and retries the same attempt gets `409`, not a duplicate.
  That is the intended answer: the attempt is spent, and the caller should find the run it already
  has rather than start a second one.
- The stored key is scoped to one attempt rather than global. Two attempts created under the same
  key (a client reusing a template string) are two runs, which is correct at the attempt level and
  would be wrong for a global key namespace.
- `GET /v1/agent-runs/{id}` reports `hasBudget: false` unconditionally. No code attaches a budget
  ledger to a run, and the Gateway's ledger is keyed by attempt in another schema; a constant is
  honest where a cross-schema read would couple two services for a field that is always empty. When
  creation starts attaching a ledger, the field becomes a lookup.
- The outbox is written and still has no consumer, so a run announces itself to nobody yet. That is
  the same deliberate gap [ADR-0004](0004-postgresql-storage.md) recorded for commands.

## Verification

`dotnet test ForgeFleet.sln`. The store tests run against real PostgreSQL and cover: a create
persisting exactly one run and one `RunStarted` event; a same-key retry replaying without a second
row; a second key for one attempt conflicting without a write; and a trigger-forced outbox failure
leaving neither the run nor the event. The endpoint tests drive creation and inspection through HTTP
so the insert path a real caller uses is the path under test, covering `201`/`200`/`409`/`404`/`401`
and `400` for a missing key, a past or doubled deadline, and a client-supplied `state`, `version`, or
`leaseEpoch`.
