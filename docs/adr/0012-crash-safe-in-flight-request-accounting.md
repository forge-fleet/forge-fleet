# ADR-0012: Crash-safe in-flight request accounting at the Gateway

|                  |                                                                                                                                                                                                                                                                                                                                                                                           |
| ---------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                                                                                                                      |
| **Date**         | 2026-12-01                                                                                                                                                                                                                                                                                                                                                                                |
| **Spec**         | [§15.2 Gateway MUSTs](../../SPEC.md#152-gateway-musts-lifecycle-accounting) · [LLM-01, LLM-04](../../SPEC.md#151-functional-requirements) · [LC-11](../../SPEC.md#202-lifecycle-lc)                                                                                                                                                                                                       |
| **Related**      | [ADR index](README.md) · [ADR-0011 stateless services](0011-stateless-services-and-grant-persistence.md) · [ADR-0015 claim-scoped budget reservations](0015-claim-scoped-budget-reservations.md) · [ADR-0017 lapsed lease holds the reservation](0017-lapsed-lease-holds-the-reservation.md) · [ADR-0008 gateway tokens](0008-attempt-scoped-llm-tokens.md) · [M0 evidence](../m0-poc.md) |
| **Verification** | [PostgresGrantStoreTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/PostgresGrantStoreTests.cs) · [GatewayMeteringTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/GatewayMeteringTests.cs) · [InFlightLeaseSetTests](../../tests/unit/ForgeFleet.Contracts.Tests/InFlightLeaseSetTests.cs)                                                                                         |

## Context

[ADR-0011](0011-stateless-services-and-grant-persistence.md) moved the grant ledger into
PostgreSQL and made each read-modify-write one locked transaction. It also recorded a gap:
`InFlight` was a plain counter on the grant row, incremented by `TryBeginRequestAsync` and
decremented by `EndRequestAsync`. The release runs in a `finally` with
`CancellationToken.None`, so a *cancelled* request frees its slot. But the counter has no record of
*when* it was taken, so if the process dies between claim and release, the row keeps an inflated
`InFlight` forever.

That is not a cosmetic leak. With `MaxConcurrentRequests: 1` — the deployed default — the attempt is
then refused for the rest of its TTL. No reaper can repair it either: a reaper needs to know which
claims are abandoned, and the counter does not carry that information. The failure is silent, which
is why it needed a test that fails without a fix: a claim taken and never released, followed by a
second claim, must not be refused.

The accounting must stay where [§15.2](../../SPEC.md#152-gateway-musts-lifecycle-accounting) puts it —
request and concurrency counted separately, enforced atomically before forwarding — and it must
respect the stateless-services rule in [AGENTS.md](../../AGENTS.md): no in-process request state,
and every read-modify-write in one locked transaction.

## Decision

**A live in-flight request is a lease row, not a counter.**

- The `llm_grant_claims` table holds one row per claimed slot: `ClaimId`, owning `TokenHash`, and
  an `ExpiresAt` instant. The stored `InFlight` column is removed. The number of slots in use is
  *derived* by counting rows whose lease has not passed, exactly as
  [`InFlightLeaseSet`](../../src/ForgeFleet.Contracts/Llm/InFlightLeaseSet.cs) defines it.
- `TryBeginRequestAsync` runs in one transaction that locks the grant row, **deletes expired claims
  for that grant, counts the remaining rows, and inserts the new claim** before it commits. Sweeping
  and claiming are therefore the same observation: a slot whose owner died stops counting the moment
  its lease passes, with no separate reaper to run first.
- A live request keeps its slot by **heartbeating**: `GatewayService` renews the lease on a timer
  while the provider call is in flight, and stops renewing when the request ends. `RenewRequestAsync`
  is a single conditional `UPDATE … WHERE "ExpiresAt" > now`, so "is it live" and "extend it" are
  atomic and a late beat cannot revive a slot another request may already hold.
- The arithmetic lives in [`Contracts`](../../src/ForgeFleet.Contracts/Llm/InFlightLeaseSet.cs) as a
  pure function over an immutable snapshot, like the budget. The store only reads rows and persists
  the outcome, so the live-count rule is unit-tested without a database.

No background sweeper process and no cross-instance coordination were added. Expiry plus a lazy,
in-transaction prune is enough, and it keeps the Gateway stateless in the sense the rule means:
the only durable state is the row, and every decision reads it under the same lock.

## The trade-off, and which way it was chosen

A lease forces a choice between two wrong answers when a request is slow:

- **Lease too short, no heartbeat** — an honest long request outlives its lease, loses its slot, and
  a second request is admitted against a cap of one. That is a correctness failure of the very cap
  this ADR exists to enforce.
- **Lease long, no heartbeat** — a crashed process blocks the attempt for the length of the lease.

The heartbeat removes the first horn: a request that is genuinely running keeps renewing, so it is
never mistaken for a dead one, and the lease can be short (`LeaseDuration` default two minutes,
`HeartbeatInterval` default thirty seconds) so the second horn is bounded to roughly one lease
window. **We chose "an honest long request is never killed" over "a leaked slot frees instantly".**
The reason is that the two failures are not symmetric: a killed live request can run two requests
under a cap of one and break metering, while a leaked slot only delays the attempt until the lease
lapses, after which it recovers on its own.

`LlmGateway:Lease:HeartbeatInterval` is refused at startup unless it is strictly shorter than
`LeaseDuration`, and both must be positive. A configuration that lets a live request lose its slot
between beats fails closed rather than running.

## Consequences

- A crashed process no longer blocks the attempt permanently. The worst case is now "the attempt is
  refused until the last claim's lease expires", which is bounded and needs no operator action.
- A request costs one extra row insert per claim and, while running, one conditional `UPDATE` per
  heartbeat. That is the price of not keeping the count in process; it is the same trade
  [ADR-0011](0011-stateless-services-and-grant-persistence.md) already made for the budget.
- The heartbeat is in `GatewayService`, not the store, so the store stays a set of atomic operations
  and the "keep my slot while I work" decision belongs to the code that knows the request is still
  running.
- Expired claim rows are deleted by the next claim on the same grant, not by a timer. A grant that is
  never claimed again keeps its expired rows until it is revoked or truncated; they are inert and
  bounded by the attempt's request cap.
- Streaming is still not implemented, so a request is bounded by the provider timeout. The heartbeat
  is nevertheless the mechanism that will keep a streamed request's slot alive once streaming exists,
  because a stream can outlive any fixed lease.
- The lease is a liveness signal, not a fencing token. A process resuming from a network partition
  can still hold a handle to a claim the database no longer counts; the store treats renewal and
  release of a lapsed claim as no-ops, which is what prevents it from reviving a slot another request
  owns.

## Verification

`dotnet test ForgeFleet.sln`. The two directions are proven in `PostgresGrantStoreTests` against real
PostgreSQL via Testcontainers:

- `AClaimWhoseOwnerDied_IsRecoveredOnceItsLeaseExpires` — a claim taken and never released still
  holds the slot while its lease is live, and is reclaimed once the lease passes. Removing the
  in-transaction prune and the expiry-aware count makes this test fail.
- `ALongRequestThatKeepsRenewingItsLease_IsNotKilled` — a claim renewed before each expiry survives
  many lease windows and keeps refusing a second request, and releasing it frees the slot at once.
- `ARenewalAfterTheLeaseExpired_IsRefusedRatherThanRevivingTheSlot` — a late heartbeat cannot revive
  a lapsed claim.

`GatewayMeteringTests.ARequestBlockedAtTheProvider_KeepsRenewingItsLease` boots the real pipeline,
blocks the fake provider, advances the clock past more than one lease window, and shows the slot is
still held while the request runs and freed when it returns. Disabling the heartbeat in
`GatewayService` makes it fail. `InFlightLeaseSetTests` cover the pure live-count rule.

What these tests prove: the in-flight concurrency slot is released by expiry when its owner stops
renewing, a live request keeps its slot by renewing, and a late renewal cannot double-book a slot.
What they do not prove: behavior under a real network partition or a real multi-minute provider
call, because the clock is advanced by hand and the provider is a fake. That remains PoC scope, in
line with [M0 evidence](../m0-poc.md).
