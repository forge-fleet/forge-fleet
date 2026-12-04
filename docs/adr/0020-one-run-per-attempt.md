# ADR-0020: A run exists once per attempt, guarded by a unique index

|                  |                                                                                                                                                                                                                                                                                                           |
| ---------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted                                                                                                                                                                                                                                                                                                  |
| **Date**         | 2026-12-04                                                                                                                                                                                                                                                                                                |
| **Spec**         | [§10 Data model](../../SPEC.md#10-data-model) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.4 Delivery and reconciliation](../../SPEC.md#164-delivery-and-reconciliation)                                                                                           |
| **Related**      | [ADR index](README.md) · [ADR-0004](0004-postgresql-storage.md) storage · [ADR-0011](0011-stateless-services-and-grant-persistence.md) stateless services · [ADR-0007](0007-command-application-layer.md) command application                                                                             |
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
  the same create arrives again and that run is still within its lifetime. A create that never
  created a resource must not claim one. A retry whose run is already past its deadline is `409`
  `ReplayOfExpiredRun` instead: a run's lifetime does not restart, so reviving it would hand back a
  run the caller cannot use ([SPEC §12.3](../../SPEC.md#123-control-plane-api--agent-runs)).
- A create for an attempt that already has a run is `409`, whether the key matches or not, unless it
  matches the stored key *and* the task and agent it was created with. Only then is it a replay.
- A replay is answered from the stored row **before** the request's own deadline is judged. A late
  retry of an absolute-deadline create is the case where the caller most needs the original answer:
  rejecting it as an invalid request looks like a failed create, and the likely next move is a new
  attempt — the exact double-run the unique index exists to prevent. So the endpoint resolves only
  length and the lifetime maximum; the store decides *expired fresh create* (rejected `400`) versus
  *late replay* (conflict `409`) once it has looked for the existing run.
- The [ADR-0004](0004-postgresql-storage.md) transactional outbox is reused unchanged (the outbox has
  since become the `agent_events` history, [ADR-0023](0023-durable-agent-event-log.md)): the run row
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
- Identifiers are bounded to 200 characters in the column, the model, and the endpoint. 200 is the
  Gateway's `AttemptId` width, so the two services agree on what an attempt id is and an id the
  Control Plane accepts can be minted a token. It also keeps a unique-index btree row well under the
  2704-byte limit, so an over-long id is a `400` rather than a `500` from deep in the insert.
- Everything the stored column cannot take is refused **before** the store, with a stable
  `AgentRunErrorCode`: blank (`RequiredFieldMissing`), over-length (`FieldTooLong`), a control
  character such as a NUL that PostgreSQL's UTF-8 text type rejects with `22021`
  (`InvalidCharacter`), and an unknown body field (`UnsupportedField`). A value the database cannot
  store is a bad request, and §16.3 rules out silently truncating it.
- A request may ask for at most 90 minutes of lifetime (`MaxRunLifetime`), refused rather than
  clamped: silently shortening it would run the attempt for less time than the caller planned. 90
  minutes is the illustrative `execution.maxDurationSeconds` of §16.9 and the local deadline of
  §19.1, and it moves with `AgentLifecyclePolicy` when that becomes the source of truth.
- No project or owner scoping exists yet, so `403`/`404`-by-ownership is not implemented. The `404`
  text says only that the run does not exist rather than implying a check; §12.3's "run not
  accessible" becomes accurate when scoping lands. Until then `AttemptId` is globally unique, so two
  projects that reuse the same attempt id collide on the second create.
- `GET /v1/agent-runs/{id}` reports `hasBudget: false` unconditionally. The stated reason is that
  **no code attaches a budget ledger to a run**, not that the Gateway's ledger is unreachable: it is
  `llm_gateway.llm_grants`, keyed by `TokenHash` with `AttemptId` as an indexed column, so
  `WHERE "AttemptId" = @id` already works and would add no new coupling. The field waits for
  creation to attach a ledger rather than guessing presence from a table another service writes;
  until then a constant is honest. When a ledger is attached, the lookup is already available.
- **`capabilities` is absent from the inspection body, deliberately.** SPEC §12.3 lists "state,
  budget, deadline, capabilities" for `GET /v1/agent-runs/{id}`. There is no worker adapter yet
  ([`IAgentRuntime`](../../src/ForgeFleet.Contracts/Runtime/IAgentRuntime.cs) has no implementation),
  so there is nothing honest to advertise. Reporting `RuntimeCapabilities.None` would be a claim
  about the runtime, not an empty field; §16.3 requires a missing capability to be named rather than
  substituted, so the field is omitted and the omission is recorded here and in SPEC §27 rather than
  filled with a plausible default.
- The outbox is written and still has no consumer, so a run announces itself to nobody yet. That is
  the same deliberate gap [ADR-0004](0004-postgresql-storage.md) recorded for commands.

## Verification

`dotnet test ForgeFleet.sln`. The store tests run against real PostgreSQL and cover: a create
persisting exactly one run and one `RunStarted` event; a same-key retry replaying without a second
row; a second key for one attempt conflicting without a write; a replay of an expired run conflicting
without reviving it; a fresh run with a past deadline rejected without a write; and a trigger-forced
outbox failure leaving neither the run nor the event. The endpoint tests drive creation and
inspection through HTTP so the insert path a real caller uses is the path under test, covering
`201`/`200`/`409`/`404`/`401` and `400` for a missing or over-long key, an over-long identifier, a
past or doubled or over-long deadline, and a client-supplied `state`, `version`, or `leaseEpoch`.
`Create_LateReplayOfAnAbsoluteDeadline_Is409_NotA400` pins the ordered-deadline behaviour with a
mutable clock.
