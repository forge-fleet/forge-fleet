# ADR-0035: Command availability is a read computed by the submit path's own predicates

|            |                                                                                                                                                                                                                                                                                                                                                                                       |
| ---------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status** | Accepted (PoC)                                                                                                                                                                                                                                                                                                                                                                        |
| **Date**   | 2026-12-06                                                                                                                                                                                                                                                                                                                                                                            |
| **Spec**   | [§9.1 Command authorization and precedence](../../SPEC.md#91-command-authorization-and-precedence) · [§11.2 AgentRun](../../SPEC.md#112-agentrun) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.3 Steering modes](../../SPEC.md#163-steering-modes) · [§16.10 Telegram and UI](../../SPEC.md#1610-telegram-and-ui) · [LC-02](../../SPEC.md#202-lifecycle-lc) |
| **Related** | [ADR index](README.md) · [ADR-0007](0007-command-application-layer.md) the one command applier · [ADR-0031](0031-capabilities-as-authorization-policies.md) capabilities as policies · [ADR-0030](0030-project-binding-and-scoped-run-reads.md) project scoping · [#46](https://github.com/forge-fleet/forge-fleet/issues/46) |
| **Verification** | [CommandPermissionProjectionTests](../../tests/unit/ForgeFleet.Contracts.Tests/CommandPermissionProjectionTests.cs) · [CommandPermissionEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/CommandPermissionEndpointTests.cs) |

## Context

[§16.10](../../SPEC.md#1610-telegram-and-ui) lists eight actions a run card offers, and
[§9.1](../../SPEC.md#91-command-authorization-and-precedence) makes each one conditional on the run's state and the
caller's capabilities. A console that wants to know what it may offer had two bad options: duplicate
[`AgentRunTransitions`](../../src/ForgeFleet.Contracts/Lifecycle/AgentRunTransitions.cs) and
[`AgentCommand.IsAcceptableIn`](../../src/ForgeFleet.Contracts/Lifecycle/AgentCommand.cs) — two implementations of one
rule, which drift — or submit a command and read the refusal, which is acting before knowing.

The capability half cannot be answered by what the tree has. Nothing carries a runtime adapter's
`RuntimeCapabilities` to the Control Plane: the fake adapter advertises them process-locally in
`src/ForgeFleet.Supervisor`, the Worker does not persist them, and `control_plane.workers.Capabilities` is
advertised only. So a delivery mode cannot be reported as supported, and
[LC-02](../../SPEC.md#202-lifecycle-lc) forbids substituting a default for that unknown.

## Decision

### The projection is a Contracts value over the same predicates

[`CommandPermissionProjection`](../../src/ForgeFleet.Contracts/Lifecycle/CommandPermissionProjection.cs) returns, for a
run's state and the caller's capabilities, one [`CommandPermission`](../../src/ForgeFleet.Contracts/Lifecycle/CommandPermission.cs)
per `AgentCommandType` with a [`CommandVerdict`](../../src/ForgeFleet.Contracts/Lifecycle/CommandVerdict.cs) and a
[`CommandConfirmation`](../../src/ForgeFleet.Contracts/Lifecycle/CommandConfirmation.cs). It lives in `Contracts`, not
in the Control Plane, so the projection and a host that must render the same answer share one rule, and it is pure so
it is tested without a database.

The verdict's checks run in the submit path's order, and that order is load-bearing: the capability gate is middleware
that runs before the handler, so `Refused(Capability)` is reported even when the state would also refuse the command. A
refusal is one of four
[`CommandRefusalReason`](../../src/ForgeFleet.Contracts/Lifecycle/CommandRefusalReason.cs) cases — `Capability`,
`PolicyMissing`, `StateMachine`, `Transition` — each naming a distinct answer the submit path already gives (`403`, `403`,
`422`, `409`).

### One target-state table, two readers

The applier's `TargetState` mapping moved onto
[`AgentCommand.TargetState`](../../src/ForgeFleet.Contracts/Lifecycle/AgentCommand.cs), because the projection needs the
same mapping to reproduce the `409 IllegalTransition` case. Keeping it in the applier would have been a second copy of a
rule whose divergence is exactly the bug this ADR removes.

### Confirmation is data, with the Kill-incident exemption

`CommandPermissionProjection.ConfirmationFor` maps each type to `NotRequired`, `Required`, or
`RequiredExceptIncidentAutomation` — the last for `Kill`, which [§16.10](../../SPEC.md#1610-telegram-and-ui) lets an
automated incident policy initiate without a user confirmation. A type with no entry is `Required`: a command added
later is treated as consequential rather than silently safe, the same fail-closed direction the capability gate takes.

### `unknown` is an answer, not a default

The read reports `status: unknown`, a reason, and `null` for every `DeliveryMode`. `null` is not
"unsupported" — it says the platform has no answer because no adapter reported one. When the Supervisor/Worker wire change
[§27](../../SPEC.md#27-contract-status) records as missing lands, the same shape carries the adapter's
`RuntimeCapabilities.Supports` answer and nothing about the endpoint changes.

### The route is a literal segment after the run parameter

`GET /v1/agent-runs/{runId}/command-permissions` sits under the `{runId}` parameter as one route, so a literal segment
cannot shadow a run id. The read is project-scoped like inspection: another project's run is `404`, never `403`
([ADR-0030](0030-project-binding-and-scoped-run-reads.md)).

## Consequences

- A surface has one call that answers both halves of "may I, and must I confirm", and no client carries a copy of the
  transition table.
- A divergence between the projection and the submit path is a failing test row for every (state, command) pair, not a
  report from a user.
- `Unknown` for delivery modes is honest and will read as unavailable to a console. That is the intended behaviour until
  an adapter reports; advertising `Enqueue` because the enum has it would be the silent substitution
  [§16.3](../../SPEC.md#163-steering-modes) forbids.
- The read is not capability-gated: it reports the caller's capabilities rather than requiring one, because a surface that
  cannot read it would have to guess which is the failure it exists to remove.

## Verification

[CommandPermissionProjectionTests](../../tests/unit/ForgeFleet.Contracts.Tests/CommandPermissionProjectionTests.cs) is
table-driven over every (state, command) pair and asserts the projection's verdict equals
`AgentCommandApplier.Apply`'s outcome — with `ValidateBudgetExtension` used for `ExtendBudget`, whose submit path judges
eligibility before the Gateway call. It also pins the paused and finalizing behaviour, the `Capability`/`PolicyMissing`
refusals, the `Transition`-versus-`StateMachine` split, and the confirmation table.
[CommandPermissionEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/CommandPermissionEndpointTests.cs) proves
over HTTP that a token without `budget` sees `Refused(Capability)` naming `budget` and that the same submission is `403`
with the same capability; that a token without `steer` on a finalizing run — a state that would also refuse `Steer` —
gets the capability answer and the `403` naming it, which pins the gate-before-handler order end to end; that every enum
type is listed; that `deliveryModes.status` is the literal word `unknown` with no mode advertised; and
the `404` and `401` boundaries.
