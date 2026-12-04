# ADR-0011: Stateless services; grant and budget state in PostgreSQL

|                  |                                                                                                                                                                                                                                                                                                                                                  |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**       | Accepted                                                                                                                                                                                                                                                                                                                                         |
| **Date**         | 2026-12-01                                                                                                                                                                                                                                                                                                                                       |
| **Gap closed**   | The `InFlight` counter gap noted below is closed by [ADR-0012](0012-crash-safe-in-flight-request-accounting.md), which replaces the counter with per-claim leases. The budget-reservation gap it records is closed by [ADR-0015](0015-claim-scoped-budget-reservations.md), which scopes the reservation to the claim; [ADR-0017](0017-lapsed-lease-holds-the-reservation.md) then holds it past a lapsed lease. |
| **Spec**         | [§7 Deployment and stateless services](../../SPEC.md#7-deployment-topology-and-sizing) · [§10 Data model](../../SPEC.md#10-data-model) · [§15.2 Gateway MUSTs](../../SPEC.md#152-gateway-musts-lifecycle-accounting) · [§3 Required properties](../../SPEC.md#3-required-properties) · [§19.1 targets](../../SPEC.md#191-non-functional-targets-mvp-goals)                                                                                |
| **Related**      | [ADR index](README.md) · [ADR-0004 storage](0004-postgresql-storage.md) · [ADR-0008 gateway tokens](0008-attempt-scoped-llm-tokens.md) · [M0 evidence](../m0-poc.md)                                                                                                                                                                             |
| **Verification** | [PostgresGrantStoreTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/PostgresGrantStoreTests.cs) · [RunBudgetTests](../../tests/unit/ForgeFleet.Contracts.Tests/RunBudgetTests.cs) · [GatewayMeteringTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/GatewayMeteringTests.cs)                                                              |

## Context

The M0 Gateway kept issued grants, request counters, and the budget ledger in a
`ConcurrentDictionary` on a singleton. That was correct for one process and wrong for the
deployment [§7](../../SPEC.md#7-deployment-topology-and-sizing) allows: services are stateless,
so the Gateway is not the exception.

The failure mode is quiet rather than loud. Two instances each hold their own counters, so an
attempt with `MaxConcurrentRequests: 1` can run two requests at once, and a budget with room for
one more reservation can spend twice. Each instance believes it is enforcing
[LLM-01](../../SPEC.md#151-functional-requirements) and
[LLM-02](../../SPEC.md#151-functional-requirements); together they are not. A successful request
proves nothing, which is why this needed a test that fails without the fix.

## Decision

**Every service is stateless. Request state lives in PostgreSQL, and a read-modify-write is one
locked transaction.** This is now a non-negotiable rule in [AGENTS.md](../../AGENTS.md) rather than
a preference, because it is cheap to follow and expensive to discover later.

**The Gateway persists grants in `llm_grants`**, one row per token hash, carrying the grant's policy
and its accounting counters. `PostgresGrantStore` performs every mutation in a transaction that
takes `SELECT … FOR UPDATE` on that row, so the arithmetic is serialized per attempt and nothing
else. Registration is a single `INSERT … ON CONFLICT DO UPDATE`: a retried mint must not fail, and
the upsert cannot race itself.

**The store interface is asynchronous and operation-shaped.** `IGrantStore` exposes
`TryBeginRequestAsync`, `SettleAsync`, `EndRequestAsync`, and `RevokeAsync` — never a getter
followed by a setter, because a caller composing two calls cannot make them atomic across
processes. (Later revisions fold the reservation into `TryBeginRequestAsync`; see
[ADR-0015](0015-claim-scoped-budget-reservations.md).) This is also why the interface exists here and not for the Control Plane's run store: the
atomicity boundary is the store's to define, so it cannot be a property of a caller-held object.

**The arithmetic lives in `Contracts` as an immutable snapshot.** `RunBudgetState.TryReserve` and
`Settle` return a new state; the store persists it. Both the database path and the in-process test
double call the same functions, so the rules cannot drift, and the unit tests that already covered
them keep their meaning.

**There is exactly one store, and it is PostgreSQL.** No environment, flag, or test substitutes an
in-process alternative, because the failure this ADR prevents is a Gateway that looks healthy while
each instance keeps its own ledger — and a switch that permits that is a switch someone will one day
flip. A missing connection string is an error in every environment, Development included.

Earlier revisions got this wrong twice: first by inferring the in-process store from a missing
connection string, then by keeping an opt-in `UseInMemoryGrantStore` flag. Both were removed. Tests
run against PostgreSQL through Testcontainers, so the endpoint tests exercise the same store a
deployment does.

## Consequences

- The Gateway needs a database, so its M0 story is no longer "one process, no dependencies".
  [M0 evidence](../m0-poc.md) is updated rather than left describing the old shape.
- A request now costs several round trips (find, claim, reserve, settle, release). That is the price
  of correctness at more than one instance; a later optimization may collapse claim-and-reserve into
  one statement, but it must stay one transaction.
- `InFlight` is released in a `finally` that uses `CancellationToken.None`, so a cancelled request
  still frees its slot. If the process dies mid-request the row keeps a stale `InFlight`; a lease or
  a reaper is needed before this is production-safe. Recorded as a gap, not solved here.
- `control_plane` and `llm_gateway` are separate schemas in one database. That answers "do we need a
  database per service?" with no: ownership is per schema, so one server is enough for development
  and for the reference single-host profile, and a service can be moved to its own server later by
  changing only its connection string. What must not be shared is state: neither service reads the
  other's tables, and neither's migration history includes the other's.
- Usage records (`/v1/usage`) are still in memory and still per-instance. They are observability,
  not enforcement, so they do not block correctness — but they are not a fleet-wide view and the
  endpoint says so.
- Expired grants are never deleted. A sweep is M2 work; until then the table grows with attempts.

## Verification

`dotnet test ForgeFleet.sln`. `PostgresGrantStoreTests` runs against real PostgreSQL via
Testcontainers and constructs a **separate store per instance** over separate contexts, then asserts
that two instances racing for one concurrency slot or one request slot produce exactly one winner,
that reservations accumulate in one ledger, that settlement on one instance is visible to the next,
and that revocation on one instance refuses the token on another. Removing `FOR UPDATE` fails the two
race tests, so those assertions discriminate rather than passing by luck.
