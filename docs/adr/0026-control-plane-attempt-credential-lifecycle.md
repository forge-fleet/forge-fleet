# ADR-0026: The Control Plane owns the attempt credential — mint at claim, revoke per transition

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                |
| ---------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope; **superseded in part** — [ADR-0031](0031-capabilities-as-authorization-policies.md) replaces the `422` capability gate with a `403` authorization policy)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                 |
| **Date**         | 2026-12-05                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                     |
| **Spec**         | [§9.1 Command authorization and precedence](../../SPEC.md#91-command-authorization-and-precedence) · [§11.3 Leases and fencing](../../SPEC.md#113-leases-and-fencing) · [§15.2 Gateway MUSTs](../../SPEC.md#152-gateway-musts-lifecycle-accounting) · [§16.2 Commands](../../SPEC.md#162-commands) · [§16.4 Delivery and reconciliation](../../SPEC.md#164-delivery-and-reconciliation) · [§16.5 Budgets and soft termination](../../SPEC.md#165-budgets-and-soft-termination) · [§19 Reliability](../../SPEC.md#19-reliability-data-and-operations) · [§27 Contract status](../../SPEC.md#27-contract-status)                                                                                                                                                                                 |
| **Related**      | [ADR index](README.md) · [ADR-0018](0018-finalization-credential-spends-the-reserve.md) the finalization credential · [ADR-0019](0019-per-credential-request-counting.md) per-credential request allowance · [ADR-0021](0021-lease-lifecycle-and-expiry.md) leases and fencing · [ADR-0022](0022-command-delivery-pull.md) command delivery pull · [ADR-0023](0023-durable-agent-event-log.md) durable event log · [ADR-0008](0008-attempt-scoped-llm-tokens.md) attempt-scoped tokens · [ADR-0011](0011-stateless-services-and-grant-persistence.md) stateless services · [ADR-0004](0004-postgresql-storage.md) storage                                                                                                                                                                      |
| **Verification** | [PostgresLeaseStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresLeaseStoreTests.cs) · [PostgresAgentRunStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresAgentRunStoreTests.cs) · [PostgresCommandDeliveryStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresCommandDeliveryStoreTests.cs) · [GatewayConfigurationTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/GatewayConfigurationTests.cs) · [HttpLifecycleGatewayClientTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/HttpLifecycleGatewayClientTests.cs) · [PostgresGrantStoreTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/PostgresGrantStoreTests.cs) · [AgentCommandEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentCommandEndpointTests.cs) |

## Context

[ADR-0008](0008-attempt-scoped-llm-tokens.md) fixed the credential model: the agent holds an opaque,
short-lived attempt token and never the provider key. [ADR-0018](0018-finalization-credential-spends-the-reserve.md)
and [ADR-0019](0019-per-credential-request-counting.md) then split that token into two scopes over one
ledger — an ordinary credential that cannot touch the finalization reserve, and a finalization credential
that can — and made the request allowance per credential under one attempt-wide ceiling. The Gateway
mints, revokes, and accounts for both.

What none of those records settled is **who calls the Gateway, and when**. Before this change the
Control Plane had no Gateway client at all: the Gateway could mint a credential, but nothing asked it to,
so an agent had no token to present and the finalization reserve stayed unreachable in the running system
even though [ADR-0018](0018-finalization-credential-spends-the-reserve.md) made it reachable in principle.
The spec states the invariants — [§15.2](../../SPEC.md#152-gateway-musts-lifecycle-accounting) "On
transition to `Finalizing`, ordinary LLM access is replaced by a limited finalization scope", LLM-01
"issue an opaque, short-lived token per attempt", LLM-04 "token revocation must work regardless of agent
state", [§9.1](../../SPEC.md#91-command-authorization-and-precedence) "an agent cannot raise its own
limits" — but leaves the ownership and ordering to the implementation. [§27](../../SPEC.md#27-contract-status)
recorded the token as `PoC` with no live mint path.

Four questions had no spec answer:

1. **Where does the mint happen — at run creation, at claim, or in the Worker?** A token minted before a
   worker holds the run is a credential nobody can use and an expiry that starts too early.
2. **How does the raw token reach the agent without being stored?** The Control Plane persists a run and
   a command; a credential in a column is a credential a second reader, a backup, and an event payload
   can see.
3. **What happens to a credential when a lease is lost and the run is claimed again at a higher epoch, or
   when the run leaves `Running`?** LLM-04 says revocation must work regardless of agent state; the
   transition table says `Kill` is immediate access revocation.
4. **Who may raise a budget, and how does the Gateway and the Control Plane agree on the order?** [§9.1](../../SPEC.md#91-command-authorization-and-precedence)
   requires a separate capability; the Gateway owns the ledger and the Control Plane owns the run row,
   and the two must not commit an extension out of order.

## Decision

### The Control Plane mints at claim, after a commit, and requeues on failure

A claim that finds a `Pending` run commits the lease, the `Pending → Starting` transition, the epoch
advance, and the `RunLeased` event first, then calls the Gateway. **Commit-then-mint**, not mint-inside
the transaction: the Gateway is another process on another host, and holding a database transaction open
across an HTTP call to it would couple the platform's lock duration to a network round trip. The mint
failure path is then explicit instead of implied — the claim ends the lease it just wrote and, when the
run never left `Starting`, returns it to `Pending` through the edge [ADR-0021](0021-lease-lifecycle-and-expiry.md)
already owns, and the endpoint answers `503` with `reason: CredentialMintFailed`. Nothing is silently
granted without a credential, and nothing is silently failed without a requeue.

The raw token is returned to the caller only in the `201` claim body
([`LeaseResponse.AttemptToken`](../../src/ForgeFleet.ControlPlane/Leases/LeaseResponse.cs)); the run row
persists **metadata only** — `CredentialExpiresAt`, `CredentialRequestLimit`,
`CredentialMaxConcurrentRequests`, `CredentialInputTokenLimit`, `CredentialOutputTokenLimit`
([`AgentRunRecord`](../../src/ForgeFleet.ControlPlane/Persistence/AgentRunRecord.cs)). The token is never
written to a column, an event payload, or a log line; the Gateway likewise stores only its hash. That is
the same "confine the credential to the process that uses it" shape [ADR-0008](0008-attempt-scoped-llm-tokens.md)
chose.

**A re-claim revokes before it mints.** When the claim picks up a run whose row already records a
credential expiry, it issues `DELETE /v1/attempt-grants/{attemptId}` (all scopes) and only after a
successful revoke does it mint the ordinary scope again. A failed revoke is a `503` and the run requeues;
the previous credential is never left live while a second one is handed out. This is the LLM-04 rule that
a revoked token must stop working regardless of what the agent is doing, applied to the one moment the
holder changes.

### The raw credential is one-shot by design, deliberately not at-least-once

[§16.4](../../SPEC.md#164-delivery-and-reconciliation) makes **commands** at-least-once: a worker that
loses the response asks again and receives a redelivery. The credential is the opposite, and that is a
choice, not an oversight:

- The ordinary credential is delivered **once**, in the claim response that minted it. A redelivered
  lease response does not carry a second token, because the row it would be read from holds only metadata.
  Minting again on every retry would mint credentials faster than anyone can revoke them.
- The finalization credential is delivered **once**, in the first delivery of a `Finalize` command on a
  run still in `Finalizing`
  ([`MintFinalizationCredentialAsync`](../../src/ForgeFleet.ControlPlane/Deliveries/PostgresCommandDeliveryStore.cs)).
  A redelivery of the same command carries `Attempt = 2` or more and no token; the mint is keyed to
  `delivery.Attempt == 1`, so the pull can retry the *delivery row* without ever minting twice.

The reasoning: a credential is not idempotent by replay, it is idempotent by **scope and expiry**. The
agent that missed the response did not receive a token; the one that received it has one, and its expiry
and limits are readable from the run inspection endpoint. Re-delivering a secret would multiply live
secrets to solve a problem the expiry already bounds. A lost finalization token is therefore a lost
finalization window, not a silent success — the next `Finalize` attempt reaches the Gateway through a
command the operator can reissue, and the transition it caused is still recorded. The `Attempt` count on
the delivery row remains the at-least-once signal for the command itself
([ADR-0022](0022-command-delivery-pull.md)); only the token is one-shot.

A mint failure for a finalization credential is **not** a one-shot loss either: the pull throws
`LifecycleGatewayUnavailableException`, the delivery row is not committed, and the endpoint answers `503`
so the next poll retries the first delivery and re-mints. A retry that mints a second finalization
credential supersedes the first — the Gateway withdraws the attempt's earlier finalization credential and
recomputes the attempt-wide request ceiling from the **live** credentials only — so a re-mint never
compounds the ceiling ([`PostgresGrantStore.RegisterAsync`](../../src/ForgeFleet.LlmGateway/Persistence/PostgresGrantStore.cs));
`RepeatedFinalizationMintDoesNotCompoundTheRequestCeiling` fails without it.

### Revocation follows the transition, and only a real revoke emits an event

`PostgresAgentRunStore` decides a command, then asks the Gateway to revoke before it commits the new
state ([`RevokeCredentialAsync`](../../src/ForgeFleet.ControlPlane/AgentRuns/PostgresAgentRunStore.cs)):

- `Running/Paused → Finalizing` revokes the **ordinary** scope. The finalization credential that the
  following `Finalize` delivery mints is what replaces it ([ADR-0018](0018-finalization-credential-spends-the-reserve.md)).
- `Terminating`, `Checkpointing`, and `Finished` revoke **all** scopes — `null` scope, every credential for
  the attempt. That is the terminal access end LLM-04 and [§9.1](../../SPEC.md#91-command-authorization-and-precedence)
  require, and the reason `Kill` needs no LLM cooperation.

A revoke that fails is a `503` (`reason: CredentialOperationFailed`) and a rollback: the command, the
state change, and the event are not committed, and the caller retries. **`CredentialRevoked` is appended
only when the Gateway actually withdrew a credential.** The Gateway answers `200 { revoked: n }` for an
attempt it knows and `404` for one it has never seen. A count of zero is not a failure — it is the
desired end state — and it is exactly the Kill-during-`Finalizing` case: the transition to `Finalizing`
already revoked the ordinary scope, the finalization credential is minted only on the first `Finalize`
pull, and a `Kill` in that window must terminate the run rather than be refused for having nothing left
to withdraw ([SPEC §16.2](../../SPEC.md#162-commands), [§9.1](../../SPEC.md#91-command-authorization-and-precedence)).
A `404` is a genuine fault and stays a `503` with no event. A Gateway that answers `5xx` (or a proxy in
front of it that does) is the same `503`: the client throws `LifecycleGatewayUnavailableException`, and
every revoke call site — the claim's re-claim revoke, the compensating revoke after a failed metadata
write, and the transition revoke in `SubmitAsync` — catches that type alongside a transport exception, so
it requeues or rolls back rather than escaping as an unhandled `500` that would strand a committed lease.
The event vocabulary already had the name
([`AgentEventNames`](../../src/ForgeFleet.Contracts/Events/AgentEventNames.cs)); this change gives it a
producer for the two scopes.

### A `Finalize` overtaken by `Kill` is `Superseded`, never delivered, never minted

`Finalize` is accepted while the run is `Running`, moving it to `Finalizing`. If `Kill` is accepted before
the worker polls, the run is `Terminating` and its credentials are revoked. The queued `Finalize` must then
not be handed over: handing it over would mint a finalization credential on a run the operator has already
killed, which is exactly the "immediate access revocation" [§16.2](../../SPEC.md#162-commands) says `Kill`
is. The pull therefore checks the run state under its row lock and, for a `Finalize` whose run is no longer
`Finalizing`, advances the delivery to the terminal `Superseded` status with
`Result = "StaleAfterTermination"` ([`TerminalOutcome`](../../src/ForgeFleet.ControlPlane/Deliveries/PostgresCommandDeliveryStore.cs)).
`Superseded` is terminal in the cursor: the command is never re-offered in this epoch or a successor, and
it is reported as `CommandFailed` with status `Superseded` so history says "accepted, will never run"
rather than leaving it looking pending.

### The Gateway is disabled by default and the host refuses to start misconfigured

`LlmGateway:Enabled` defaults to false. When it is true, the host validates at construction
(`IOptions<GatewayOptions>.ValidateOnStart`) that `LlmGateway:BaseUrl` is an absolute URI and
`LlmGateway:OperatorToken` is present
([`Program.cs`](../../src/ForgeFleet.ControlPlane/Program.cs)). Missing coordinates are a **startup
failure**, not a runtime `503` on every claim: a Control Plane configured to mint but unable to
authenticate would answer every claim with a credential failure, which [§19](../../SPEC.md#19-reliability-data-and-operations)
calls out as the silent degradation to avoid. Disabled means the fail-closed
[`DisabledLifecycleGatewayClient`](../../src/ForgeFleet.ControlPlane/DisabledLifecycleGatewayClient.cs)
answers "no credential", and a claim still succeeds because this build's Worker does not present one yet.

### `ExtendBudget` is capability-gated, validated before the Gateway, and serialized on the run row

`ExtendBudget` is an operator command ([§16.2](../../SPEC.md#162-commands)) and [§9.1](../../SPEC.md#91-command-authorization-and-precedence)
makes raising a budget its own capability. *(The `422` / `BudgetCapabilityRequired` gate originally recorded here is
superseded by [ADR-0031](0031-capabilities-as-authorization-policies.md): the capability is now a named authorization
policy and a missing one is refused `403` by the pipeline, before this handler runs.)*

Past that gate, the ordering is three steps in one run-row lock:

1. **A pure Contracts decision runs first.** `AgentCommandApplier.ValidateBudgetExtension` checks version,
   expiry, state acceptance, and positive limits and returns `Applied` or a rejection with no side effect.
   The Gateway is not called for a command that cannot apply — a stale version, an expired command, or a
   malformed one costs no external mutation.
2. **Only then is the Gateway called.** `PUT /v1/attempt-grants/{attemptId}/budget` raises input, output,
   request, and concurrency limits **atomically** under the grant row locks and refuses a ceiling below
   committed usage or outstanding reservations; that refusal is `409` at the wire, mapped to
   `BelowConsumedUsage`, persisted as a `422` decision with the run row unchanged. Every value is a ceiling
   the operator may lower but never raise past Gateway policy: `GrantService` clamps input, output, and
   request to `InputTokenLimitPerAttempt`, `OutputTokenLimitPerAttempt`, and `RequestsPerAttempt` exactly as
   a mint does, and refuses a concurrency outside `MaxConcurrentRequestsPerAttempt`, so this endpoint cannot
   widen policy the mint path would not ([§15.2](../../SPEC.md#152-gateway-musts-lifecycle-accounting)). The
   `200` response carries the limits the Gateway **enforced**, and the Control Plane records those, not the
   request, so `GET /v1/agent-runs/{id}` never advertises a ceiling above the ledger
   ([`HttpLifecycleGatewayClient`](../../src/ForgeFleet.ControlPlane/HttpLifecycleGatewayClient.cs)). A
   transport failure or a non-`409` failure maps to `Unavailable`, rolls back, and answers `503` — never a
   silent success.
3. **The run-row lock spans all of it.** Command submissions take `SELECT … FOR UPDATE` on the run row
   before deciding ([`RowLocks.LockRunAsync`](../../src/ForgeFleet.ControlPlane/Persistence/RowLocks.cs)),
   so a competing command waits for a Gateway mutation to commit and then validates against the new
   version. Without the lock, a `Kill` could decide from a version the extension is about to replace and
   mutate the ledger out of order.

The four requested limits are persisted on the command row (`ExtensionInputTokenLimit`, …) and included in
`AgentCommandApplier.IsSameIntent`. A reused idempotency key with different limits is therefore
`IdempotencyKeyReuse`, not a replay of the earlier `Applied` — the caller is told the new instruction was
not accepted rather than left believing it was. Re-submitting the same limits replays the stored decision
without a second Gateway call.

## Consequences

- The Control Plane now reaches the Gateway on three paths — claim mint, transition revoke, and budget
  extension — and each has an explicit `503`-and-retry failure instead of a silent no-op. A Gateway outage
  stops new attempts from starting but does not corrupt a run: the claim requeues and the command rolls back.
- The run row holds credential **metadata**, never the token. A database backup, a log line, or an event
  payload cannot leak a usable credential, and the Gateway's hash is the only durable trace.
- A lost claim response loses that credential. The remedy is the credential's own expiry and a fresh claim
  at a higher epoch, not a redelivery; that is a smaller secret population at the cost of a re-claim.
- `Kill` and the terminal transitions now depend on a reachable Gateway to commit. That is the intended
  trade: a run that cannot be shown to have lost its access is not reported as terminated. The retry is
  the operator's, and the state stays where it was.
- **Out of scope, stated plainly.** The Worker parses `AttemptToken` and `FinalizationToken` from the claim
  and command responses ([`WorkerLease`](../../src/ForgeFleet.Worker/WorkerLease.cs),
  [`WorkerCommand`](../../src/ForgeFleet.Worker/WorkerCommand.cs)) and carries them no further: it does not
  inject either token into a runtime, because no Pod or adapter exists to receive one. Streaming usage
  accounting and Kubernetes lifecycle are likewise unchanged. [§27](../../SPEC.md#27-contract-status) says
  so rather than implying a live path.

## Verification

`dotnet test ForgeFleet.sln`. Against real PostgreSQL through Testcontainers and the real Gateway pipeline:

- `ClaimMintsOrdinaryCredentialAndReclaimRevokesPreviousBeforeMintingAgain` — the first claim mints
  `Ordinary`; the re-claim at the next epoch revokes **all** before it mints again, in that order.
  Removing the revoke-before-mint fails it.
- `ClaimCredentialFailureIsDistinctAndLeavesNoUsableLease` and
  `ClaimFailedCredentialWithdrawalDoesNotAppendCredentialRevokedEvent` — a failed mint or revoke is a
  distinct claim outcome that leaves the run `Pending` with no live lease and no `CredentialRevoked`
  event. Removing the requeue leaves a run stuck in `Starting`.
- `ClaimAndCommand_SerializeOnTheRunRow` — a claim that pauses after reading the sequence blocks a
  submission, which then conflicts on the stale version rather than writing a command from a run state
  the claim is about to replace. Removing the run lock fails it.
- `FinalizeRevokesOrdinaryCredentialAndKillRevokesAll` — `Finalize` revokes `Ordinary` and emits
  `CredentialRevoked`; `Kill` revokes `all`. `FailedCredentialRevokeDoesNotPersistCommandOrSuccessfulRevocationEvent`
  — a failed revoke persists neither the command nor the successful event.
- `FinalizationCredentialIsDeliveredOnceAndNeverPersistedOrLogged` — the first pull carries the token, a
  retry carries none, the Gateway is minted exactly once, and no persisted row or event contains the
  token string. `PostgresGrantStoreTests.RepeatedFinalizationMintDoesNotCompoundTheRequestCeiling` —
  a re-mint supersedes the earlier finalization credential, so the attempt-wide request ceiling does not
  grow.
- `FinalizeSupersededByKill_IsNotDelivered_AndMintsNoCredential` — the stale `Finalize` is `Superseded`
  with `StaleAfterTermination`, no credential is minted, and it is never re-offered;
  `FinalizeInFinalizing_StillDeliversCredential` proves the same path still delivers a live finalization;
  `FinalizationMintFailureRollsBackDeliveryForRetry` proves a mint failure commits no delivery row and no
  `CommandDelivered`.
- `GatewayConfigurationTests` — `EnabledWithoutOperatorToken_FailsAtStartup` and
  `EnabledWithRelativeBaseUrl_FailsAtStartup` fail host construction, not a request.
- `HttpLifecycleGatewayClientTests.Budget409IsBelowConsumedUsageAnd503IsUnavailable` — the wire mapping
  the Control Plane depends on; `RevokeNotFoundIsUnknownAndEmptyWithdrawnIsSuccess` — a `404` is an unknown
  attempt, while a `200 { revoked: 0 }` is a successful no-op, so a `Kill` with nothing live is not refused;
  `Budget200CarriesTheEnforcedLimitsTheControlPlaneMustRecord` — the enforced limits, not the request, are
  what the run records.
- `PostgresLeaseStoreTests.Claim_ReclaimRevokeThrowingUnavailableIsA503AndRequeuesRatherThanA500` — a
  Gateway `5xx` (the client's `LifecycleGatewayUnavailableException`) is caught and requeues the run rather
  than escaping as a `500` over the committed lease.
- `PostgresAgentRunStoreTests.KillWhileFinalizingWithNothingLiveIsAccepted_NotRefused503` — a `Kill`
  submitted while `Finalizing` has already revoked the ordinary scope but no finalization credential
  exists yet terminates the run, does not call the Gateway for a nonexistent withdraw in a way that fails,
  and appends no false `CredentialRevoked`.
- `PostgresAgentRunStoreTests` — `BudgetExtension_AcceptedPathAppliesAllLimitsAfterGatewayValidation`,
  `BudgetExtension_BelowConsumedUsageIs422DecisionWithoutRunMetadataMutation`,
  `BudgetExtension_GatewayUnavailableReturnsFailureWithoutPersistingRunChanges`,
  `BudgetExtension_StaleVersionDoesNotCallGatewayOrMutateLedger`,
  `BudgetExtension_ExpiredAndWrongStateDoNotCallGateway` (validate before mutate),
  `BudgetExtension_SerializesCompetingCommandBeforeGatewayMutation` and `ClaimAndCommand_SerializeOnTheRunRow`
  (the run-row lock), `BudgetExtension_ReusedKeyWithDifferentLimits_Conflicts_AndDoesNotReplay` and
  `BudgetExtension_ResubmittedWithSameLimits_Replays` (extension values in the intent).
- `AgentCommandEndpointTests.ExtendBudget_Is403_WhenTheCallerLacksBudgetCapability_AndTheHandlerNeverRuns` — the
  `budget` capability gate, now `403` from the authorization pipeline ([ADR-0031](0031-capabilities-as-authorization-policies.md)).
- `PostgresGrantStoreTests.BudgetExtensionUpdatesTheLedgerConcurrencyLimit` — the Gateway applies the new
  concurrency limit to the live ledger; `BudgetExtensionRejectsConcurrencyOutsideGatewayPolicy` — a policy
  refusal rather than a silent clamp. `RevokingTheOrdinaryScope_LeavesTheFinalizationCredentialUsable` and
  `RevokingWithoutAScope_WithdrawsBothCredentials` pin the scope semantics the transitions rely on.

What these tests do not prove: that a real container runs with one of these tokens, or that the Supervisor forwards it
to a real engine — [ADR-0029](0029-supervisor-fake-runtime-adapter.md) forwards the attempt token into the fake adapter,
but no Copilot adapter exists, so the token's use against the Gateway is unverified; that a real Kubernetes workload
ever holds one; and mutual TLS or attestation on the Control Plane → Gateway channel, which remains open in
[§25](../../SPEC.md#25-open-decisions-and-adr-backlog).
