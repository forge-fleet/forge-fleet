# ADR-0033: The worker list is a platform-wide read, gated by a `workers` capability

|                  |                                                                                                                                                                                                                                                                                                                                                                                            |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**       | Accepted (PoC; **supersedes in part** — narrows [ADR-0031](0031-capabilities-as-authorization-policies.md)’s “worker surfaces remain outside capability policy”)                                                                                                                                                                                                                                                                                                                                                                             |
| **Date**         | 2026-12-06                                                                                                                                                                                                                                                                                                                                                                                 |
| **Spec**         | [§10 Data model](../../SPEC.md#10-data-model) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§9 Roles and authorization](../../SPEC.md#9-roles-and-authorization) · [§9.1 Command authorization and precedence](../../SPEC.md#91-command-authorization-and-precedence) · [§19 Reliability](../../SPEC.md#19-reliability-data-and-operations)              |
| **Related**      | [ADR index](README.md) · [ADR-0025](0025-worker-registration-and-readiness.md) worker registration · [ADR-0031](0031-capabilities-as-authorization-policies.md) capabilities as policies · [ADR-0030](0030-project-binding-and-scoped-run-reads.md) project scope · [ADR-0032](0032-run-list-cursor-paging.md) the runs list · [#57](https://github.com/forge-fleet/forge-fleet/issues/57) |
| **Verification** | [WorkerListEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/WorkerListEndpointTests.cs) · [PostgresWorkerStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresWorkerStoreTests.cs) · [WorkerEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/WorkerEndpointTests.cs)                                                                               |

## Context

[#57](https://github.com/forge-fleet/forge-fleet/issues/57) adds `GET /v1/workers` so a surface can show
which workers can take work, with readiness computed at the moment of the read. Two questions the spec
does not answer:

1. **Who may read the registry?** [§10](../../SPEC.md#10-data-model) lists `Worker` with no `projectId`,
   so a worker belongs to no project, and [§9.1](../../SPEC.md#91-command-authorization-and-precedence)
   names no capability for a platform-wide read. A worker list is therefore *not* the project-scoped run
   list of [ADR-0030](0030-project-binding-and-scoped-run-reads.md): there is no project to derive and
   nothing to scope by.
2. **Does readiness become a column?** The verdict is a function of the row, the configured timeout, and
   the clock ([ADR-0025](0025-worker-registration-and-readiness.md)). Storing it would be a second
   source of truth that a sweeper has to keep current — the process whose absence breaks the guarantee
   [ADR-0012](0012-crash-safe-in-flight-request-accounting.md) and
   [ADR-0021](0021-lease-lifecycle-and-expiry.md) already rejected.

## Decision

### A worker registry read is platform-wide, and it is a separate capability

`GET /v1/workers` requires authentication **and** the `workers` capability. The capability is endpoint
metadata (`RequireAuthorization`), so the authorization pipeline refuses a caller without it **before the
handler runs** — the endpoint has no `if` to remember to repeat — and `CapabilityAuthorizationResultHandler`
writes the `reason`/`capability` body the default `403` lacks. An unauthenticated caller is `401`.

The capability is a *platform*-scope read, not a command capability. [§9](../../SPEC.md#9-roles-and-authorization)
gives the Owner role the infrastructure view ("Configures projects, domains, budgets, approvals") and no
other role anything platform-wide, so the Owner is the role that holds `workers`. Operator tokens minted
for a project ([ADR-0030](0030-project-binding-and-scoped-run-reads.md)) carry only the command
capabilities of [ADR-0031](0031-capabilities-as-authorization-policies.md) and are therefore refused
until a token is issued with `--claim capabilities=workers`: a caller the platform cannot classify as a
platform operator does not see the whole fleet.

No project scope is applied and no `project` query parameter exists. A run is bound to a project, so its
reads are filtered by the caller's ([ADR-0030](0030-project-binding-and-scoped-run-reads.md)); a worker
belongs to none, so filtering by a project would invent a binding the data model does not have.

The gate is a named authorization policy, the mechanism
[ADR-0031](0031-capabilities-as-authorization-policies.md) established for command capabilities, rather
than an `if` in the handler: `MapGet(...).RequireAuthorization(workers)` marks the endpoint, the pipeline
makes the decision, and only a successful decision reaches the handler. It is registered in
`ControlPlaneCapabilities` beside the five command capabilities so the token vocabulary and the policy
vocabulary stay one list. A token **without** `workers` is therefore refused `403` with
`reason=CapabilityRequired` and `capability=workers`, exactly as a command without its capability is; a
token that carries it is served. The wiring is proven by a test
that asserts the endpoint carries the `workers` policy in its metadata — an in-handler `if` leaves that
metadata empty — rather than by a response, which the handler could produce either way.

**An unauthenticated caller is `401` in every environment, including one with no registered
authentication scheme.** The challenge is answered by `CapabilityAuthorizationResultHandler`, which writes
the `401` itself when there is no default challenge scheme to delegate to. Outside Development no scheme
is registered ([ADR-0003](0003-development-jwt-authentication.md)), so the framework's own challenge would
throw and answer `500`; a test boots the host in that environment and asserts `401`.

### Readiness is computed on every read and never stored

The list reads `control_plane.workers` and computes each row's verdict with
`Worker.ReadinessAt(now, HeartbeatTimeout)` — the same pure function the lease claim refuses with — so the
list and a refusal cannot disagree. The filter is applied over that verdict in the store, not as a second
SQL predicate: a `WHERE` clause restating the boundary would be a copy that must be edited in lockstep with
`ReadinessAt`, which is exactly the divergence one predicate exists to prevent. The read is over a fleet of
tens of rows ordered by the primary key, so filtering after the row is materialized costs one index scan.

The schema is unchanged. There is no readiness column, no sweep, and no write on this path.

A tombstoned row (`DeregisteredAt` set) is **not** in the list: it is `NotRegistered` for readiness, which
is the platform saying it cannot vouch for that id, so it is absent rather than shown as a worker. For the
same reason `readiness=NotRegistered` is refused as a query value: it is not a property any returned row
can have.

### The response is a summary, not the row

`WorkerSummary` carries identity, first registration, last heartbeat, declared state, the computed
readiness verdict, advertised capabilities, and the egress policy revision. It deliberately omits
`DeregisteredAt` (the row is excluded) and exposes no readiness *column* because none exists. The store
projects the row explicitly, so the endpoint depends on the summary rather than on the schema
([§10](../../SPEC.md#10-data-model)).

### No paging, and why

A fleet has tens of workers, not thousands of runs, and the list is ordered by the `WorkerId` primary key,
so the read is an index scan with no sort. A cursor would be speculative structure for a set that fits one
response; it is added when a measured need appears, not before ([AGENTS.md](../../AGENTS.md) design
principles).

## Consequences

- A project operator token cannot enumerate the fleet. Reading the registry needs a token issued with the
  `workers` capability, which [dev-setup](../dev-setup.md) documents.
- `readiness=Ready` in the list and a granted lease claim agree by construction: both call
  `Worker.ReadinessAt` with the same timeout and instant.
- A worker that dies disappears from `readiness=Ready` after `HeartbeatTimeout` with no sweeper and no
  row change ([ADR-0025](0025-worker-registration-and-readiness.md)).
- The list is unbounded. A deployment large enough to need a page adds a `workerId` cursor, the shape
  [ADR-0032](0032-run-list-cursor-paging.md) uses for runs.
- Worker surfaces remain outside tenant isolation; the platform-wide read is not a step toward scoping
  them, because the data model gives them nothing to scope by.
- This narrows one line of [ADR-0031](0031-capabilities-as-authorization-policies.md)'s consequences: worker
  surfaces are no longer entirely outside capability policy, because the registry read is gated by
  `workers`. The registration, heartbeat, deregistration, and lease endpoints are unchanged.

## Verification

`dotnet test ForgeFleet.sln`. Against real PostgreSQL through Testcontainers:

- `List_ReturnsRegisteredWorkers_WithReadinessComputedAtNow` — the verdict comes from the row and the
  clock, not from a stored value.
- `List_OfAWorkerPastTheHeartbeatTimeout_ReportsHeartbeatExpired_LikeTheClaimRefusal` — the list's verdict
  and the `409` the claim returns carry the same `readiness`, so one predicate serves both.
- `List_ExcludesADeregisteredWorker` and `List_WithReadinessNotRegistered_Is400` — a tombstoned row is not
  a registered worker, and `NotRegistered` is not a filterable verdict.
- `TheWorkersTable_HasNoReadinessColumn` — the schema is what it was: the change adds no column, and the
  test pins the column set from `information_schema`.
- `List_WithoutTheWorkersCapability_Is403` and `List_Anonymous_Is401` — the platform-wide gate is the
  policy, and an unclassifiable caller does not see the fleet.
- `TheEndpoint_CarriesTheWorkersPolicy_SoThePipelineEnforcesIt` — the `workers` policy is endpoint
  metadata, so the pipeline refuses before the handler; removing `RequireAuthorization` fails it.
- `List_AnonymousOutsideDevelopment_Is401_NotA500_BecauseNoSchemeIsRegistered` and
  `CapabilityAuthorizationResultHandlerTests` — no scheme still answers `401`, never the framework throw.
- `WorkerEndpointTests.Claim_AfterTheHeartbeatTimeout_Is409_WithHeartbeatExpired` — unchanged, and the
  anchor the list's verdict is compared against.
- `PostgresWorkerStoreTests.List_ComputesReadinessPerRow_AndFiltersOnTheVerdict` and
  `List_OmitsATombstonedWorker_AndRefusesNotRegistered` — the store computes one verdict per row with the
  shared predicate, and refuses `NotRegistered` rather than answering an empty fleet.
