# Architecture Decision Records

One file per decision, numbered sequentially. An ADR is written when a decision is
made, and superseded — never rewritten — when it changes.

See [AGENTS.md](../../AGENTS.md) for how the repository is worked in and
[dev-setup.md](../dev-setup.md) to build and run it. Requirements live in
[SPEC.md](../../SPEC.md); the status of every contract is tracked in
[§27](../../SPEC.md#27-contract-status).

| ADR                                            | Title                                                                          | Status            |
| ---------------------------------------------- | ------------------------------------------------------------------------------ | ----------------- |
| [0001](0001-dotnet-modular-monolith.md)        | .NET modular monolith with Contracts as the shared boundary                    | Accepted          |
| 0002                                           | Sandbox runtime (Kubernetes Job + namespace templates)                         | Pending           |
| [0003](0003-development-jwt-authentication.md) | Development JWT authentication; production issuer deferred                     | Accepted          |
| [0004](0004-postgresql-storage.md)             | PostgreSQL storage: schema, optimistic concurrency, transactional outbox       | Accepted          |
| 0005                                           | Policy ownership (versioned Control Plane policy → K3s)                        | Pending           |
| 0006                                           | Copilot runtime adapter: SDK vs CLI-only, and the wire API through the Gateway | Blocked on M0 PoC |
| [0007](0007-command-application-layer.md)      | Command application as one Contracts function                                  | Accepted          |

The backlog these come from is SPEC §25; the ordering follows SPEC §22 ("Write ADRs for
.NET, sandbox runtime, auth, storage, and policy ownership").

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
