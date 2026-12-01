# ADR-0017: A lapsed lease reclaims the slot, not the reservation

|                  |                                                                                                                                                                                                                                                                                                                             |
| ---------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                                                        |
| **Date**         | 2026-12-01                                                                                                                                                                                                                                                                                                                  |
| **Gap closed**   | Fixes the expiry under-count reported in [#15](https://github.com/forge-fleet/forge-fleet/issues/15): the reservation was returned before a request that was still running could settle it.                                                                                                                                 |
| **Spec**         | [§15.2 Gateway MUSTs](../../SPEC.md#152-gateway-musts-lifecycle-accounting) · [LLM-02, LLM-03, LLM-04](../../SPEC.md#151-functional-requirements)                                                                                                                                                                           |
| **Related**      | [ADR index](README.md) · [ADR-0012 in-flight leases](0012-crash-safe-in-flight-request-accounting.md) · [ADR-0015 claim-scoped reservations](0015-claim-scoped-budget-reservations.md) · [ADR-0016 cancel/failure charges the reservation](0016-cancel-and-failure-charge-the-reservation.md) · [M0 evidence](../m0-poc.md) |
| **Verification** | [PostgresGrantStoreTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/PostgresGrantStoreTests.cs) · [GatewayMeteringTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/GatewayMeteringTests.cs)                                                                                                                           |

## Context

[ADR-0015](0015-claim-scoped-budget-reservations.md) made the budget reservation a property of the
claim and released it when the claim *expired*. That fixed the crash leak — a process that died
between reserve and settle no longer shrank the attempt's budget forever — but it equated two things
that are not the same:

- a claim that has **lapsed**, which only means no heartbeat renewed it, and
- a claim that is **abandoned**, which means nothing will ever settle or charge it.

A heartbeat can miss a beat, or throw once, while the provider call is still running. The lease then
passes, and the next claim on the grant prunes the row and folds its reservation back into the grant
row. The request is still in flight and will still be billed. When it finally settles, `SettleAsync`
and `ChargeReservedAsync` both look the row up and find nothing, so they do nothing: the provider's
reported usage is **discarded by the enforcement ledger**. That is the under-count described in
[#15](https://github.com/forge-fleet/forge-fleet/issues/15).

It is the same direction as [#12](https://github.com/forge-fleet/forge-fleet/issues/12) and worse in
one respect: the spend is *known* — the provider reported it — and still dropped. `CommittedInputTokens`
/ `CommittedOutputTokens` drive `TryReserve`, so under-counting opens an overspend window under a
hard limit. The metered record at `/v1/usage/{attemptId}` still shows the spend, so the evidence and
the ledger disagree, which is precisely what a hard limit cannot tolerate.

The concurrency slot has no such problem, and the reason is worth stating because it is the crux of
this decision: liveness of a slot is *derived* from `ExpiresAt`, so a lapsed lease already stops
counting without the row being deleted. The reservation was different only because the prune both
deleted the row and released the amount as a single unconditional act.

The invariant the three prior ADRs imply but never wrote down, and which [#15](https://github.com/forge-fleet/forge-fleet/issues/15)
states: **a reservation is released only when nothing can later report usage for it.**

## Decision

**A lapsed lease reclaims the concurrency slot immediately but holds the reservation until a second,
longer deadline passes.**

- **The prune's trigger moves from the lease expiry to a hold deadline.** `TryBeginRequestAsync`
  releases a claim's reservation and deletes the row only when `ExpiresAt + LapsedHoldDuration <=
  now`. The hold is `GrantLeaseOptions.LapsedHoldDuration`, a new configuration value, default
  fifteen minutes, that must be at least `LeaseDuration` **and** at least
  `Provider:TimeoutSeconds` (both validated at startup). The timeout bound is what makes the
  guarantee complete: a provider call cannot run longer than the HTTP timeout, so holding for at
  least that long after the lease expiry covers the worst case in which a request outlives its lease
  by the whole call. Until the hold passes the row is left in place.
- **No new column, no stored second deadline.** The hold deadline is derived from the existing
  `ExpiresAt` plus configuration, exactly as the concurrency count is derived from `ExpiresAt`. Storing
  it would duplicate state the row already implies and could drift from the lease if a renewal wrote
  one but not the other. So the fix is a change to the prune predicate, not a schema change.
- **The slot does not wait for the hold.** Liveness is `now < ExpiresAt` (`InFlightLeaseSet`), so a
  lapsed claim stops counting and a renewal after the expiry is refused (`RenewRequestAsync`'s
  conditional `UPDATE`). The attempt is not starved by the hold: a second request may claim the slot
  the moment the lease lapses, while the first request's reservation is still held against the
  budget. That is the intended asymmetry — concurrency is a resource a crashed process can free at
  once, budget is a claim a live process may still spend.
- **A late settle or charge now finds the row.** `SettleAsync` and `ChargeReservedAsync` look the
  claim up by id under the grant lock; while the hold has not passed the row is there, so the
  reservation is reconciled or spent as normal. The request that outlived its lease is charged like
  any other, and the ledger and the metered record agree again.
- **Only a genuinely abandoned hold is released.** After the hold passes, a claim that was never
  settled, charged, or renewed is presumed dead, and its reservation is returned so the crash leak
  [ADR-0015](0015-claim-scoped-budget-reservations.md) fixed does not return. The worst case an
  attempt pays for a crash is the hold, not the attempt's TTL.
- **The trade-off is stated once.** A lapsed-but-live request keeps its reservation counting against
  the budget while it runs past its lease, so a grant whose budget is tight refuses work for up to
  the hold longer than it did before. That over-count is one reservation, bounded by the hold, and it
  is the safe direction; returning the reservation early is the overspend window.

## Consequences

- **The ledger no longer drops known spend.** A request that outlives its lease settles its real
  usage, so `/v1/usage` and the enforcement budget describe the same request. This is the acceptance
  criterion for [#15](https://github.com/forge-fleet/forge-fleet/issues/15).
- **A crash costs the attempt up to `LeaseDuration + LapsedHoldDuration` of held budget**, instead of
  `LeaseDuration`. With the defaults that is roughly seventeen minutes rather than two. A crashed
  attempt is starved for longer than before, which is the price of not releasing a reservation a live
  request might still use. `LapsedHoldDuration` is the single knob that trades starvation on crash
  against how long a lease-lapsed request may keep settling.
- **The concurrency cap is unchanged.** A lapsed claim still stops counting at `ExpiresAt`, so
  [ADR-0012](0012-crash-safe-in-flight-request-accounting.md)'s "a crashed process frees its slot"
  stays true, and the slot can be reclaimed while the reservation is held.
- **The heartbeat's stop condition is now harmless to the ledger.** When `RenewRequestAsync` reports
  the claim gone, the scope stops renewing; because the reservation is still held, the settle or
  charge that follows at the end of the call still lands. The scope does not need to re-claim (the
  alternative [#15](https://github.com/forge-fleet/forge-fleet/issues/15) rejected as option 2), so a
  running request is never re-checked against the caps it was already admitted past.
- **Still no reaper.** The release happens lazily in the next claim's locked transaction, exactly as
  before; the only change is which deadline triggers it. [ADR-0011](0011-stateless-services-and-grant-persistence.md)'s
  stateless-services rule is untouched: the decision stays inside the locked claim transaction.
- **Streaming remains out of scope**, but the shape suits it. A stream that outlives a lease is the
  most likely way to reach this window, and it now settles into a held reservation instead of a
  missing row.
- **The finalization-reserve adjacency is not addressed here.** `TryBeginRequestAsync` still reserves
  without `allowFinalizationReserve`, so the finalization reserve is unreachable rather than
  protected. [#15](https://github.com/forge-fleet/forge-fleet/issues/15) records it as a separate
  decision needing a finalization claim; this ADR does not touch it.

## Verification

`dotnet test ForgeFleet.sln`. The fix is proven against real PostgreSQL via Testcontainers, and
each test fails when the prune is reverted to releasing at the lease expiry:

- `PostgresGrantStoreTests.ALapsedClaim_KeepsItsReservation_SoALateSettleCharges` — a claim is taken,
  a second claim prunes it after its lease lapses, and a settle for the first then reports usage. The
  ledger shows that usage, not zero.
- `PostgresGrantStoreTests.ALapsedClaim_KeepsItsReservation_SoALateChargeIsNotANoOp` — the same window
  reached by a cancel/failure charge rather than a settle; the reservation is spent, not dropped.
- `GatewayMeteringTests.ARequestWhoseLeaseLapsesMidFlight_IsStillChargedWhenItSettles` — the window
  through the booted pipeline: the provider is blocked, the clock is advanced past the lease, a
  second claim prunes, then the provider is released and the ledger is asserted to hold the reported
  usage.
- `PostgresGrantStoreTests.AnAbandonedReservation_IsReleasedWhenItsClaimExpires` and
  `GatewayMeteringTests.ABudgetReservationFromACrashedRequest_IsReleasedOnceItsHoldExpires` — the
  genuinely-abandoned direction still holds: once the hold passes, the reservation is returned and
  the same reservation fits again.
- `PostgresGrantStoreTests.AChargeAfterTheReservationWasAbandoned_DoesNotDoubleCharge` — a charge
  after the hold has passed finds no row and is a no-op, so release and charge stay exclusive.

The concurrency tests (`AClaimWhoseOwnerDied_IsRecoveredOnceItsLeaseExpires`,
`ARequestBlockedAtTheProvider_KeepsRenewingItsLease`) and the ADR-0015/0016 suites stay green, so the
slot semantics and the cancellation charge are unchanged. What these tests do not prove: a real
process kill, a real multi-minute provider call, and a heartbeat that throws against a real network;
the clock is advanced by hand and the provider is a fake. That remains PoC scope, in line with
[M0 evidence](../m0-poc.md).
