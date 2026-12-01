# ADR-0007: Command application as one Contracts function

|                  |                                                                                                                                                                                                                                                                                                                                                  |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**       | Accepted                                                                                                                                                                                                                                                                                                                                         |
| **Date**         | 2026-12-01                                                                                                                                                                                                                                                                                                                                       |
| **Spec**         | [§9.1 Command precedence](../../SPEC.md#91-command-authorization-and-precedence) · [§11.2 AgentRun](../../SPEC.md#112-agentrun) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.2 Commands](../../SPEC.md#162-commands) · [§16.4 Delivery and reconciliation](../../SPEC.md#164-delivery-and-reconciliation) |
| **Related**      | [ADR index](README.md) · [ADR-0001](0001-dotnet-modular-monolith.md) · [ADR-0004 storage](README.md) (pending)                                                                                                                                                                                                                                   |
| **Verification** | [AgentCommandApplierTests](../../tests/unit/ForgeFleet.Contracts.Tests/AgentCommandApplierTests.cs) · [AgentCommandEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentCommandEndpointTests.cs)                                                                                                                                   |

## Context

Changing a run has to answer five questions in a fixed order, and the answers must not
depend on which process asks. [SPEC §12.3](../../SPEC.md#123-control-plane-api--agent-runs)
calls command submission "single control entry point"; if the API, a scheduler, and a
reconciliation job each re-derived legality, the
[§11.2](../../SPEC.md#112-agentrun) table would silently fork.

The questions are [§16.4](../../SPEC.md#164-delivery-and-reconciliation) idempotency,
[§12.3](../../SPEC.md#123-control-plane-api--agent-runs) optimistic concurrency, command
expiry, the [§9.1](../../SPEC.md#91-command-authorization-and-precedence) acceptance
predicate, and the transition table itself. Two of those already exist as predicates
(`AgentCommand.IsAcceptableIn`, `AgentRunTransitions.CanTransition`); re-implementing
either would duplicate the rule it encodes.

## Decision

One **pure** function,
`AgentCommandApplier.Apply(AgentRun, AgentCommand, CommandDecision?, DateTimeOffset)`, in
`Contracts`, returns a closed result type: `Applied(AgentRunState)` / `Rejected(reason)` /
`Conflict(reason)`, with reasons as enums rather than strings. It checks in the order listed
above and stops at the first failure, so an earlier refusal is never masked by a later one.

The function takes the prior decision for this command as a parameter rather than reading or
writing any history of its own. Persistence belongs to the store (ADR-0004), which keeps this
assembly free of I/O and keeps `AgentRun` a reloadable aggregate instead of an unbounded log.

A few rules are worth recording because they are easy to get wrong:

- **A conflict is not recorded; a rejection is.** A stale version is expected to be retried
  with a corrected one, so recording it would permanently refuse a legitimate retry. A
  rejection is a decision about the command itself and must replay. The store enforces this by
  persisting nothing for a conflict.
- **A duplicate is matched on caller-supplied intent, not server-assigned fields.** A
  retried HTTP request gets a fresh `CommandId`, `Sequence`, `CreatedAt`, and `ExpiresAt`;
  comparing those would make every retry look new.
- **Only terminal commands set an outcome.** `Kill`/`Cancel`/`Finalize` set
  `Killed`/`Cancelled`/`Completed`; `Steer`/`Pause`/`Resume`/`Checkpoint`/`RequestStatus`
  return a state change and no outcome, because inventing one would misreport why a run
  ended.
- **`ExtendBudget` is refused as `NotImplemented`.** Applying it unreconciled would raise a
  cap that is already spent, which [§16.9](../../SPEC.md#169-declarative-policy) forbids. An
  unsupported case is an explicit error, never a silent no-op
  ([§16.3](../../SPEC.md#163-steering-modes)).
- **An accepted instruction-only command still advances the version**, so a command written
  against the pre-acceptance view conflicts instead of being applied twice.

`PostgresAgentRunStore` (ADR-0004) is a delivery mechanism, not a second copy of these rules:
it allocates the sequence number, loads the prior decision, and delegates every decision to the
applier.

## Consequences

- The rules are testable without a database and cannot drift between hosts.
- Allocating the sequence in the store rather than `Contracts` keeps the applier free of
  persistence concerns, but means a second store implementation must reproduce the
  "conflicts do not consume a number" rule.
- A caller that forgets to pass the prior decision turns every retry into a fresh command. The
  store is the only expected caller, and it always loads by idempotency key first.
- The Development-only authentication handler exists so the endpoint is exercisable before
  [ADR-0003](README.md) lands. Any other environment registers no scheme and answers 401.

## Verification

`dotnet test ForgeFleet.sln`. The Contracts tests cover each rejection and conflict reason,
the check ordering, and that a duplicate does not advance state or version; the endpoint
tests boot the real pipeline and cover 202/409/422/404/401/400 plus sequence stability
across a redelivery.
