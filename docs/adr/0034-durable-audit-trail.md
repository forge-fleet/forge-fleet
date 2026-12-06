# ADR-0034: A durable audit trail — the allow joins the change, the refusal stands alone

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| **Date**         | 2026-12-06                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| **Spec**         | [§9.1 Command authorization and precedence](../../SPEC.md#91-command-authorization-and-precedence) · [§10 Data model](../../SPEC.md#10-data-model) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [LC-08](../../SPEC.md#202-lifecycle-lc) · [§27 Contract status](../../SPEC.md#27-contract-status)                                                                                                                                                     |
| **Related**      | [ADR index](README.md) · [ADR-0023](0023-durable-agent-event-log.md) the event log and its one-transaction rule · [ADR-0030](0030-project-binding-and-scoped-run-reads.md) project scoping · [ADR-0031](0031-capabilities-as-authorization-policies.md) the capability policies that produce the decision · [ADR-0032](0032-run-list-cursor-paging.md) cursor paging · [#43](https://github.com/forge-fleet/forge-fleet/issues/43) the policy half · [#58](https://github.com/forge-fleet/forge-fleet/issues/58) this audit half of LC-08 |
| **Verification** | [AuditEventTests](../../tests/unit/ForgeFleet.Contracts.Tests/AuditEventTests.cs) · [AuditEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AuditEndpointTests.cs) · [CapabilityAuthorizationResultHandlerTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/CapabilityAuthorizationResultHandlerTests.cs) · [PersistenceBoundaryTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PersistenceBoundaryTests.cs)                                                                                                                                                                                          |

## Context

[LC-08](../../SPEC.md#202-lifecycle-lc) makes an unauthorized action a `403` **and** an audit.
[ADR-0031](0031-capabilities-as-authorization-policies.md) delivered the `403`; nothing recorded the
decision, so the second half was missing. [ADR-0023](0023-durable-agent-event-log.md)'s rule is "the
event is written with the change it describes", and it works because the event log is per run and the
writer already holds the run row. An authorization **refusal** has no change to join: the middleware
decides before the handler, the handler is never entered, and there is nothing to roll back with.

Two questions were open and the spec answers neither:

1. **Where is the audit row's transaction?** A refusal has none; an allow that mutates state does.
2. **What does the row say about the target?** A refusal can be aimed at another project's run, whose
   content the caller is not authorized to read.

## Decision

### One table, `control_plane.audit_events`, and one store call per decision

`AuditEvent` is the entity [§10](../../SPEC.md#10-data-model) names: actor, capability, decision
(`Allowed`/`Refused`), target (`RunId`/`AttemptId`), reason, and `OccurredAt`, written to
`control_plane.audit_events` with a `(ProjectId, AuditEventId)` index so a project's page descends by
cursor under the project predicate ([ADR-0032](0032-run-list-cursor-paging.md)). `AuditEventId` is a
`bigint` this service mints; `AttemptId` stays text because the Gateway mints it
([§10](../../SPEC.md#10-data-model)). `Reason` is a bounded string over the closed vocabulary in
[`AuditDecisionReason`](../../src/ForgeFleet.Contracts/Audit/AuditDecisionReason.cs), which lives in
code for the same reason `AgentEventNames` does — a compiler rejects a value outside the set and
[§27](../../SPEC.md#27-contract-status) stays verifiable from the tree.

### A refusal commits on its own; an allow commits with its change

This is the one place the two cases are specified differently, and the acceptance criteria say which
is which.

- **Refusal.** The command gate
  ([`CommandCapabilityMiddleware`](../../src/ForgeFleet.ControlPlane/Authorization/CommandCapabilityMiddleware.cs))
  and the static-policy result handler
  ([`CapabilityAuthorizationResultHandler`](../../src/ForgeFleet.ControlPlane/Authorization/CapabilityAuthorizationResultHandler.cs))
  write the row through [`IAuditStore.RecordAsync`](../../src/ForgeFleet.ControlPlane/Audit/IAuditStore.cs),
  which saves and commits it immediately. There is no handler transaction to join, and inventing one
  around a refusal would be a transaction for no change. The row survives because the handler never ran.
- **Allow.** The middleware **stages** the verdict on the request (`HttpContext.Items`), and the handler
  that mutates state hands that allowance to the store call that performs the mutation — it is *not* a
  second save after the handler returns. `IAgentRunStore.SubmitAsync` takes an `AuditAllowance?` and
  stages the `Allowed` row into the same `DbContext` and transaction as the command and its event: a
  save that fails rolls the audit row back with the change, so an attempted mutation that never landed
  leaves no row claiming it was permitted.

If the refusal row cannot be written — a database error, or the server-side bound firing — the write's
exception escapes and the request answers `500` with no `AuditEvent`, not a `403` with no record. That is
deliberate and **fail-closed**: the refusal half of `LC-08` is "`403` **and** a row", so a `403` whose row
could not be stored would be the very gap this ADR closes. The two outcomes are ranked — the row is
required, so failing to write it fails the request rather than silently dropping the record.

The staged allowance is per request, not on a singleton. A singleton would be shared by every in-flight
request on the instance, which is the in-process state [AGENTS.md](../../AGENTS.md) forbids.

A refusal is written with a **server-side bound**, not the request's `RequestAborted`. A caller about to
be told "no" holds that token, so passing it through would let the subject of the audit suppress the
record of its own refusal by dropping the connection — the one place an audit row could be deleted by the
party it records. The write is bounded by a short `CancellationTokenSource` the caller cannot influence.

### An allow of a capability-gated read writes no row; its refusal does, and a cross-project `404` is unaudited

`GET /v1/workers` is capability-gated ([ADR-0033](0033-worker-list-is-a-platform-wide-read.md)). Its
**allow** changes no state, so it has no change to join and writes no row. Its **refusal** is a `403`
with no handler run, so it is recorded exactly like a command refusal — through
`CapabilityAuthorizationResultHandler`, in its own commit. The rule the SPEC and AGENTS.md state is
therefore "every capability refusal is audited, and so is every allow that persists a change"; three
allow paths persist nothing and write no row: a capability-gated read, a command replayed from a stored
idempotency key (`ReplayCommandAsync`), and a command the applier answers `409`
(`CommandApplyResult.Conflict`). A `403` that is not a capability decision — the project-claim refusal of
[ADR-0030](0030-project-binding-and-scoped-run-reads.md) — is not audited. Neither is an **anonymous**
attempt: the command gate and the authorization pipeline answer a `401` (or a challenge) before any
decision is made, so there is no verdict to record and the trail never holds an anonymous row. That is
why every writer supplies an `ActorId`.

A command a caller *is* authorized to submit but aimed at a run in another project passes the capability
gate and is answered `RunNotFound` (`404`, [ADR-0030](0030-project-binding-and-scoped-run-reads.md)) by
the store before any mutation or audit staging. That is deliberate: the capability decision was
`Allowed`, and an `Allowed` row must accompany a change; a `404` is a scoping answer, not an
authorization refusal, and it writes nothing.
`AuditEndpointTests.AnAuthorizedCommandToAnotherProjectsRun_Is404_AndUnaudited` pins that answer.

### The row names the target's identity and nothing else

A refusal may concern a run in another project ([ADR-0030](0030-project-binding-and-scoped-run-reads.md)),
so the row carries `RunId` (or `AttemptId`) and **no task, agent, or payload**. The read endpoint
[`GET /v1/audit-events`](../../src/ForgeFleet.ControlPlane/Audit/AuditEventEndpoints.cs) returns the
decision and the target's id; a null field is omitted from the wire shape, so a response never exposes
a value the decision did not already reveal. The path is a literal collection segment, so it does not
shadow any `{id}` route.

`ProjectId` is the caller's project when its token names one it owns, proved by the same
`FindOwnedAsync` read the run API uses; a caller whose token names none still gets its refusal recorded,
under no project, rather than being dropped — recorded, though not yet readable, since the read is
project-scoped. The audit table declares **no foreign key** to `agent_runs`
or `projects`: an audit row must outlive both, and a refusal may name a run in another project.

### ADR-0023's one-transaction rule is narrowed, not broken

ADR-0023 says a change and its event commit together. This ADR adds a **second, different** fact — an
authorization decision — which is sometimes a change's companion (an allow) and sometimes the whole
outcome (a refusal). The two-row writer is therefore one store call in each case, never a middleware
write plus a handler write, because that would make the allow case non-atomic.

## Consequences

- `ExtendBudget` without `budget` is `403 CapabilityRequired` on the wire and one `Refused` row with
  `reason: BudgetCapabilityRequired`, the capability named in the row itself so "every budget refusal" is
  one predicate. The wire keeps `reason: CapabilityRequired` plus a `capability` field
  ([ADR-0031](0031-capabilities-as-authorization-policies.md)); the audit vocabulary is a different
  consumer asking a different question.
- A refusal with a foreign or missing project claim records under no project — recorded rather than
  dropped — but it is not readable until an actor-scoped read exists, because `GET /v1/audit-events` is
  project-scoped and refuses a token that names no owned project. It never files one tenant's refusal
  under another's visibility.
- Retention is out of scope: nothing deletes a row. That is the same open gap the event log records in
  [§27](../../SPEC.md#27-contract-status), and [#54](https://github.com/forge-fleet/forge-fleet/issues/54)
  owns the retention decision for the event log.
- A production audit sink, WORM storage, and tamper evidence remain out of scope; this is a durable,
  queryable PostgreSQL row, not a ledger.

## Tests

- `AuditEndpointTests.Refusal_Is403_AndWritesExactlyOneRow_ThatSurvivesTheHandlerThatNeverRan` — the
  refusal half: `403`, one row, no command row, the run unmoved, read back through the API.
- `AuditEndpointTests.Allow_CommitsOneRow_WithTheChangeItAuthorized` and
  `Allow_IsRecorded_InTheSameTransactionAsTheMutation_WhichIsWhyAFailedMutationLeavesNoRow` — the allow
  half: one `Allowed` row when the change commits, and no row when a forced failure rolls the transaction
  back.
- `AuditEndpointTests.LC08_ManagesAnotherProjectsRun_Is403AndAudited_ThenTheOwnerSucceedsAndIsAudited` —
  the end-to-end `LC-08` test with two real projects and two real tokens: the refusal exposes only the
  target's id (no task, agent, attempt, or payload), and the owner's identical call succeeds and is
  recorded separately.
- `AuditEndpointTests.List_IsCursorPaged_AndScopedToTheCallersProject` and `List_Anonymous_Is401` — the
  read is project-scoped, cursor-paged, and refuses a negative cursor and an anonymous caller.
- `CapabilityAuthorizationResultHandlerTests.ACapabilityRefusal_Is403_WithTheReasonAndCapability` — the
  static-policy refusal (the `workers` registry read) records one row, and
  `AChallenge_WithNoScheme_Is401_NotTheFrameworkThrow` shows the challenge records none.
- `AuditEndpointTests.AnAuthorizedCommandToAnotherProjectsRun_Is404_AndUnaudited` and
  `Refusal_IsWritten_ThroughTheRecorder_WhenNoHandlerRuns` — the cross-project `404` leaves the trail
  empty, and the recorder commits a refusal on its own.
- `AuditEndpointTests.RefusalWrite_TakesNoCallerToken_SoTheSubjectCannotSuppressItsOwnRow` — the
  recorder's signature has no `CancellationToken`, so a disconnected caller cannot cancel its own row.
- `AuditEndpointTests.RefusalFromATokenWithNoProjectClaim_IsRecordedUnderNoProject` — a token that names
  no project still gets its refusal recorded, with a null `ProjectId` rather than a guessed one.
- `AuditEventTests` — the contract: `IsAllowed`, an empty target, and `AttemptId` staying text.
- `PersistenceBoundaryTests` — the audit store is added to the store-boundary guard, so it cannot return
  a `*Record`.
