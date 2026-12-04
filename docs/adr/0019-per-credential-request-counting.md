# ADR-0019: The request allowance is per credential, over one attempt-wide ceiling

|                  |                                                                                                                                                                                                                                                                                                                                                 |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                                                                             |
| **Date**         | 2026-12-04                                                                                                                                                                                                                                                                                                                                       |
| **Gap closed**   | Makes the finalization reserve reachable for *requests*, which [ADR-0018](0018-finalization-credential-spends-the-reserve.md) made reachable only for **tokens**. This is [#17](https://github.com/forge-fleet/forge-fleet/issues/17).                                                                                                          |
| **Spec**         | [§15.2 Gateway MUSTs](../../SPEC.md#152-gateway-musts-lifecycle-accounting) · [§16.5 budgets and soft termination](../../SPEC.md#165-budgets-and-soft-termination) · [LC-03](../../SPEC.md#202-lifecycle-lc) · [§11.2 `Running → Finalizing`](../../SPEC.md#112-agentrun)                                                                        |
| **Related**      | [ADR index](README.md) · [ADR-0012 leases](0012-crash-safe-in-flight-request-accounting.md) · [ADR-0015 claim-scoped reservations](0015-claim-scoped-budget-reservations.md) · [ADR-0017 lapsed lease holds the reservation](0017-lapsed-lease-holds-the-reservation.md) · [ADR-0018 the finalization credential](0018-finalization-credential-spends-the-reserve.md) |
| **Verification** | [PostgresGrantStoreTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/PostgresGrantStoreTests.cs) · [GatewayMeteringTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/GatewayMeteringTests.cs) · [ModelAccessGrantTests](../../tests/unit/ForgeFleet.Contracts.Tests/ModelAccessGrantTests.cs)                                          |

## Context

[ADR-0018](0018-finalization-credential-spends-the-reserve.md) gave the finalization reserve a
credential to be spent by: a second token with `GrantScope.Finalization` that shares the attempt's one
ledger. That made the reserve reachable for **token budgets** — `TryReserve` takes
`allowFinalizationReserve` from the credential's scope — but not for the **request** cap:

- `RunBudgetState.TryReserve` has `allowFinalizationReserve` for input and output tokens, and no
  equivalent for requests.
- `ModelAccessGrant.Evaluate` and `EvaluateAnyModel` deny with `RequestLimitReached` on
  `requestsUsed >= RequestLimit`, before the scope is ever consulted, and `requestsUsed` was the
  grant-wide `RequestsUsed`.
- `TryBeginRequestAsync` incremented `record.RequestsUsed`, one counter shared by both credentials.

The result was the wrong way round. [§11.2](../../SPEC.md#112-agentrun) routes `Running → Finalizing`
on the **soft limit**, and [§16.5](../../SPEC.md#165-budgets-and-soft-termination) defines the soft
limit as the point where only the reserve remains. The request cap is a whole-attempt budget (default
300), so an attempt that reaches a soft limit has very likely spent it — and the one path the spec
names for finalization was the path on which finalization was refused, now on requests instead of
tokens. [LC-03](../../SPEC.md#202-lifecycle-lc) ("new ordinary work blocked by the Gateway; only the
finalization reserve is available") was true for budget and false for requests.

A second defect sat in the same code: a finalization mint's own `RequestLimit` was discarded.
`GrantService.MintAsync` clamped it, then `RegisterAsync` skipped the grant upsert because the
credential attached to an existing ledger, so the number the caller asked for never took effect and
the attempt kept the ordinary limit forever.

## Decision

**The request allowance belongs to the credential; the attempt-wide total remains one ceiling.**

- **`llm_grant_credentials.RequestLimit` and `RequestsUsed`.** The allowance and its counter move onto
  the credential, exactly as the scope did in
  [ADR-0018](0018-finalization-credential-spends-the-reserve.md). An ordinary credential carries the
  attempt's ordinary cap; a finalization credential carries its own, which is the number the operator
  asks for. Admission is therefore decided against the presenting credential's counter, not the
  attempt's.
- **The attempt ceiling is the sum, kept on the grant row.** `GrantRecord.RequestLimit` stays the
  attempt-wide limit and is recomputed as the sum of the credentials' allowances on every
  registration. `TryBeginRequestAsync` checks it after the credential check, in the same locked
  transaction, so ordinary and finalization together cannot exceed what the attempt agreed to. This is
  structural rather than a rule to remember: the same column also drives
  `RunBudgetState.RequestLimit`, so a request cannot take the attempt past the budget arithmetic either.
- **The credential is the only source of scope and allowance.** The store reads both from the
  credential row it already locks. Nothing on the request selects a scope, an allowance, or a
  reserve, so an agent cannot raise its own limits ([§15.1](../../SPEC.md#151-functional-requirements)).
  The ordinary credential's counter is untouched by anything the finalization credential does, and it
  is still refused at its own cap.
- **A finalization mint's request allowance is honoured or defaulted, never dropped.** A finalization
  mint that names `RequestLimit` gets it, clamped by policy. One that does not gets
  `GatewayOptions.FinalizationRequestAllowance` (default 20), not `RequestsPerAttempt`: §15.2 calls it
  a *limited* finalization scope, so the default is the amount needed to write a summary and a
  report, not to carry on the attempt.
- **The migration backfills.** The allowance is copied from the grant row's `RequestLimit` and the
  spend from the grant row's `RequestsUsed` onto the credential whose hash is the grant's key — the
  token every earlier request presented, since no finalization credential could exist yet. Without
  this, the new column's default of zero would refuse every already-minted token on its next request.

This supersedes nothing: [ADR-0018](0018-finalization-credential-spends-the-reserve.md)'s invariant is
intact — **one ledger, no budget beyond the overall hard limit** — and this ADR is the request-counter
half of the same "what the credential, not the request, decides" rule.

## Consequences

- **The reserve is reachable for the path it exists for.** An attempt that has spent its whole ordinary
  request cap can still finalize through the finalization credential, which is the scenario
  [§11.2](../../SPEC.md#112-agentrun) describes. The reserve is no longer spent-in-name-only on the
  soft-limit path.
- **The ceiling is a sum, not a shared pool.** An ordinary mint alone behaves as before: its allowance
  is the attempt's limit. A finalization mint widens the ceiling by exactly its own allowance and no
  more, so "no budget beyond the overall hard limit" holds while the finalizing scope is genuinely
  limited.
- **Revocation stays credential-scoped.** The transition still revokes `Ordinary` and mints
  `Finalization`; the ordinary credential's counter is simply no longer the number that gates the
  finalization request. Nothing about revocation changes.
- **Three counters move together.** `record.RequestsUsed`, `credential.RequestsUsed`, and the claim
  row are written in the claim transaction. A settle, charge, or release that removes the claim does
  not lower either counter, matching the existing rule that ending a request never gives back a
  request slot's count.
- **A credential's snapshot shows its own slice, not the attempt ceiling.** `GrantSnapshot.Grant` is
  the presenting credential's view, so its `RequestLimit` is that credential's allowance. The attempt
  ceiling is on `GrantSnapshot.Budget.RequestLimit`, which is what the reservation arithmetic uses.
  This is deliberate: admission must compare like with like, and comparing a credential's count with
  the attempt's ceiling would refuse a finalizing credential on ordinary work's spend.
- **Still out of scope:** attribution of a finalization request in usage records as distinct from
  ordinary work (SPEC LLM-05 records the model, not the scope), a Control Plane → Gateway channel to
  drive the transition automatically ([#10](https://github.com/forge-fleet/forge-fleet/issues/10)), and
  a per-scope metric.

## Verification

`dotnet test ForgeFleet.sln`.

- `PostgresGrantStoreTests.AFinalizingRun_CanSpendRequestsAfterOrdinaryWorkExhaustedTheCap` — spend the
  ordinary cap, assert `RequestLimitReached`, mint the finalization credential, assert its request is
  allowed, then assert ordinary is still refused. **Counting against `record.RequestsUsed` makes this
  fail**, which is the bug.
- `PostgresGrantStoreTests.OneRequestCeiling_BoundsOrdinaryAndFinalizationTogether` — both credentials
  spend their own allowance and the attempt is then refused to both, so per-credential counting did
  not become two ceilings.
- `PostgresGrantStoreTests.AttachingAFinalizationCredential_WidensTheCeilingByExactlyItsAllowance` —
  ordinary at its cap of 2 plus finalization's 2 gives exactly 4, and the fifth is refused; the
  ordinary credential's `RequestLimit` stays 2 while `Budget.RequestLimit` reads 4, showing the slice
  and the ceiling are distinct values.
- `PostgresGrantStoreTests.RegisteringAFinalizationCredential_DoesNotResetRequestSpend` — attaching
  leaves the ordinary credential's count alone.
- `GatewayMeteringTests.AFinalizingRun_IsNotRefusedBecauseItsOrdinaryRequestCapIsSpent` — the same
  sequence through the operator and wire surfaces, leaving the ordinary token unrevoked so the refusal
  that precedes the fix comes from the spent cap rather than from revocation.
- `GatewayMeteringTests.AFinalizationMintsRequestAllowance_TakesEffectRatherThanBeingDiscarded` — a
  finalization mint asking for a 1-request allowance is refused on its second request, so the number
  the caller passed bounds something.
- `ModelAccessGrantTests.ACredentialCarriesItsOwnRequestAllowance_NotTheAttemptCeiling` — the
  Contracts-level copy carries the credential's allowance and refuses at it.

What these tests do not prove: a running run driving the transition, for the same reason
[ADR-0018](0018-finalization-credential-spends-the-reserve.md) records — no component creates runs
yet. That remains PoC scope, in line with [M0 evidence](../m0-poc.md).
