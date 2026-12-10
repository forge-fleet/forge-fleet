# ADR-0025: A worker is a row, and readiness is a stored verdict

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                         |
| ---------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC scope)                                                                                                                                                                                                                                                                                                                                                                                                                                                                    |
| **Date**         | 2026-12-04                                                                                                                                                                                                                                                                                                                                                                                                                                                                              |
| **Spec**         | [§10 Data model](../../SPEC.md#10-data-model) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§19 Reliability](../../SPEC.md#19-reliability-data-and-operations) · [§19.1 Non-functional targets](../../SPEC.md#191-non-functional-targets-mvp-goals) · [LC-09](../../SPEC.md#202-lifecycle-lc) · [SEC-06](../../SPEC.md#17-security-and-managed-egress)                                                                                                 |
| **Related**      | [ADR index](README.md) · [ADR-0003](0003-development-jwt-authentication.md) development auth · [ADR-0011](0011-stateless-services-and-grant-persistence.md) stateless services · [ADR-0021](0021-lease-lifecycle-and-expiry.md) lease lifecycle · [ADR-0023](0023-durable-agent-event-log.md) durable event log · [ADR-0004](0004-postgresql-storage.md) storage                                                |
| **Verification** | [WorkerReadinessTests](../../tests/unit/ForgeFleet.Contracts.Tests/WorkerReadinessTests.cs) · [PostgresWorkerStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresWorkerStoreTests.cs) · [WorkerEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/WorkerEndpointTests.cs) · [LeaseEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/LeaseEndpointTests.cs) · [WorkerLoopTests](../../tests/unit/ForgeFleet.Worker.Tests/WorkerLoopTests.cs) |

## Context

[§10](../../SPEC.md#10-data-model) lists `Worker` among the platform entities and says nothing else
about it. [§11.3](../../SPEC.md#113-leases-and-fencing) and [§19](../../SPEC.md#19-reliability-data-and-operations)
say a worker that stops heartbeating loses its run, and [LC-09](../../SPEC.md#202-lifecycle-lc) says
the local policy stops new work when the Control Plane is unreachable — but no contract said how the
Control Plane decides a worker may be *offered* work in the first place. Before this change a worker's
only identity was the Development JWT subject ([ADR-0003](0003-development-jwt-authentication.md)), so
any holder of a token could claim a lease, a crashed process was indistinguishable from an idle one,
and there was nowhere to record "this worker is draining" or "the platform does not trust it".

The [infrastructure design](../architecture/infrastructure-management.md#10-worker-reconciler-design-net)
expects a `WorkerRegistration` reconciler; this ADR settles the contract shape that reconciler will
write into, not the reconciler itself.

Three questions were open, and none is answered by the spec text:

1. **Who may set a worker's state?** A worker knows when it is shutting down; only the platform can
   know a worker failed a capability check. One field cannot be both parties' to write.
2. **What makes a registration "live"?** A row that never expires would keep offering work to a dead
   process; a sweeper that deletes stale rows is the process-whose-absence-breaks-the-guarantee shape
   [ADR-0012](0012-crash-safe-in-flight-request-accounting.md) and [ADR-0021](0021-lease-lifecycle-and-expiry.md)
   already rejected.
3. **Where does registration fit in the event log?** [ADR-0023](0023-durable-agent-event-log.md) made
   `agent_events` the one history, keyed per run.

## Decision

### Readiness is a stored row, judged on every read

`control_plane.workers` holds one row per registered worker, keyed by `WorkerId` with a unique index,
so a restart refreshes the row rather than creating a second identity. `RegisteredAt` is set once and
never moved; `LastHeartbeatAt` moves on registration and on every heartbeat.

There is no sweeper and no expiry write. A stale registration is not deleted: it stops being ready by
the passage of time, and readiness is computed on every read from the row, the declared state, and the
configured `HeartbeatTimeout`. That is the same "expiry is the trigger, not a background process"
choice [ADR-0021](0021-lease-lifecycle-and-expiry.md) made for leases, and it is why two Control Plane
instances reach the same verdict without sharing memory ([ADR-0011](0011-stateless-services-and-grant-persistence.md)).

### `Worker.IsReadyAt` is the single predicate, and it is pure

`Contracts.Lease.CheckWrite` is shared so the two sides cannot disagree about who owns a run; worker
readiness is the same problem and gets the same treatment. `Worker.IsReadyAt(now, heartbeatTimeout)`
and its reason-bearing form `ReadinessAt` are pure functions over the row, unit-tested directly. The
Control Plane's claim gate and any future Worker-side check call the same code, so "ready" has one
definition.

The boundary is strict: at the timeout instant the worker is already stale, the same `now < expiry`
boundary `Lease.IsLiveAt` uses. A non-positive timeout is a programming error rather than "never
ready", because a configuration that can never be satisfied should fail loudly at startup.

### A worker may declare only `Ready` or `Draining`

`WorkerState.Unready` is the platform's verdict and is refused as a registration state (`400`,
`UnsupportedState`). A worker that could set `Unready` could also clear it, which would defeat the gate.
`Draining` is the worker's honest statement that it is finishing and wants no new work.

A heartbeat moves liveness and **nothing else**: it never clears `Draining` (that would cancel a
shutdown) and never revives an `Unready` worker.

**The path id is the identity, and it must already be canonical.** `WorkerIdentity.AuthorizeCanonical`
compares the raw path to the token subject and then refuses a value that is not its own trimmed form
(`400`, `NonCanonicalWorkerId`) or that the column cannot store. Normalizing *after* authorization
would let `"w"` and `" w "` be two identities over one row — the substitution the identity check
exists to prevent — and would write a row the caller's own readiness read could never find. Refusing a
padded id keeps the authorized identity and the stored key the same string, and a worker misconfigured
with padding fails at startup with a diagnosable `400` rather than registering a row it can never use.

A fresh registration is the one path that changes the declared state, and its read-modify-write takes
the row lock (`FOR UPDATE`) so it cannot decide from state a concurrent platform writer has already
replaced — the lost update [AGENTS.md](../../AGENTS.md) rule 4 forbids. With a deliberate exception:
**`Unready` is sticky against anything a worker can send.** A refresh sets the state to the
registration's unless the stored row is already `Unready`, in which case it keeps the verdict and only
moves the heartbeat. That closes the hole this ADR would otherwise leave: refusing `Unready` on
registration means nothing if the next ordinary registration — or the `WorkerLoop`'s re-registration
after one unconfirmed beat — silently clears it. The party the gate refused cannot lift the gate.

**Deregistration tombstones rather than deletes, for the same reason.** A `DELETE` that removed the row
would let the next `PUT` insert a fresh `Ready` one, and `WorkerLoop` deregisters on every graceful stop
— so an ordinary restart would lift the verdict. The row therefore survives with `DeregisteredAt` set;
it is `NotRegistered` for readiness, ignored by heartbeat, and revived in place by the next registration,
which carries the prior `Unready` forward. A `DELETE` + `PUT` cycle is not a way out of the gate.

**`Unready` has no producer yet.** Nothing in this change sets it; it exists as the platform's verdict
for the `WorkerRegistration` reconciler in [infrastructure management](../architecture/infrastructure-management.md#10-worker-reconciler-design-net)
to write when a readiness check fails. Until that writer exists, the `Unready` arm of the gate is
reachable only by a row written directly in the database — which is exactly how it is tested — and
[§27](../../SPEC.md#27-contract-status) says so rather than claiming a live path. When the reconciler
lands it also needs the clearing rule: a platform writer sets `Unready → Ready`, and no worker request
can.

### The claim gate refuses before reading the queue

`POST /v1/workers/{workerId}/leases` reads readiness first and refuses a worker that is unknown,
`Draining`, `Unready`, or past the heartbeat timeout with `409` and a stable code: `WorkerNotRegistered`
for an absent row, `WorkerNotReady` otherwise, with a `readiness` extension naming the specific verdict.
The Worker reads both: a `409` becomes a distinct `NotReady` outcome carrying the `readiness` verdict,
not the `Unavailable` an outage produces, so the log names a healthy Control Plane that answered "you
may be draining" rather than reporting it as down. A body the client cannot parse is treated as the
closed case (`NotRegistered`), never as an outage — the platform answered, so it is up.
A worker the platform cannot vouch for is never silently served — the fail-closed rule of
[§19](../../SPEC.md#19-reliability-data-and-operations).

The readiness read and the claim are deliberately **not** one transaction. The only interleaving that
matters is a worker deregistering between them, and losing that race grants a lease the worker can
release immediately; a serialized claim would instead add a lock that the lease transaction does not
need. The direction of the remaining race is the harmless one.

### Registration writes no `AgentEvent`, and the gap is recorded

`agent_events` is a per-run stream sequenced at the write ([ADR-0023](0023-durable-agent-event-log.md),
[ADR-0042](0042-event-retention-by-run-age.md)); retention may later leave a gap, so "dense" is a
property of the write rather than of the table at every later instant.
A worker belongs to no run, and the event vocabulary in `AgentEventNames` comes from
[§16.11](../../SPEC.md#1611-events-and-observability), which has no registration name. Emitting under an
invented name, or under a synthetic run id, would be the silent substitution
[§16.3](../../SPEC.md#163-steering-modes) forbids. Registration therefore appends no event, and that
absence is recorded in [ADR-0023](0023-durable-agent-event-log.md) and [§27](../../SPEC.md#27-contract-status)
rather than hidden. Adding a `WorkerRegistered` name is a SPEC change and the leading candidate for
the next vocabulary addition.

### The Worker registers before it claims, and fails closed

`WorkerLoop` registers `Ready` before its first claim; a registration it cannot confirm throws, so the
process stops instead of idling as healthy ([LC-09](../../SPEC.md#202-lifecycle-lc)). It beats the
registration on its lease-heartbeat interval, re-registering once if a beat is not confirmed, stops
claiming when the platform answers `Draining`, and keeps waiting without clearing an `Unready` verdict
that is the platform's to give. On shutdown it registers `Draining`, releases any lease,
then deregisters — in that order, so the platform stops offering work before the worker gives its run
back and leaves the registry.

## Consequences

- A worker can be refused work with a name (`WorkerNotRegistered`, `WorkerNotReady` plus a
  `readiness` verdict), so a client branches on structure rather than prose.
- A crashed Worker stops being offered work after `HeartbeatTimeout` (default 45 s) with no sweeper,
  no timer, and no row to clean up.
- Registration is idempotent by id: a restart is the same worker, and its `RegisteredAt` does not lie
  about when it first appeared.
- Nothing selects work *by* capability yet. `Capabilities` is persisted as a `text[]` and reported, so
  the reconciler in [#33](https://github.com/forge-fleet/forge-fleet/issues/33) can select on it, but
  no endpoint reads it as a filter.
- Worker identity is still the Development JWT subject ([ADR-0003](0003-development-jwt-authentication.md)).
  Registration is not attestation: the platform records what a token-bearing caller says about itself.
  The outbound mutual-TLS channel of [SPEC §6.2](../../SPEC.md#62-what-talks-to-what) path 3, certificate
  rotation, and worker attestation remain unimplemented — out of scope for this change and stated here
  rather than implied.
- The capability advertised here is the Worker's, not the agent runtime's
  ([§16.7](../../SPEC.md#167-agent-supervisor-and-runtime-adapter-net)); runtime capability negotiation
  is a separate contract.

## Verification

`dotnet test ForgeFleet.sln`. Against real PostgreSQL through Testcontainers:

- `Register_CreatesTheRow_...` and `Register_IsIdempotent_AndKeepsTheOriginalRegistrationInstant` —
  the unique key makes a restart a refresh, not a second worker.
- `Readiness_TurnsStale_OnceTheHeartbeatTimeoutPasses` — the boundary, with no sweeper involved.
- `Readiness_IsReadFromTheDatabase_SoASecondInstanceReachesTheSameVerdict` — no in-process state.
- `Heartbeat_MovesLiveness_ButDoesNotClearDraining` and `Heartbeat_IsNotRegistered_...` — a beat never
  invents or revives an identity.
- `AnUnreadyVerdict_IsSticky_AgainstBothARefreshAndABeat` — the party the gate refused cannot clear it
  with an ordinary registration or a heartbeat.
- `IdentifierRulesTests` and `Register_WithAnOverLongWorkerId_Is400_WithFieldTooLong` — a worker id the
  column cannot store is a `400`, not an unhandled `500`. Length and control characters are judged on
  the stored (trimmed) value, so padding cannot carry an id past the width and a value stored clean is
  not refused; the same rule bounds a capability name
  (`Register_WithAControlCharacterInACapability_Is400...`, `Register_WithAnOverLongCapability_Is400...`).
- `ARefresh_TakesTheRowLock_SoItsReadCannotGoStale` — a refresh reads under `FOR UPDATE`, so it cannot
  decide from state a concurrent platform verdict has already replaced. Removing the lock fails it.
- `Register_WithAPaddedSubjectAndPath_Is400_BecauseTheIdIsTheIdentity` and
  `Claim_WithAPaddedSubjectAndPath_Is400_NotAConfusing409` — a padded id is refused rather than trimmed
  into the key, so one identity never addresses a row it could not read. Removing the refusal fails both.
- `ControlPlaneLeaseClientTests` — a `409` is `NotReady` with the documented `readiness` (and
  `NotRegistered` for an unreadable body), while `500` stays `Unavailable`, `204` is nothing, and `201`
  is acquired. Removing the `409` branch fails five of them.
- `ControlPlaneWorkerClientTests` — a 2xx body whose `state` is absent, unknown, or numeric is
  `Refused`, never "Ready by default", and a state of `Unready` is not permission to claim. A malformed
  body — a numeric `state` field or a non-JSON content type — is a refusal or an unconfirmed beat, not
  an exception that faults the loop.
- `DeregisteringAnUnreadyWorker_ThenRegistering_CannotLiftTheVerdict` and its endpoint twin — the
  tombstone means a `DELETE` + `PUT` cycle cannot reset the verdict. Replacing the tombstone with a
  delete fails both.
- `Deregister_TombstonesTheRow_AndIsIdempotent` — a shutdown that repeats itself is not an error, and
  the row it leaves behind is what carries a verdict across the cycle.
- `ARegistration_DoesNotWriteAnAgentEvent` — pins the recorded gap.

`WorkerEndpointTests` drives the three routes through HTTP: `201` then `200` for register/refresh, `403`
when the path id is not the token's subject, `400` for an `Unready` body, an unknown field, an over-long
id, or a control character, `404` for a heartbeat with no registration, and `409` from the claim gate
with `WorkerNotRegistered`, `HeartbeatExpired`, `Draining` (until a fresh `Ready` registration clears it),
and `Unready` (seeded, since no producer writes it — and which a refresh cannot clear).

`LeaseEndpointTests` and `CommandDeliveryEndpointTests` register the worker before they claim, because a
claim from an unknown worker is no longer a valid lease path.

`WorkerLoopTests` proves the worker's side against a scripted Control Plane: it registers
`Ready` before its first claim, refuses to start when registration is refused **or is accepted while the
platform keeps an `Unready` verdict**, stops claiming when the platform assigns `Draining` or marks it
`Unready`, and on shutdown drains, releases, then deregisters in that order.

What these tests do not prove: capability-based scheduling, mutual TLS or attestation, and behaviour
against a real cluster, because none of them exists yet.
