# ADR-0031: Capabilities are named authorization policies; a missing one is `403`

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                        |
| ---------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope; **supersedes in part** — replaces the `422` capability gate in [ADR-0026](0026-control-plane-attempt-credential-lifecycle.md); **superseded in part** by [ADR-0033](0033-worker-list-is-a-platform-wide-read.md), which gates the worker registry read with a `workers` capability, and by [ADR-0034](0034-durable-audit-trail.md), which adds the audit row for each decision)                                                                                                                                                                                                                                                                                                                                    |
| **Date**         | 2026-12-06                                                                                                                                                                                                                                                                                                                                                                                                                                                                             |
| **Spec**         | [§9.1 Command authorization and precedence](../../SPEC.md#91-command-authorization-and-precedence) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.2 Commands](../../SPEC.md#162-commands) · [LC-08](../../SPEC.md#202-lifecycle-lc) · [§27 Contract status](../../SPEC.md#27-contract-status)                                                                                                                                                     |
| **Related**      | [ADR index](README.md) · [ADR-0003](0003-development-jwt-authentication.md) development JWT · [ADR-0026](0026-control-plane-attempt-credential-lifecycle.md) the credential lifecycle this narrows · [#43](https://github.com/forge-fleet/forge-fleet/issues/43) · [#58](https://github.com/forge-fleet/forge-fleet/issues/58) the audit half of LC-08 · [ADR-0022](0022-command-delivery-pull.md) delivery · [ADR-0030](0030-project-binding-and-scoped-run-reads.md) project scoping |
| **Verification** | [AgentCommandEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentCommandEndpointTests.cs) · [ProjectScopingTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/ProjectScopingTests.cs)                                                                                                                                                                                                                                                                                |

## Context

[§9.1](../../SPEC.md#91-command-authorization-and-precedence) makes raising a budget, forced operations, and
checkpointing each require a **separate capability**. [LC-08](../../SPEC.md#202-lifecycle-lc) makes an
unauthorized action a `403` **and** an audit. Until this change the Control Plane enforced none of that as a
policy: there was no `AddAuthorization`/`UseAuthorization`, and the one capability check in the tree was an
inline `if (OperatorIdentity.HasCapability(user, "budget"))` inside `AgentCommandEndpoints`, which hand-built a
`422` with `reason: BudgetCapabilityRequired`. Every other command type — including `Kill`, the highest-precedence
instruction in [§9.1](../../SPEC.md#91-command-authorization-and-precedence) — was accepted from any authenticated
token carrying the right project claim.

Two problems follow. A check inside one endpoint is not a policy: the next endpoint that must enforce a capability
has to remember to repeat it, and a command added to the contract later inherits whatever the endpoint happens to
do. And the status code was wrong. [§12.3](../../SPEC.md#123-control-plane-api--agent-runs) reserves `403` for
authorization and `422` for an unsupported capability *of the runtime* ([§16.3](../../SPEC.md#163-steering-modes)),
not for a caller who is not allowed to ask. A missing capability is an authorization decision.

## Decision

### `UseAuthorization` is enabled and each capability is a named policy

`builder.Services.AddAuthorization` registers one policy per capability — `budget`, `kill`, `steer`, `checkpoint`,
`finalize`, and (since task intake) `tasks`
([`ControlPlaneCapabilities`](../../src/ForgeFleet.ControlPlane/Authorization/ControlPlaneCapabilities.cs)) —
each requiring an authenticated user and a [`CapabilityRequirement`](../../src/ForgeFleet.ControlPlane/Authorization/CapabilityRequirement.cs).
[`CapabilityAuthorizationHandler`](../../src/ForgeFleet.ControlPlane/Authorization/CapabilityAuthorizationHandler.cs)
answers it through the existing [`OperatorIdentity.HasCapability`](../../src/ForgeFleet.ControlPlane/OperatorIdentity.cs),
so the `capabilities`/`scope` claim reading is unchanged and the Development issuer ([ADR-0003](0003-development-jwt-authentication.md))
does not need a new claim shape.

### A command's type selects its policy in middleware, before the handler

`POST /v1/agent-runs/{id}/commands` is one endpoint for nine command types, so a single static policy cannot name
the capability: the body does. The endpoint is marked with `RequireCommandCapabilityMetadata`, and
[`CommandCapabilityMiddleware`](../../src/ForgeFleet.ControlPlane/Authorization/CommandCapabilityMiddleware.cs)
resolves the capability and calls `IAuthorizationService.AuthorizeAsync` with the policy name **before** the handler
runs. The middleware deserializes the body into the *same* `SubmitCommandRequest` with the *same* `JsonSerializerOptions`
the endpoint binds it with, so the gate and the handler can never disagree about which command was submitted: a
differently-cased `Type` key, a duplicate key, or a JSON `null` all resolve identically on both sides. The mapping
lives in one place:

| Command type                                | Capability   |
| ------------------------------------------- | ------------ |
| `Steer`, `Pause`, `Resume`, `RequestStatus` | `steer`      |
| `Checkpoint`                                | `checkpoint` |
| `ExtendBudget`                              | `budget`     |
| `Finalize`, `Cancel`                        | `finalize`   |
| `Kill`                                      | `kill`       |

`Cancel` shares `finalize` because it ends work for good, which is the authority `Finalize` needs.

### A missing or unknown mapping fails closed

A command type the policy does not map is refused `403` with `reason: CapabilityPolicyMissing`, not allowed by
default. A `type` value outside the enum is refused the same way rather than reaching the applier as a
state rejection. A body that states no `type`, or states `null`, is not an authorization answer: it binds to a null
`Type` and is left to the endpoint's `400`, which names the missing field. This is the fail-closed shape [§9.1](../../SPEC.md#91-command-authorization-and-precedence)
requires: a command added to the contract without an entry in the table above cannot inherit access. A body with
no `type` at all is left to the endpoint, whose `400` names the missing field — that is a malformed request, not
an authorization answer.

### The refusal is `403`, and ADR-0026's `422` is superseded

[ADR-0026](0026-control-plane-attempt-credential-lifecycle.md) chose `422 BudgetCapabilityRequired` for a missing
`budget` capability. That paragraph is superseded: the requirement it serves (a budget change is a separate
capability) stands, but the status is now `403` from the authorization pipeline, and `422` on this endpoint is
reserved for a command the Contracts applier rejects. The two ADRs do not both govern the status code.

## Consequences

- `ExtendBudget` without `budget` is `403 CapabilityRequired`, not `422 BudgetCapabilityRequired`. The handler is
  never entered, so no command row and no run mutation exist to unwind.
- Every capability on a command is enforced in one place. Adding a command type is a row in the table plus a
  test; forgetting the row is a refusal, not silent access.
- The Development setup gains a step: a local operator token must carry `--claim capabilities=<capability>` for
  the commands it intends to send ([dev setup](../dev-setup.md)). A token without the claim is refused `403`.
- **Superseded in part by [ADR-0034](0034-durable-audit-trail.md):** every capability refusal, and every
  allow that persists a change, now writes a durable `AuditEvent` row — a refusal on its own, an
  allow in the mutation's transaction — and `GET /v1/audit-events` reads a project's trail, so
  [LC-08](../../SPEC.md#202-lifecycle-lc)'s "403 **and** audit" holds end to end. When this ADR was
  written no audit row existed; [#58](https://github.com/forge-fleet/forge-fleet/issues/58) was the issue
  that added it.
- Worker and lease surfaces are unchanged and remain outside capability policy; tenant isolation for them is
  [#43](https://github.com/forge-fleet/forge-fleet/issues/43)'s companion concern, not this decision.
  **Superseded in part by [ADR-0033](0033-worker-list-is-a-platform-wide-read.md):** the worker registry read
  (`GET /v1/workers`) is now gated by a `workers` capability. Registration, heartbeat, deregistration, and the
  lease endpoints are still unchanged.
- **Extended by task intake:** the closed set also carries `tasks`, the authority to create a task and to append
  a revision that replaces its requirements ([SPEC §11.1](../../SPEC.md#111-task-attempt-workspace)). It is not a
  command capability and not a platform-wide read like `workers`; both task writes are gated by it, and both
  write an allow row in the mutation's transaction.

## Verification

[AgentCommandEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentCommandEndpointTests.cs) proves a
token without `budget` is refused `403 CapabilityRequired` carrying the capability name, and that no command row is
persisted and the run version is unchanged — so the handler never ran; a token without `kill` is refused the same
way; a token with no capability claim at all is refused, not granted anonymous access; a substitute policy that
maps nothing (`UnmappedCommandCapabilityPolicy`) refuses `403 CapabilityPolicyMissing` and writes nothing; and an
undefined numeric `type` is refused `403` rather than answered `422`. `DifferentlyCasedTypeKey_IsGated_GateAndHandlerAgree`
and `DuplicateTypeKey_IsGatedOnWhatTheHandlerBinds` prove a `Type` key and a last-wins duplicate are gated on what the
handler binds; `NullType_Is400_NamingTheMissingField_Not403` proves a JSON `null` is the endpoint's `400`.
[ProjectScopingTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/ProjectScopingTests.cs) still passes, so the
capability policy does not disturb the project-scoped `404`.
