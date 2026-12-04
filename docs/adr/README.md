# Architecture Decision Records

One file per decision, numbered sequentially. An ADR is written when a decision is
made, and superseded — never rewritten — when it changes.

See [AGENTS.md](../../AGENTS.md) for how the repository is worked in and
[dev-setup.md](../dev-setup.md) to build and run it. Requirements live in
[SPEC.md](../../SPEC.md); the status of every contract is tracked in
[§27](../../SPEC.md#27-contract-status).

| ADR                                                        | Title                                                                                 | Status          |
| ---------------------------------------------------------- | ------------------------------------------------------------------------------------- | --------------- |
| [0001](0001-dotnet-modular-monolith.md)                    | .NET modular monolith with Contracts as the shared boundary                           | Accepted        |
| 0002                                                       | Sandbox runtime (Kubernetes Job + namespace templates)                                | Pending         |
| [0003](0003-development-jwt-authentication.md)             | Development JWT authentication; production issuer deferred                            | Accepted        |
| [0004](0004-postgresql-storage.md)                         | PostgreSQL storage: schema, optimistic concurrency, transactional outbox              | Accepted        |
| 0005                                                       | Policy ownership (versioned Control Plane policy → K3s)                               | Pending         |
| 0006                                                       | Copilot runtime adapter: SDK vs CLI-only, and the wire API through the Gateway        | Unblocked; open |
| [0007](0007-command-application-layer.md)                  | Command application as one Contracts function                                         | Accepted        |
| [0008](0008-attempt-scoped-llm-tokens.md)                  | Attempt-scoped LLM tokens; provider key confined to one client                        | Accepted (PoC)  |
| [0009](0009-buildkit-sandbox-profile.md)                   | BuildKit sandbox profile for untrusted project builds                                 | Accepted (PoC)  |
| [0010](0010-github-app-installation-tokens.md)             | GitHub App installation tokens, minted outside the agent                              | Accepted (PoC)  |
| [0011](0011-stateless-services-and-grant-persistence.md)   | Stateless services; grant and budget state in PostgreSQL                              | Accepted        |
| [0012](0012-crash-safe-in-flight-request-accounting.md)    | Crash-safe in-flight request accounting: leases with heartbeat and expiry             | Accepted (PoC)  |
| [0013](0013-argocd-gitops.md)                              | Argo CD as the reference GitOps controller; controller-independent charts             | Proposed        |
| [0014](0014-bounded-research-gateway.md)                   | Bounded research gateway; untrusted content fetched without agent credentials         | Proposed        |
| [0015](0015-claim-scoped-budget-reservations.md)           | Claim-scoped budget reservations; released when the claim expires                     | Accepted (PoC)  |
| [0016](0016-cancel-and-failure-charge-the-reservation.md)  | A cancelled or failed request charges its reservation instead of returning it         | Accepted (PoC)  |
| [0017](0017-lapsed-lease-holds-the-reservation.md)         | A lapsed lease reclaims the slot, not the reservation                                 | Accepted (PoC)  |
| [0018](0018-finalization-credential-spends-the-reserve.md) | The finalization reserve is reachable only through a separate finalization credential | Accepted (PoC)  |
| [0019](0019-per-credential-request-counting.md)            | The request allowance is per credential, over one attempt-wide ceiling                | Accepted (PoC)  |
| [0020](0020-one-run-per-attempt.md)                        | A run exists once per attempt, guarded by a unique index                              | Accepted        |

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
it expires, so a crash between reserve and settle no longer shrinks the attempt's usable budget.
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

ADR-0006 is no longer blocked by the M0 gate: the gateway now forwards a non-streaming
`POST /v1/chat/completions` and the remaining questions are streaming, the CLI's BYOK
authentication flow, and adapter capabilities, all recorded in [M0 evidence](../m0-poc.md).
It is still unwritten, so it stays open rather than accepted.

[ADR-0013](0013-argocd-gitops.md) records Argo CD as the single GitOps controller for the
installation. It is Proposed, not Accepted, because nothing has been deployed; the design it
constrains is in [infrastructure management](../architecture/infrastructure-management.md) and
[the local macOS guide](../guides/local-macos-k3s.md).

## Template

```markdown
# ADR-000N: Title

- Status: Proposed | Accepted | Superseded by ADR-000M
- Date: YYYY-MM-DD
- Spec: §N

## Context
What forces are in play. Cite the spec requirement IDs.

## Decision
What we are doing.

## Consequences
What becomes easier, what becomes harder, what is now unverified.

## Verification
How this decision gets tested.
```
