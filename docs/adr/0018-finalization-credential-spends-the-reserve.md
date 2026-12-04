# ADR-0018: The finalization reserve is reachable only through a separate finalization credential

|                  |                                                                                                                                                                                                                                                                                              |
| ---------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                         |
| **Date**         | 2026-12-01                                                                                                                                                                                                                                                                                   |
| **Gap closed**   | Makes the finalization reserve reachable, which [ADR-0015](0015-claim-scoped-budget-reservations.md) left subtracted but unusable. This is the adjacent finding recorded in [#15](https://github.com/forge-fleet/forge-fleet/issues/15).                                                  |
| **Spec**         | [§15.2 Gateway MUSTs](../../SPEC.md#152-gateway-musts-lifecycle-accounting) · [LLM-01, LLM-02, LLM-04](../../SPEC.md#151-functional-requirements) · [LC-03](../../SPEC.md#202-lifecycle-lc) — LC-03's request half follows in [ADR-0019](0019-per-credential-request-counting.md) |
| **Related**      | [ADR index](README.md) · [ADR-0008 attempt-scoped tokens](0008-attempt-scoped-llm-tokens.md) · [ADR-0015 claim-scoped reservations](0015-claim-scoped-budget-reservations.md) · [ADR-0016 charge on cancel](0016-cancel-and-failure-charge-the-reservation.md) · [ADR-0019 per-credential request counting](0019-per-credential-request-counting.md) · [M0 evidence](../m0-poc.md) |
| **Verification** | [PostgresGrantStoreTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/PostgresGrantStoreTests.cs) · [GatewayMeteringTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/GatewayMeteringTests.cs)                                                                                            |

## Context

[ADR-0015](0015-claim-scoped-budget-reservations.md) records the finalization reserve on the grant and
subtracts it from ordinary usable budget. Nothing ever passed `allowFinalizationReserve: true`, so the
reserve was *unreachable*: the attempt paid for it in reduced headroom and no path could spend it. The
direction is safe but wrong — a finalizing run hits `BudgetExhausted` on budget that exists for exactly
that purpose, which fails [§15.2](../../SPEC.md#152-gateway-musts-lifecycle-accounting)
("Prevent ordinary requests from consuming the finalization reserve" presumes *something* may).

The obvious fix — put the flag on the mint request and let the caller set it — is the wrong one. The
ordinary attempt token lives in the untrusted workspace ([ADR-0008](0008-attempt-scoped-llm-tokens.md)),
so a flag the agent can set is the agent raising its own ceiling, which SPEC §15.1 states plainly as "An agent cannot raise its own limits."
 It also cannot express "replaced": a flag on the existing grant can only say "also allowed".
And `RevokeAsync` was all-or-nothing across the attempt, so there was no way to hold ordinary and
finalization access at once, which is what the transition needs.

## Decision

**The finalization reserve is reached through a second credential, and both credentials spend one
ledger.**

- **`GrantScope`** — `Ordinary` or `Finalization` — is part of the grant contract, and
  `ModelAccessGrant.MayUseFinalizationReserve` derives from it. Whether the reserve is reachable is a
  property of the credential, never a parameter a request carries.
- **A credential is a row, not the grant key.** `llm_grant_credentials` maps a presented token hash to
  the grant row it spends plus its scope. One attempt therefore has an ordinary credential and, on the
  transition to finalizing, a finalization credential. Claims stay keyed by the grant, so both
  credentials share one concurrency cap as well as one budget.
- **One ledger, structurally.** A finalization mint attaches to the attempt's existing grant row
  (`FindLedgerKeyAsync`); it does not mint a second one. A second row would carry its own
  `ActualInputTokens`, so each credential would believe it had full headroom — two rows, one ceiling,
  the unsafe failure this ADR exists to prevent. `RegisterAsync` only upserts the grant row when the
  credential is the one that opens the ledger, so attaching cannot shrink or reset the attempt's limits
  and accounting. That makes "no budget beyond the overall hard limit" a property of the schema rather
  than a rule to remember.
- **`TryBeginRequestAsync` reserves with the credential's scope.** The store reads the credential, and
  passes `allowFinalizationReserve: credential.Scope == Finalization`. The agent's ordinary token can
  never take that branch, because the branch is chosen from the stored credential, not from the request.
- **Revocation is credential-scoped, with an explicit "all".** `RevokeAsync(attemptId, scope, …)` with a
  named scope withdraws only that credential — the transition passes `Ordinary` to end ordinary access
  while finalization remains usable. A null scope withdraws every credential *and* records
  `RevokedAt` on the grant row, which is the hard limit and the operator path. An unknown scope in the
  query string is refused rather than widened to "all", following the explicit-error rule of
  [§15.2](../../SPEC.md#152-gateway-musts-lifecycle-accounting) rather than a silent substitution.
- **The migration backfills.** Every grant already issued was an ordinary credential whose token hash
  was the lookup key. `Up` inserts a corresponding ordinary credential row, so a deploy does not turn
  every already-minted token into an unknown one.

## Consequences

- **The reserve is now spendable, and only by the right token.** An ordinary request that would exceed
  usable budget is still refused; the finalization credential can absorb the same request. The
  stuck-state this ADR closes was safe but wrong; the fix removes it without creating an overspend
  window, because both credentials reserve from one set of counters.
- **The transition to finalizing has a mechanism.** Revoke `Ordinary`, mint `Finalization`, and
  ordinary access is *replaced* rather than supplemented, matching §15.2's wording. Nothing in this
  repository yet drives that transition — the Control Plane cannot create runs — so the mechanism is
  proven at the store and wire level, not by a running run.
- **A second table and one more read per request.** The credential lookup replaces the grant lookup, so
  the hot path still takes one credential read and one grant read under the same locks; the extra table
  does not add a round trip.
- **Revocation semantics are sharper.** A scoped revoke is per token; an unscoped revoke is per attempt
  and durable on the grant row. Callers that revoke for a hard limit must use the unscoped form;
  `GatewayEndpoints` keeps that the default when `scope` is omitted.
- **A finalization credential minted before any ordinary one** creates the ledger under its own key
  rather than failing. That is defensible because it is still one ledger; the alternative — refusing
  the mint — would make the transition fail on a race with an ordinary mint.
- **Still out of scope:** attribution of a finalization request in usage records as distinct from
  ordinary work (SPEC LLM-05 records the model, not the scope), and a Control Plane → Gateway channel
  to drive the transition automatically.
- **Requests were not covered by this ADR.** The reserve became reachable for token budgets, but the
  request cap stayed grant-wide and was checked before the credential's scope, so the soft-limit path
  was still refused once ordinary work had spent the attempt's requests. [LC-03](../../SPEC.md#202-lifecycle-lc)
  was therefore true for budget and false for requests. [#17](https://github.com/forge-fleet/forge-fleet/issues/17)
  closes that: [ADR-0019](0019-per-credential-request-counting.md) makes the request allowance per
  credential while the attempt-wide total remains one ceiling. Read this ADR's "no budget beyond the
  overall hard limit" as covering requests too, now that ADR-0019 supplies the mechanism.

## Verification

`dotnet test ForgeFleet.sln`.

- `PostgresGrantStoreTests.AnOrdinaryCredential_CannotSpendTheFinalizationReserve` — the agent's token
  is refused a reservation that would reach into the reserve. **Passing `allowFinalizationReserve`
  from the ordinary path makes it fail.**
- `PostgresGrantStoreTests.AFinalizationCredential_CanSpendTheFinalizationReserve` — the same request is
  allowed for the finalization token, so the reserve is genuinely reachable.
- `PostgresGrantStoreTests.BothCredentials_ShareOneLedger_SoNeitherCanExceedTheHardLimit` — ordinary
  spend reduces what the finalization credential may reserve. **Giving the finalization credential its
  own grant row makes it fail**, because it would see full headroom again.
- `PostgresGrantStoreTests.RevokingTheOrdinaryScope_LeavesTheFinalizationCredentialUsable` and
  `RevokingWithoutAScope_WithdrawsBothCredentials` — a scoped revoke replaces ordinary access, an
  unscoped one withdraws everything.
- `PostgresGrantStoreTests.RegisteringAFinalizationCredential_DoesNotResetSpend` — attaching to the
  ledger does not hand the attempt a fresh budget.
- `GatewayMeteringTests.TheFinalizationReserve_IsReachableOnlyWithTheFinalizationToken` — the same
  sequence through the operator and wire surfaces: an ordinary mint is refused at the ceiling, the
  finalization mint succeeds, a scope-narrow revoke ends ordinary access, and the ledger shows the
  finalization spend on the same attempt.
- `GatewayMeteringTests.AnUnknownRevokeScope_IsRefusedRatherThanTreatedAsRevokeEverything` — an
  unsupported value is an explicit error, not a quiet widening.

What these tests do not prove: a real transition driven by a running run, because no component creates
runs yet. That remains PoC scope, in line with [M0 evidence](../m0-poc.md).
