# ADR-0032: A run list pages by run-id keyset over a `(ProjectId, RunId)` index

|               |                                                                                                                                                                                                                                                                                                                                              |
| ------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**    | Accepted (PoC)                                                                                                                                                                                                                                                                                                                               |
| **Date**      | 2026-12-06                                                                                                                                                                                                                                                                                                                                   |
| **Spec**      | [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§10 Data model](../../SPEC.md#10-data-model) · [§9.1 Command authorization and precedence](../../SPEC.md#91-command-authorization-and-precedence)                                                                                                              |
| **Related**   | [ADR-0030](0030-project-binding-and-scoped-run-reads.md) project scoping · [ADR-0023](0023-durable-agent-event-log.md) event history paging · [ADR-0004](0004-postgresql-storage.md) PostgreSQL storage · [#41](https://github.com/forge-fleet/forge-fleet/issues/41) the runs list · [#56](https://github.com/forge-fleet/forge-fleet/issues/56)/[#57](https://github.com/forge-fleet/forge-fleet/issues/57) sibling lists |
| **Verification** | [AgentRunListEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentRunListEndpointTests.cs) · [PostgresAgentRunStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresAgentRunStoreTests.cs)                                                                                                                          |

## Context

[§12.3](../../SPEC.md#123-control-plane-api--agent-runs) promises the run list to the visibility
milestone, and [#41](https://github.com/forge-fleet/forge-fleet/issues/41) requires three properties of
it: paging that is stable under concurrent creates, a summary projection rather than the persisted row,
and an index whose column order matches the `ORDER BY` so paging does not sort in memory. The spec
names the endpoint but not how a cursor is shaped, and a run's only monotone, dense-ordered identity is
`RunId` — a database identity this service mints
([ADR-0030](0030-project-binding-and-scoped-run-reads.md)). `CreatedAt` is caller-influenced through a
replayed create and can tie across rows at the same instant.

## Decision

### The cursor is a run id, compared exclusively, in descending order

The list orders by `RunId` descending and resumes with `RunId < after`. A run created during paging always
receives a larger identity than every run already returned, so it sorts *before* the cursor — the caller
has already paged past that position and the new row cannot shift, duplicate, or skip an existing one. A
`CreatedAt` cursor cannot make that promise: two creates can share a timestamp, and a clock step can put a
newer row behind the cursor. The cursor is therefore opaque to the client in the sense that matters — it
is a value the response hands back, never one the client composes.

`after` is validated as positive and refused when it is not; a negative cursor is a caller bug, not
"start from the beginning" ([§16.3](../../SPEC.md#163-steering-modes)). The response
carries `nextRunId` (the smallest id on the page, or the request's cursor when the page was empty) and
`hasMore`, so a client resumes without a second request to learn the boundary.

### One composite index serves both the filter and the cursor

`agent_runs` carries `(ProjectId, RunId)` in that order, replacing the single-column `ProjectId` index.
The project predicate is the prefix, so the same index still serves every project-only read, while the
trailing run id lets the query descend one project's runs by cursor with no sort step. The order matches
the `ORDER BY` deliberately: the alternative — filter on `ProjectId`, sort in memory — is exactly the
cost the milestone forbids, and a test explains the real SQL the store sends and asserts the plan is an
index scan on that index rather than a sequential scan.

### A list returns a summary, not the row and not the inspection

`AgentRunSummary` carries identity, lifecycle state, outcome, cleanup status, version, the fencing epoch,
and the timing fields. It omits the credential metadata, workspace id, runtime session, termination
reason, and grace bound that `GET /v1/agent-runs/{id}` reports, because a list that repeated them would
make every row depend on schema the list never reads and invite a caller to treat the list as an
inspection. The store projects the row explicitly rather than passing it through, in keeping with
[ADR-0030](0030-project-binding-and-scoped-run-reads.md)'s rule that a store returns a domain value.

### The path is the bare collection

`GET /v1/agent-runs` is a literal path; the existing per-run read is `/v1/agent-runs/{id}`. Registering a
literal segment at the same position as a route parameter is the routing accident [#41](https://github.com/forge-fleet/forge-fleet/issues/41)
names, so the collection read adds no `{runId}`-shaped path. Every filter (`state`, `taskId`,
`attemptId`, `agentId`, `createdAfter`) and the cursor are query parameters, and the caller's project is
derived from the token by [ADR-0030](0030-project-binding-and-scoped-run-reads.md), never from a query
parameter — there is no unscoped list.

## Consequences

- The list is bounded at 200 rows per page (default 50) like the event history
  ([ADR-0023](0023-durable-agent-event-log.md)), so no caller can force a full-table read.
- A client cannot page "forwards" into newer runs; the cursor only moves toward older ones. A surface that
  needs the newest runs re-reads the first page, which is one query.
- The composite index replaces the single-column one in an append-only migration. The project prefix
  keeps every existing project-scoped read covered, so no read regresses.
- Filtering by `attemptId` returns at most one run because the attempt is unique
  ([ADR-0020](0020-one-run-per-attempt.md)); it is offered as a filter because an operator surface already
  holds an attempt id and does not want a second endpoint shape for it.

## Verification

[AgentRunListEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentRunListEndpointTests.cs)
creates runs through the endpoint, pages them, inserts one while paging and asserts the paged set is
exactly the pre-existing runs with no skip or repeat, exercises each filter, asserts the summary omits the
inspection-only fields, and proves an anonymous caller is `401`, another project's runs are invisible, and a
negative cursor is `400`.
[PostgresAgentRunStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresAgentRunStoreTests.cs)
drives the store directly and explains the SQL it actually sends, asserting the plan uses
`IX_agent_runs_ProjectId_RunId` and not a sequential scan.
