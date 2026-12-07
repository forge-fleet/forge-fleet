# ADR-0016: A cancelled or failed request charges its reservation instead of returning it

|                  |                                                                                                                                                                                                                                                                                                                                                                                                    |
| ---------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope; **extended** by [ADR-0038](0038-gateway-streams-and-charges-a-broken-stream.md), which applies this rule to a stream cancelled or broken mid-flight)                                                                                                                                                                                                                                                                                                                                                                               |
| **Date**         | 2026-12-01                                                                                                                                                                                                                                                                                                                                                                                         |
| **Gap closed**   | Fixes the cancellation under-count reported in [#12](https://github.com/forge-fleet/forge-fleet/issues/12); the direction [ADR-0015](0015-claim-scoped-budget-reservations.md) left implicit when it separated release from settlement.                                                                                                                                                            |
| **Spec**         | [§15.2 Gateway MUSTs](../../SPEC.md#152-gateway-musts-lifecycle-accounting) · [LLM-02, LLM-03, LLM-04](../../SPEC.md#151-functional-requirements)                                                                                                                                                                                                                                                  |
| **Related**      | [ADR index](README.md) · [ADR-0011 stateless services](0011-stateless-services-and-grant-persistence.md) · [ADR-0012 in-flight leases](0012-crash-safe-in-flight-request-accounting.md) · [ADR-0015 claim-scoped reservations](0015-claim-scoped-budget-reservations.md) · [ADR-0017 lapsed lease holds the reservation](0017-lapsed-lease-holds-the-reservation.md) · [M0 evidence](../m0-poc.md) |
| **Verification** | [PostgresGrantStoreTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/PostgresGrantStoreTests.cs) · [GatewayMeteringTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/GatewayMeteringTests.cs) · [RunBudgetStateTests](../../tests/unit/ForgeFleet.Contracts.Tests/RunBudgetStateTests.cs)                                                                                                      |

## Context

[ADR-0015](0015-claim-scoped-budget-reservations.md) recorded the reservation on the claim that
holds it and released it when the claim expired. That fixed the *crash* leak, but it made the
*outcome* of a claim more visible than before, and one outcome was wrong.

A client disconnect while the provider call was in flight took this path:

```csharp
catch (OperationCanceledException)
{
    await scope.HoldUnreconciledChargeAsync(ModelRequestStatus.Cancelled, Now());
    throw;
}
```

`HoldUnreconciledChargeAsync` called `SettleAsync(..., null, null)`, which released the reservation
and re-added it as actual-and-unknown. That reads as conservative, and it is conservative for *the
amount it charges* — the reserved estimate plus the output cap. The defect is what the amount
represents and what disposal did next:

- The reserved input is `TokenEstimator.EstimateInputTokens`, a three-characters-per-token **upper
  bound**, and the reserved output is the **cap**, not the tokens the provider generated.
- Disposal then called `EndRequestAsync`, the *release as unused* path.

So a cancelled request could settle to a number **lower than a settled request that reported real
usage**, because it was charged the cap and then had the release path run on it. Worse, the intent
was already muddled: `Settle(null, null)` and `EndRequestAsync` are two different statements of
"nothing was spent", and only one of them can be true for a request the provider was handed.

[LLM-04](../../SPEC.md#151-functional-requirements) is explicit that "dropping a connection does not
guarantee the provider stops billing", and [§15.2](../../SPEC.md#152-gateway-musts-lifecycle-accounting)
requires cancellations to be treated conservatively. An under-count is the opposite of conservative:
`CommittedInputTokens` / `CommittedOutputTokens` feed `TryReserve`, so under-counting opens an
overspend window under a hard limit that grows with every client timeout, CLI exit, and network blip.

## Decision

**A request that the provider was handed and did not answer charges its reservation as actual
usage. Settle, charge, and expiry are three distinct outcomes, and only expiry and an unused end
return budget.**

- **A new pure primitive, `RunBudgetState.ChargeReserved`.** It is `Settle` with the reservation as
  the observation: `ReleaseReservation(...).RecordUsage(reserved, reserved, inputUnknown: false,
  outputUnknown: false)`. It charges the reserved amount as **actual**, not as unknown, because a
  cancellation is a *known* worst case — the provider was given the request — whereas
  `UnknownInputTokens` / `UnknownOutputTokens` mean the provider said nothing. This keeps
  [LLM-03](../../SPEC.md#151-functional-requirements) honest: unknown usage is still surfaced, it is
  just not what a cancellation produces.
- **A new store operation, `IGrantStore.ChargeReservedAsync`.** It reads the reserved amounts from
  the claim row (never from the caller), applies `ChargeReserved`, and removes the row under the
  grant lock — exactly the shape of `SettleAsync`. It is a separate method from
  `SettleAsync(..., null, null)` so the two intentions cannot be confused at a call site, and a
  charge that arrives after a claim was pruned is a no-op, so it can never double-charge.
- **`RequestScope` tracks whether the request was forwarded.** `MarkForwarded()` is called
  immediately before the provider call. On `OperationCanceledException` and `HttpRequestException`
  the scope charges the reservation; on any *other* exception after forwarding, `DisposeAsync`
  charges as a backstop rather than releasing. Only a request that never reached the provider
  disposes through `EndRequestAsync`, the unused path.
- **Three outcomes, stated in one place.** Settle reconciles against observed usage; charge spends
  the reservation; expiry (ADR-0015) returns it. The scope, the store interface, and the ADR all say
  the same three things, because that is the invariant the bug violated.
- **No provider re-query after a cancel.** The connection is gone and re-consulting a half-open
  provider is unreliable; the conservative bound is charged and recorded with `usageEstimated: true`
  and status `Cancelled` / `ProviderError`.
- The charging calls use `CancellationToken.None`, so a cancelled request still writes its charge
  and its metered record.

## Consequences

- **A cancelled request is no longer cheaper than a settled one against the same body.** Against a
  settle that reports less than it reserved — the common case, since the reservation is an upper
  bound — the cancelled request is charged at least as much. That is the acceptance criterion in
  [#12](https://github.com/forge-fleet/forge-fleet/issues/12), and it removes the overspend window.
- **The charge is conservative in the same direction ADR-0015 already was.** It can *over*-count a
  cancellation (the provider may have generated fewer output tokens than the cap), and that is the
  intended trade: an over-count refuses work that would have fit, an under-count permits spend that
  already happened. The over-count is bounded by one reservation and lasts until the attempt's TTL,
  which is the same bound ADR-0015 documented for a live claim.
- **Unknown usage keeps its narrower meaning.** It now means only "the provider answered without
  reporting usage". A cancellation is charged and known, so metrics can distinguish "unknown" from
  "cancelled at the cap", which they could not when both produced `Unknown*`.
- **A metered record is still written for a cancellation**, so the spend is visible in
  `/v1/usage/{attemptId}` even where the enforcement ledger and the record describe different
  numbers.
- **One more statement on the hot path.** `ChargeReservedAsync` takes the same row lock and runs the
  same single transaction as settlement, so the added cost is the same as a settle that already
  happened; there is no extra round trip.
- **Streaming was out of scope when this was accepted.** [ADR-0038](0038-gateway-streams-and-charges-a-broken-stream.md)
  applied the same rule to a stream: a client that disconnects mid-stream, or a provider whose body
  breaks, charges the reservation and truncates the stream rather than settling it.

## Verification

`dotnet test ForgeFleet.sln`. The cancellation and failure directions are proven against real
PostgreSQL via Testcontainers:

- `GatewayMeteringTests.ACancelledInFlightRequest_ChargesTheReservationRatherThanReleasingIt` —
  blocks the provider, cancels the client, and asserts the ledger charged the output cap and a
  positive input estimate, with nothing outstanding. It then settles an identical body with a tiny
  reported usage and asserts the cancelled request's `CommittedInputTokens` / `CommittedOutputTokens`
  are **not lower**. **Restoring the settle-as-unknown path makes it fail** on `HasUnknownUsage` and
  on the committed comparison, which is the bug [#12](https://github.com/forge-fleet/forge-fleet/issues/12)
  describes.
- `GatewayMeteringTests.AProviderTransportFailure_ChargesTheReservationRatherThanReturningIt` — an
  `HttpRequestException` is charged at the reserved amount, not returned and not marked unknown.
- `GatewayMeteringTests.AnUnexpectedFailureAfterForwarding_ChargesTheReservationRatherThanReleasingIt`
  — an exception the switch does not name is charged by the disposal backstop. **Removing the
  backstop makes it fail** (`ActualRequests` stays `0`).
- `PostgresGrantStoreTests.AChargedCancellation_SpendsTheReservation_RatherThanReturningIt` — the
  store charges at the reserved amounts and leaves no outstanding reservation.
- `PostgresGrantStoreTests.AChargedClaim_IsNotReturnedToTheBudgetByExpiry` — a charged row is gone,
  so the later prune cannot hand its reservation back.
- `PostgresGrantStoreTests.AChargeAfterTheReservationWasAbandoned_DoesNotDoubleCharge` — a late charge finds no
  row and is a no-op, so expiry and charge cannot both apply.
- `RunBudgetStateTests.ChargeReserved_SpendsTheHeldAmounts_AsActualNotUnknown` and
  `AChargedReservation_IsNeverCheaperThanATinySettlement` — the pure arithmetic, without a database.

`PostgresGrantStoreTests.AnAbandonedReservation_IsReleasedWhenItsClaimExpires` stays green, so the
expiry outcome ADR-0015 introduced is unchanged: a claim whose process died still returns its
reservation. What these tests do not prove: a real process kill or a real provider that bills after
the Gateway stops reading. That remains PoC scope, in line with [M0 evidence](../m0-poc.md).
