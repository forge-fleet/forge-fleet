# ADR-0015: Claim-scoped budget reservations, released when the claim expires (superseded in part)

|                  |                                                                                                                                                                                                                                                                                                                   |
| ---------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope; **superseded in part** — see [ADR-0017](0017-lapsed-lease-holds-the-reservation.md), which replaces the expiry-releases-always rule)                                                                                                                                                        |
| **Date**         | 2026-12-01                                                                                                                                                                                                                                                                                                        |
| **Gap closed**   | Closes the budget-reservation half of the crash-fragility [ADR-0012](0012-crash-safe-in-flight-request-accounting.md) fixed for the concurrency slot, and the reservation gap noted in [ADR-0011](0011-stateless-services-and-grant-persistence.md).                                                              |
| **Spec**         | [§15.2 Gateway MUSTs](../../SPEC.md#152-gateway-musts-lifecycle-accounting) · [LLM-01, LLM-02, LLM-03](../../SPEC.md#151-functional-requirements)                                                                                                                                                                 |
| **Related**      | [ADR index](README.md) · [ADR-0011 stateless services](0011-stateless-services-and-grant-persistence.md) · [ADR-0012 in-flight leases](0012-crash-safe-in-flight-request-accounting.md) · [ADR-0017 lapsed lease holds the reservation](0017-lapsed-lease-holds-the-reservation.md) · [M0 evidence](../m0-poc.md) |
| **Verification** | [PostgresGrantStoreTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/PostgresGrantStoreTests.cs) · [GatewayMeteringTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/GatewayMeteringTests.cs) · [RunBudgetStateTests](../../tests/unit/ForgeFleet.Contracts.Tests/RunBudgetStateTests.cs)                     |

## Context

[ADR-0011](0011-stateless-services-and-grant-persistence.md) put the budget ledger on the grant row
and made every read-modify-write one locked transaction. [ADR-0012](0012-crash-safe-in-flight-request-accounting.md)
then made the *concurrency* slot crash-safe: it is a lease row that stops counting when its expiry
passes, pruned inside the claiming transaction so recovery needs no reaper. It left the *budget
reservation* as it was, and recorded nothing about the asymmetry.

The asymmetry was a real leak. A request reserved input and output budget before forwarding, and
`Settle` was the only thing that returned it. `Settle` runs in a `finally` with
`CancellationToken.None`, so a *cancelled* request was fine — but the amounts lived only on the grant
row, with no expiry and no record of which request held them. If the process died between reserve and
settle, `OutstandingInputReservations` / `OutstandingOutputReservations` /
`OutstandingRequestReservations` stayed inflated forever, because nothing could tell that the owning
request was gone.

The leak is conservative, which bounds it but does not make it benign. `CommittedInputTokens`,
`CommittedOutputTokens` and `CommittedRequests` are what `TryReserve` compares against the limits, so
an inflated value over-counts spend and never causes overspend — it merely refuses work that would
have fit. The concrete case is a `RequestLimit`-bounded grant: each leaked reservation permanently
consumes one request slot out of the cap, so a small cap plus a crash or two starves the attempt for
the rest of its TTL. That is the same "an honest attempt is starved after a crash" class ADR-0012
fixed for concurrency, and it does not self-heal; only a fresh mint starts clean.

The reason it needed a design change rather than a reaper is the same reason ADR-0012 gave: the grant
row did not record *which* request held the reservation, so nothing could release a specific one. A
reservation is not renewed and then abandoned; it is either settled or released, and the correct
trigger for "released" is the expiry of the claim that held it.

## Decision

~~**A reservation is scoped to the claim that holds it, and released by the same transaction that
prunes the expired claim.**~~ *(The second half is superseded by
[ADR-0017](0017-lapsed-lease-holds-the-reservation.md): the prune releases the reservation only once
a longer hold past the lease expiry passes, because a lapsed lease is not necessarily abandoned.)*

- `GrantClaimRecord` gains `ReservedInput`, `ReservedOutput` and `ReservedRequests`. The claiming
  transaction reserves the budget and writes those amounts onto the row it inserts, so the
  reservation and the slot it belongs to are created and destroyed together. `ReservedRequests` is
  always one (a claim is one request), stored rather than assumed so the amount released is the amount
  added.
- **Reserving moves into `TryBeginRequestAsync`.** There is no longer a separate `TryReserveAsync`
  call between claiming and forwarding. The claim takes the request, concurrency and budget caps in
  one locked transaction, and refuses with `BudgetExhausted` if the budget cannot absorb it. A refusal
  persists the prune (see below) and leaves no claim, so a request that cannot fit costs nothing —
  not even a request slot.
- **Settle reads the amounts from the claim, not from the caller.** `SettleAsync` takes the claim id
  and the observed usage; it reconciles against `ReservedInput` / `ReservedOutput` / `ReservedRequests`
  recorded on the row. `EndRequestAsync` and `SettleAsync` both remove the claim row in the same
  transaction that releases its reservation, so a request that actually ran can never be released a
  second time by a later prune: the row it would have released is already gone.
- ~~**The prune releases as it deletes.**~~ *(Superseded by
  [ADR-0017](0017-lapsed-lease-holds-the-reservation.md): the prune still deletes and releases in
  one atomic step, but the trigger is now the hold deadline rather than the lease expiry.)*
  `TryBeginRequestAsync` already deleted expired claims before
  counting. It now first folds each expired claim's recorded reservation back into the grant row via
  the same locked row, then deletes the rows. Deletion and release are one atomic step under the
  grant lock. The prune is persisted even when the new claim is then refused, so a refused request
  cannot roll back the recovery it just performed.
- **The arithmetic stays in `Contracts` as a pure function.** `RunBudgetState.ReleaseReservation` and
  `RunBudgetState.RecordUsage` are the two primitives; `Settle` is now
  `ReleaseReservation(...).RecordUsage(...)`, so expiry (release only) and settlement (release plus
  usage) share exactly one implementation of the subtraction. This honours the AGENTS.md rule that
  budget arithmetic is a pure function over an immutable snapshot, and it keeps the store a set of
  atomic operations that only persist results.

No sweeper and no background reaper were added, for the same reason ADR-0012 gave: the trigger is the
natural expiry of the row that holds the reservation, evaluated lazily inside the next claim on the
same grant while that grant is already locked.

## Consequences

- A crash between reserve and settle no longer starves the attempt. Once the last abandoned claim's
  lease passes, the next claim on the grant returns its budget and its request slot. The worst case is
  "the attempt is refused until the last claim's lease expires", bounded by `LeaseDuration`, exactly
  as the concurrency slot already was.
- **Accounting stays conservative in both directions.** While a claim is live its reservation still
  counts as committed, so an in-flight request cannot slip past a limit. Unknown usage is still held
  at the reserved amount and labelled (`RecordUsage` is the only place actual usage is added, and it
  takes the unknown flags from the reconcile), so [LLM-03](../../SPEC.md#151-functional-requirements)
  is unchanged. Release-on-expiry returns a reservation the provider was never observed to be billed
  for; a request that was actually served settled and removed its row first.
- The claim row now carries three more small columns and the settlement reads one row instead of
  trusting caller-supplied numbers. That extra read is inside a transaction that already takes the
  grant lock, so it costs no additional round trip on the hot path.
- The Gateway no longer needs to thread the reserved amounts from admission through
  `RequestScope` for settlement — they are on the row. `ScopedRequest` still carries the estimate for
  the metered usage record, which is a record of what was reserved, not of what is reconciled.
- A claim's lease duration now bounds how long a leaked reservation can shrink the budget, so the
  `LeaseDuration` / `HeartbeatInterval` trade-off in ADR-0012 applies to budget as well as concurrency.
- Revocation still does not delete claims; a revoked grant refuses new claims and its remaining claim
  rows are pruned by the next claim (which a revoked grant no longer admits) or expire inert. That is
  unchanged from ADR-0012 and bounded by the attempt's request cap.
- **A request whose lease lapsed before it settled was accounted like a lapsed slot, not like a settled
  one.** If a heartbeat stopped and the lease passed while the provider call was still running, a later
  claim pruned the row and released the reservation; the eventual settle then found no row and was a
  no-op. *Superseded by [ADR-0017](0017-lapsed-lease-holds-the-reservation.md):* a lapsed lease now
  reclaims the concurrency slot but holds the reservation until a longer deadline, so the settle
  charges it.

## Verification

`dotnet test ForgeFleet.sln`. The recovery direction is proven against real PostgreSQL via
Testcontainers:

- `PostgresGrantStoreTests.AnAbandonedReservation_IsReleasedWhenItsClaimExpires` — a claim is taken
  and its reservation recorded, then neither settled nor ended (the process died). While the claim is
  live the reservation still counts; once a whole hold past its lease has passed, a later claim
  releases it, so the same reservation fits again and only one request reservation remains. The
  deadline is a hold past the lease rather than the lease itself after
  [ADR-0017](0017-lapsed-lease-holds-the-reservation.md); **removing the release from the prune makes
  this fail**, because the abandoned reservation stays folded in.
- `PostgresGrantStoreTests.ASettledRequest_IsNotReturnedToTheBudgetByExpiry` — the conservative
  direction: a settled request charges its actual usage, and the later prune finds no row to release,
  so the usage stays charged and is not returned as free budget.
- `PostgresGrantStoreTests.EndingARequestReleasesItsReservation_WithoutRecordingUsage` — an early
  `EndRequestAsync` returns the reservation and does not count as a completed request.
- `GatewayMeteringTests.ABudgetReservationFromACrashedRequest_IsReleasedOnceItsHoldExpires` — the
  same window driven through the booted pipeline: a claim and reservation left unsolved are released
  once a later claim is past the abandoned claim's hold.

`RunBudgetStateTests` cover the pure arithmetic: `ReleaseReservation` returns the held amounts without
recording usage, an expired reservation is usable again after release, and `Settle` still holds
unknown usage conservatively and returns the unused remainder. The existing
`ReservationsFromDifferentInstances_AccumulateInOneLedger`, `SettlementOnOneInstance_IsSeenByTheNext`,
`UnknownUsage_IsRecordedAsUnknownRatherThanFree` and the
`GatewayMeteringTests` usage tests stay green, so a normal reserve → settle reconciles exactly.

What these tests prove: an abandoned reservation is reclaimed when its claim expires, a settled request
is never reclaimed, and settlement reconciles against the recorded amounts. What they do not prove:
behavior under a real process kill or a real multi-minute provider call, because the clock is advanced
by hand and the provider is a fake. That remains PoC scope, in line with [M0 evidence](../m0-poc.md).
