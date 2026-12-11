# Architecture Decision Records

One file per decision, numbered sequentially. An ADR records **how and why-this-way**;
[SPEC.md](../../SPEC.md) records **what and how-much**. An ADR is written when a decision is
made, and superseded — never rewritten — when it changes.

See [AGENTS.md](../../AGENTS.md) for how the repository is worked in and
[dev-setup.md](../dev-setup.md) to build and run it. Requirements live in
[SPEC.md](../../SPEC.md); the status of every contract is tracked in
[§27](../../SPEC.md#27-contract-status).

| ADR                                                         | Title                                                                                        | Status                                                                 |
| ----------------------------------------------------------- | -------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------- |
| [0001](0001-dotnet-modular-monolith.md)                     | .NET modular monolith with Contracts as the shared boundary                                  | Accepted                                                               |
| 0002                                                        | Sandbox runtime (Kubernetes Job + namespace templates)                                       | Pending                                                                |
| [0003](0003-development-jwt-authentication.md)              | Development JWT authentication; production issuer deferred                                   | Accepted                                                               |
| [0004](0004-postgresql-storage.md)                          | PostgreSQL storage: schema, optimistic concurrency, transactional outbox                     | Accepted                                                               |
| 0005                                                        | Policy ownership (versioned Control Plane policy → K3s)                                      | Pending                                                                |
| 0006                                                        | Copilot runtime adapter: SDK vs CLI-only, and the wire API through the Gateway               | Unblocked; open                                                        |
| [0007](0007-command-application-layer.md)                   | Command application as one Contracts function                                                | Accepted                                                               |
| [0008](0008-attempt-scoped-llm-tokens.md)                   | Attempt-scoped LLM tokens; provider key confined to one client                               | Accepted (PoC), extended by 0038                                       |
| [0009](0009-buildkit-sandbox-profile.md)                    | BuildKit sandbox profile for untrusted project builds                                        | Accepted (PoC)                                                         |
| [0010](0010-github-app-installation-tokens.md)              | GitHub App installation tokens, minted outside the agent                                     | Accepted (PoC)                                                         |
| [0011](0011-stateless-services-and-grant-persistence.md)    | Stateless services; grant and budget state in PostgreSQL                                     | Accepted                                                               |
| [0012](0012-crash-safe-in-flight-request-accounting.md)     | Crash-safe in-flight request accounting: leases with heartbeat and expiry                    | Accepted (PoC)                                                         |
| [0013](0013-argocd-gitops.md)                               | Argo CD as the reference GitOps controller; controller-independent charts                    | Proposed                                                               |
| [0014](0014-bounded-research-gateway.md)                    | Bounded research gateway; untrusted content fetched without agent credentials                | Proposed                                                               |
| [0015](0015-claim-scoped-budget-reservations.md)            | Claim-scoped budget reservations; released when the claim expires                            | Accepted (PoC), superseded in part by 0017                             |
| [0016](0016-cancel-and-failure-charge-the-reservation.md)   | A cancelled or failed request charges its reservation instead of returning it                | Accepted (PoC), extended by 0038                                       |
| [0017](0017-lapsed-lease-holds-the-reservation.md)          | A lapsed lease reclaims the slot, not the reservation                                        | Accepted (PoC)                                                         |
| [0018](0018-finalization-credential-spends-the-reserve.md)  | The finalization reserve is reachable only through a separate finalization credential        | Accepted (PoC)                                                         |
| [0019](0019-per-credential-request-counting.md)             | The request allowance is per credential, over one attempt-wide ceiling                       | Accepted (PoC)                                                         |
| [0020](0020-one-run-per-attempt.md)                         | A run exists once per attempt, guarded by a unique index                                     | Accepted                                                               |
| [0021](0021-lease-lifecycle-and-expiry.md)                  | The lease lifecycle, its expiry trigger, and the expired-`Starting` requeue                  | Accepted (PoC)                                                         |
| [0022](0022-command-delivery-pull.md)                       | Command delivery: a pull over the command table, fenced by the lease                         | Accepted (PoC)                                                         |
| [0023](0023-durable-agent-event-log.md)                     | The durable event log: `agent_events` replaces the outbox; history endpoint                  | Accepted (PoC), extended by 0042                                       |
| [0024](0024-egress-proxy-chart-and-single-policy.md)        | The egress proxy is a separate chart that serves one designated policy                       | Accepted (PoC)                                                         |
| [0025](0025-worker-registration-and-readiness.md)           | A worker is a row; readiness is a stored verdict judged on every read                        | Accepted (PoC)                                                         |
| [0026](0026-control-plane-attempt-credential-lifecycle.md)  | The Control Plane owns the attempt credential: mint at claim, revoke per transition          | Accepted (PoC)                                                         |
| [0027](0027-run-deadline-reconciler.md)                     | A deadline reconciler terminates a run; finalization is bounded by a grace                   | Accepted (PoC)                                                         |
| [0028](0028-worker-workspace-reconciler.md)                 | The Worker provisions the attempt namespace from a fixed template; the Control Plane records | Accepted (PoC), superseded in part by 0040                             |
| [0029](0029-supervisor-fake-runtime-adapter.md)             | The Supervisor, a fake runtime adapter, and the fenced start report                          | Accepted (PoC)                                                         |
| [0030](0030-project-binding-and-scoped-run-reads.md)        | A project is a row with an owner; a run is bound to it and reads are scoped                  | Accepted (PoC)                                                         |
| [0031](0031-capabilities-as-authorization-policies.md)      | Capabilities are named authorization policies; a missing one is `403`                        | Accepted (PoC), extended for `tasks`; superseded in part by 0033, 0034 |
| [0032](0032-run-list-cursor-paging.md)                      | A run list pages by run-id keyset over a `(ProjectId, RunId)` index                          | Accepted (PoC)                                                         |
| [0033](0033-worker-list-is-a-platform-wide-read.md)         | The worker list is a platform-wide read gated by a `workers` capability                      | Accepted (PoC), supersedes 0031 in part                                |
| [0034](0034-durable-audit-trail.md)                         | A durable audit trail: the allow joins the change, the refusal stands alone                  | Accepted (PoC)                                                         |
| [0035](0035-command-permission-read.md)                     | Command availability is a read computed by the submit path's own predicates                  | Accepted (PoC)                                                         |
| [0036](0036-command-list-delivery-status.md)                | The command list reads the command table; delivery status from the latest delivery           | Accepted (PoC)                                                         |
| [0037](0037-metrics-from-durable-tables.md)                 | Metrics derived from durable tables; one attribute allowlist for metrics and traces          | Accepted (PoC)                                                         |
| [0038](0038-gateway-streams-and-charges-a-broken-stream.md) | The Gateway streams a provider answer; a broken stream charges its reservation               | Accepted (PoC)                                                         |
| [0039](0039-installation-token-sealed-at-rest.md)           | The installation token is minted at claim and sealed at rest so any instance can revoke it   | Accepted (PoC)                                                         |
| [0040](0040-the-llm-gateway-is-a-direct-attempt-peer.md)    | The LLM Gateway is a direct attempt peer, and its chart owns both halves of its policy       | Accepted (PoC)                                                         |
| [0041](0041-pi-rpc-runtime-adapter.md)                      | The Pi RPC adapter is the first real runtime, with a per-session Gateway credential          | Accepted (PoC), superseded in part by 0043                             |
| [0042](0042-event-retention-by-run-age.md)                  | Event retention prunes terminal runs by age and records what expired                         | Accepted (PoC)                                                         |
| [0043](0043-pi-immediate-steering-extension-channel.md)     | Immediate steering reaches a live Pi session through a pinned extension channel              | Accepted (PoC, deployment evidence pending)                            |
| [0044](0044-supervisor-is-a-separate-image.md)              | The Supervisor is its own image, run beside the agent                                        | Accepted (PoC)                                                         |
| [0045](0045-lease-owner-and-supervisor-transport.md)        | The Worker holds the lease; the Supervisor reaches the Control Plane through it              | Accepted (PoC scope, decision only)                                    |
| [0046](0046-local-dev-stack.md)                             | The local trusted stack is a repository script over host processes                           | Accepted (PoC)                                                         |
| [0047](0047-console-users-in-identity.md)                   | Console users are Identity rows in PostgreSQL, managed by a host command                     | Accepted (PoC)                                                         |
| [0048](0048-console-session-cookie.md)                      | The console session is an HttpOnly cookie, not a token in the body                           | Accepted (PoC)                                                         |

The backlog these come from is [SPEC §25](../../SPEC.md#25-open-decisions-and-adr-backlog); the
ordering follows [SPEC §22](../../SPEC.md#22-repository-layout-and-engineering-approach) ("Write
ADRs for .NET, sandbox runtime, auth, storage, and policy ownership").

ADR-0008, ADR-0009, and ADR-0010 record the M0 PoC decisions between the pending backlog items
they touch: ADR-0008 narrows the gateway question, ADR-0009 constrains ADR-0002, and ADR-0010
fixes the credential model the checkpoint-publication item depends on. Their gates and what was
not run are recorded in [M0 evidence](../m0-poc.md). [ADR-0012](0012-crash-safe-in-flight-request-accounting.md)
closes the in-flight leak [ADR-0011](0011-stateless-services-and-grant-persistence.md) recorded as a
gap: a concurrency slot is now a lease with an expiry, so a crashed process stops blocking the
attempt instead of holding `InFlight` inflated forever. [ADR-0015](0015-claim-scoped-budget-reservations.md)
extends that lease to the budget reservation: the amounts are recorded on the claim and returned when
the claim is pruned, so a crash between reserve and settle no longer shrinks the attempt's usable
budget.
[ADR-0016](0016-cancel-and-failure-charge-the-reservation.md) then settled the opposite direction for
the *outcome*: a request the provider was handed but did not answer — a client cancel or a transport
failure — charges its reservation as actual usage rather than returning it, so a cancelled request is
never cheaper than a settled one and the ledger cannot under-count spend.
[ADR-0017](0017-lapsed-lease-holds-the-reservation.md) closes the remaining expiry hole: a lapsed lease
reclaims the concurrency slot immediately but holds its reservation until a longer deadline, so a
request that outlives its lease still settles instead of having its known spend dropped.
[ADR-0018](0018-finalization-credential-spends-the-reserve.md) then made the finalization reserve
reachable: it was subtracted from ordinary budget that nothing could spend, and is now spendable only
through a separate finalization credential that shares the attempt's one ledger. That reached the
reserve for token budgets but not for the request cap, which stayed grant-wide and was checked before
the credential's scope — so the soft-limit path the spec names for finalization was the one path where
finalization was refused. [ADR-0019](0019-per-credential-request-counting.md) closes it: the request
allowance is per credential, the attempt-wide total stays one ceiling, and a finalization mint's
request allowance takes effect instead of being discarded.

[ADR-0021](0021-lease-lifecycle-and-expiry.md) makes [§11.3](../../SPEC.md#113-leases-and-fencing)
real at the Control Plane: a lease is a row with a filtered unique index on the live grant, the run
carries the fencing epoch, expiry is the trigger rather than a sweeper (the shape
[ADR-0012](0012-crash-safe-in-flight-request-accounting.md) chose), and a run whose holder vanished
before any work began returns to the queue through a narrow, spec-recorded `Starting → Pending` edge
instead of spending the attempt. The Worker claims, renews, and releases a lease, provisions the attempt
namespace, and creates the attempt Job; the Supervisor is not yet wired into that Job (#87).

[ADR-0022](0022-command-delivery-pull.md) makes [§16.4](../../SPEC.md#164-delivery-and-reconciliation)
steps 1–2 real: `CommandDelivery` is persisted one row per command per epoch, the worker pulls the commands
for a run it leases with a sequence cursor, expires what outlived its window, and reports back under the
same lease fence. It settles the **cloud ↔ worker** half of the §25 transport question by reading the
command table rather than draining the event log; the Controller ↔ Supervisor half and mutual TLS remain open.
Nothing applies a command to a runtime yet.

[ADR-0025](0025-worker-registration-and-readiness.md) makes `Worker` a platform entity rather than a
token subject: `control_plane.workers` holds one row per worker, refreshed rather than duplicated by a
restart, and `Worker.IsReadyAt` is the one readiness predicate the Control Plane and the Worker share.
There is no sweeper — a registration stops being ready by the passage of time, as a lease lapses — and a
lease claim from a worker the platform cannot vouch for is refused `409` instead of served. The Worker
registers before its first claim and drains, releases, then deregisters on shutdown.

[ADR-0026](0026-control-plane-attempt-credential-lifecycle.md) gives those two credentials an owner and a
caller: the Control Plane mints the ordinary scope on lease claim and the finalization scope on the first
`Finalize` delivery, carries the raw token only in the response that minted it, and persists metadata
alone. A re-claim revokes before it mints; leaving `Running` revokes the scope the transition ends, with a
failed revoke a retry rather than a silent success. `ExtendBudget` becomes a capability-gated operator
command whose pure eligibility check runs before the Gateway mutation, serialized on the run row. The
Worker holds each token but injects neither into a runtime, because no adapter exists yet.

ADR-0006 is no longer blocked by the M0 gate: the gateway now forwards `POST /v1/chat/completions`
as either JSON or a `stream: true` event stream ([ADR-0038](0038-gateway-streams-and-charges-a-broken-stream.md)),
and the remaining questions are the CLI's BYOK authentication flow and adapter capabilities, all
recorded in [M0 evidence](../m0-poc.md). It is still unwritten, so it stays open rather than accepted.

[ADR-0013](0013-argocd-gitops.md) records Argo CD as the single GitOps controller for the
installation. It is Proposed, not Accepted, because nothing has been deployed; the design it
constrains is in [infrastructure management](../architecture/infrastructure-management.md) and
[the local macOS guide](../guides/local-macos-k3s.md).

## When to write one

Authority flows one way: **SPEC → ADR.**

- An ADR may **never** be the only reason a SPEC requirement exists. A "how this is satisfied"
  link is fine; "the need is demonstrated by this decision" is not.
- An ADR may **never** contradict a MUST.
- Anything in the non-negotiable rules of [AGENTS.md](../../AGENTS.md) must appear in SPEC first.
  That applies to rules that state a **security, trust, or behavioral requirement**; pure
  engineering convention (style, tooling layout, file organization) may live in AGENTS alone.

Write an ADR when at least one holds:

| Trigger                                                                                                         | Example                                                                                      |
| --------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------- |
| The choice is between viable options whose cost outlives the change — schema, credential model, trust boundary. | The unique index in [ADR-0020](0020-one-run-per-attempt.md) instead of an idempotency table. |
| The choice is not derivable from SPEC — implementation shape the spec deliberately leaves open.                 | The pure-function command applier in [ADR-0007](0007-command-application-layer.md).          |
| The choice narrows a SHOULD or MAY into a concrete commitment.                                                  | [ADR-0009](0009-buildkit-sandbox-profile.md) fixing the BuildKit profile.                    |

Do **not** write one to:

- restate a MUST — that is copying SPEC with extra steps;
- record what is built — that is [§27](../../SPEC.md#27-contract-status) and
  [AGENTS.md](../../AGENTS.md);
- record a decision SPEC already states.

## When a decision contradicts SPEC

Stop. Do not write the ADR and do not implement the change.

1. Propose the SPEC edit to the owner as a diff, with the reason the current text is wrong.
2. Once approved, amend SPEC — SPEC changes first.
3. Then write the ADR recording the *how*, citing the amended section.

The repository keeps one opinion at a time. A design document and an ADR disagreeing about
the same rule is a bug in the documentation, not a nuance to be resolved by whoever reads last.

## Supersession

The Status row is not enough, because a reader lands on the Decision and reads the old rule as
current. When an ADR is superseded in part:

- mark its Status row `Superseded in part by ADR-000M`;
- strike the superseded decision bullet in place and point at the successor, for example
  `~~released when the claim expires~~ (superseded by ADR-0017)`;
- leave Context and the remaining Decision text alone unless it is now factually false.

Header tables, cross-links, and test names stay maintainable — correcting a moved link or a
renamed test is not a rewrite. Changing what the decision *was* is.

## Template

Every ADR opens with the header table — `Spec`, `Related`, and `Verification` are required rows —
and closes with prose sections. Use [ADR-0001](0001-dotnet-modular-monolith.md) as a live example.

```markdown
# ADR-000N: Title

| **Status**       | Proposed, Accepted, or Superseded in part by ADR-000M |
| **Date**         | YYYY-MM-DD                                             |
| **Spec**         | §N Title — link the SPEC section, e.g. `../../SPEC.md#n-title` |
| **Related**      | [ADR index](README.md) · <other records>               |
| **Verification** | <tests or the reason nothing tests it yet>             |

## Context
What forces are in play. Cite the spec requirement IDs.

## Decision
What we are doing, and why not the alternative that was available.

## Consequences
What becomes easier, what becomes harder, what is now unverified.

## Verification
How this decision gets tested, or why it cannot be yet and what status that forces.
```
