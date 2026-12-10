# ADR-0030: A project is a row with an owner; a run is bound to it and reads are scoped by it

|                  |                                                                                                                                                                                                                                                                                                  |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**       | Accepted                                                                                                                                                                                                                                                                                         |
| **Date**         | 2026-12-06                                                                                                                                                                                                                                                                                       |
| **Spec**         | [§9.1 Command authorization and precedence](../../SPEC.md#91-command-authorization-and-precedence) · [§10 Data model](../../SPEC.md#10-data-model) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§20.2 Lifecycle LC](../../SPEC.md#202-lifecycle-lc)           |
| **Related**      | [ADR index](README.md) · [ADR-0003](0003-development-jwt-authentication.md) authentication · [ADR-0004](0004-postgresql-storage.md) storage · [ADR-0020](0020-one-run-per-attempt.md) one run per attempt · [ADR-0025](0025-worker-registration-and-readiness.md) readiness judged on every read |
| **Verification** | [ProjectScopingTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/ProjectScopingTests.cs) · [AgentRunEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentRunEndpointTests.cs)                                                                                                  |

## Context

[§10](../../SPEC.md#10-data-model) names `Project` as a platform entity and states that **all
resources are bound to `projectId` and `attemptId`**. The Control Plane had no project at all: no
table, no column on `agent_runs`, and no owner in `CreateAgentRunRequest`. Every authenticated caller
could therefore read every run, which stayed invisible only because the sole read required already
knowing a run id — and the visibility work ([#41](https://github.com/forge-fleet/forge-fleet/issues/41),
[#44](https://github.com/forge-fleet/forge-fleet/issues/44)) is about to add reads that do not.

[§9.1](../../SPEC.md#91-command-authorization-and-precedence) says a human operator acts "within
their own project", and source and priority are assigned by the server from the authenticated
identity. [LC-08](../../SPEC.md#202-lifecycle-lc) requires that a PM managing another run is refused.
None of those is expressible without a stored project and a run→project binding.

Two questions were genuinely open and are answered here: **where project membership comes from** and
**how an existing, non-empty table acquires a non-null project**.

## Decision

### A project is a row owned by one actor

`control_plane.projects` holds `ProjectId` (primary key, a database-generated identity), `OwnerActorId`,
`DisplayName`, and `CreatedAt`. The owner is the authenticated actor that created it, taken from the
token rather than from the body.

The identity is an integer because it is only ever compared, never parsed or guessed from: ownership,
not unpredictability, is what keeps one project out of another, since a token naming a project its
actor does not own is refused before any read. A string or GUID id would add a shape with no
requirement behind it.

`RunId` is the same kind of key and became a database-generated `bigint` in the same migration, for the
same reason. It is *not* extended to `AttemptId` or `AgentId`: those are external identities this service
does not mint — the Gateway's grant-ledger key and a CRD object name — so an integer would be a second
mapping over a value that already identifies something elsewhere. `TaskId` is a later exception: task
intake mints it, so it became a `bigint` key of its own ([SPEC §10](../../SPEC.md#10-data-model)), and
`agent_runs.TaskId` now holds that key with a composite foreign key to `(TaskId, RequirementsRevision)`
so the run executes the revision it named rather than an older text id. The rule is recorded in
[SPEC §10](../../SPEC.md#10-data-model) so it is not re-litigated per table.

**Ownership *is* membership for this milestone.** There is no membership table and no role model,
because [§9](../../SPEC.md#9-roles-and-authorization)'s roles are an authorization-policy concern
([#43](https://github.com/forge-fleet/forge-fleet/issues/43)) and inventing a second half-model now
would be the thing #43 has to replace. A membership row, and a project with more than one human
acting in it, arrive with that policy work.

`POST /v1/projects` creates a project owned by the caller. It is the only project write. Listing and
deleting a project, and `RepositoryBinding`, are out of scope: nothing reads a project collection yet,
and a binding needs the GitHub-installation model that does not exist.

### The token names the project; the database proves the membership

The Development token ([ADR-0003](0003-development-jwt-authentication.md)) carries a `project` claim
whose value is the project id the caller may act in. The claim is a *request*, not a grant: the Control Plane
loads that project and compares `OwnerActorId` with the token's subject. A claim naming a project the
caller does not own is refused exactly as a token with no claim is.

`POST /v1/agent-runs` therefore refuses `403` when the claim is absent, is not a number, names more
than one project, names no stored project, or names a project the caller does not own. It never falls back to a project
— not to a default row, not to the only project that exists, and not to the body. Refusing is the
point: a fallback would silently file one tenant's run under another tenant's visibility.

A body that names a project is a `400` for an unknown field through the existing
`CreateAgentRunRequest.UnknownFields` check, unchanged: the project is derived, never accepted.

### A store returns the domain value, never the row

The store interfaces that this change touches (`IAgentRunStore`, `IProjectStore`) return `AgentRun` and
`Project`, not `AgentRunRecord` and `ProjectRecord`. The mapping happens at the store's edge, in both
directions. The reason is the same one that keeps `Contracts` free of persistence concerns: an endpoint
that receives a row depends on the schema, so a column rename becomes an endpoint change and a caller
outside the store can read a field the domain has deliberately not exposed. `AgentRun` therefore carries
`AttemptCredentialMetadata` so inspection reports the credential from the domain rather than from five
columns. This is the general rule in [SPEC §10](../../SPEC.md#10-data-model); it is recorded here because
this migration was the point the row/domain boundary was tightened.

### Reads are scoped in SQL and answer `404`, not `403`

The run, its events, an inspection of one of its commands, and a command submitted to it filter by the
caller's project in the query rather than after the fetch, so a run in another project is
indistinguishable from a run that does not exist: `404` with `RunNotFound`. The submit path passes the
project into `IAgentRunStore.SubmitAsync`, which resolves the run under its row lock and refuses a
project mismatch before any command row is written, because a read-only scope on a surface that also
writes would still be a cross-tenant write. [§12.3](../../SPEC.md#123-control-plane-api--agent-runs)
lists `404` as "run not accessible" for precisely this reason. A `403` would confirm the id exists,
which is the enumeration oracle the scoping exists to close.

The worker surfaces — claim, heartbeat, pull, acknowledgement, start report, workspace — stay
unscoped. A worker holds no project claim and acts on whatever lease it is granted; scoping those is
the authorization work of [#43](https://github.com/forge-fleet/forge-fleet/issues/43), not a read.
The deadline reconciler likewise sweeps every project: it is platform policy, not a tenant read. The
operator command surface is scoped on both sides — submission and inspection — but the capability and
policy checks of [§9.1](../../SPEC.md#91-command-authorization-and-precedence) remain #43's work.

### The schema is created in one migration, with the right types from the start

`agent_runs.ProjectId` is `NOT NULL`, indexed, and a foreign key to `projects`; `RunId` is a
`bigint` identity. Because this repository has no deployed history — no database has ever run these
migrations — the Control Plane's history was **squashed into one `Initial`** that
declares the final shape directly, rather than a chain that adds a column, remaps a key, and re-tightens
it (squashed a second time when the console users moved to Identity, still before any deployment; see
[ADR-0047](0047-console-users-in-identity.md)). The chain would have had to survive a populated table; the single migration never meets one, and a
`CREATE TABLE` with the correct types cannot drift from the model the way an `ALTER` sequence can.

The consequence is a standing rule: **from here the Control Plane's migrations are append-only.** Once a
migration has run against any database worth keeping, squashing it destroys the only record of how that
database reached the current shape. The squash was safe exactly once — before the first deployment — and
must not be repeated after one.

## Consequences

- A run cannot be created without a project, and no read can see a run in another project.
- A token must carry one `project` claim; a token with none is refused, so Development setup now
  includes creating a project and adding `--claim project=<id>` ([dev setup](../dev-setup.md)).
- The claim is single-valued. A person acting in two projects needs two tokens until a membership
  model exists, which is recorded rather than solved here.
- Runs created before this change are readable by nobody through the API. Nothing is deployed, so
  there is no data to lose; if that changes, an owner has to be assigned explicitly.
- Worker and lease surfaces are not tenant-isolated yet, so a worker token can still act on another
  project's run. [#43](https://github.com/forge-fleet/forge-fleet/issues/43) owns that refusal.

## Verification

[ProjectScopingTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/ProjectScopingTests.cs) creates
two projects owned by two actors, proves each caller reads its own run `200` and the other's `404` for
the run, its events, and a command that really exists on it, and proves a token with no project claim,
two claims, another actor's project, and an unknown project are each refused `403`. It also proves a
create in one project naming another project's attempt id is `409` and never returns the owner's run,
and that a command submitted to another project's run is `404` and writes no command row. The one-migration schema is exercised by every
PostgreSQL test class, each of which creates its schema from these migrations and then writes runs, so
the `bigint` identity, the project foreign key, and the indexes are all exercised by real inserts.
[AgentRunEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentRunEndpointTests.cs) covers
the body-naming-a-project `400`.
