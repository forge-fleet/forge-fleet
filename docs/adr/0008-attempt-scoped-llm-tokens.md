# ADR-0008: Attempt-scoped LLM tokens at the Gateway; provider key confined to one client

|                  |                                                                                                                                                                                                                                                                                      |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| **Status**       | Accepted (PoC scope; **extended** by [ADR-0038](0038-gateway-streams-and-charges-a-broken-stream.md), which adds the streaming path this ADR records as absent)                                                                                                                                                                                                                                                                 |
| **Date**         | 2026-12-01                                                                                                                                                                                                                                                                           |
| **Spec**         | [§15 LLM Gateway](../../SPEC.md#15-llm-gateway-and-budget-accounting) · [LLM-01…LLM-05](../../SPEC.md#151-functional-requirements) · [§15.2 Gateway MUSTs](../../SPEC.md#152-gateway-musts-lifecycle-accounting) · [§17 Security](../../SPEC.md#17-security-and-managed-egress)      |
| **Related**      | [ADR index](README.md) · [ADR-0001](0001-dotnet-modular-monolith.md) · [ADR-0003](0003-development-jwt-authentication.md) · [M0 evidence](../m0-poc.md)                                                                                                                              |
| **Verification** | [ModelAccessGrantTests](../../tests/unit/ForgeFleet.Contracts.Tests/ModelAccessGrantTests.cs) · [AttemptTokenTests](../../tests/unit/ForgeFleet.Contracts.Tests/AttemptTokenTests.cs) · [GatewayMeteringTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/GatewayMeteringTests.cs) |

## Context

[SPEC §15](../../SPEC.md#15-llm-gateway-and-budget-accounting) makes the Gateway a metering and
policy layer for a real coding engine, and [LLM-01](../../SPEC.md#151-functional-requirements)
requires an opaque, attempt-scoped token per attempt with an allowlist, a TTL, and request and
concurrency caps — while the upstream provider key never reaches the agent. The M0 gate is the
smallest evidence that this can hold: Copilot BYOK pointed at the Gateway instead of at a
provider.

Two decisions were genuinely open and are settled here rather than left as convention:

1. What the agent presents, and what the Gateway stores about it.
2. Where the provider key may exist in the process.

Everything else the PoC does is forced by §15.2: reserve before forwarding, reconcile after,
never treat unknown usage as free, and never let an ordinary request consume the finalization
reserve.

## Decision

**The token is an opaque random bearer value; the Gateway stores only its SHA-256.** There is no
structure to parse, no claim to trust, and no signature to forge. `AttemptToken` in
`Contracts` mints 32 random bytes as base64url and hashes a presented value with SHA-256. A grant
is found by hash, so a dump of Gateway state cannot be replayed as a credential, and the raw
token exists only in the mint response. Hash comparison is by dictionary lookup on a
cryptographically random value, not a low-entropy secret, so a constant-time index is not
required; the operator credential, which is a shared secret, *is* compared in constant time.

**Policy is evaluated by a pure function over an immutable grant.** `ModelAccessGrant.Evaluate`
in `Contracts` takes the model, the clock, and the two counters, and returns a closed
`ModelAccessDecision`. It has no I/O and no clock of its own, so the rule — revocation outranks
expiry, which outranks model allowlisting, which outranks the request cap, which outranks
concurrency — is unit-tested without a host. Mutable accounting stays in `AttemptSession`, which
also owns the lock that makes "check the caps, then claim a slot" atomic.

**The provider key exists in exactly one type.** `HttpProviderClient` attaches the configured key
to an outbound request and nothing else reads it. It also builds the URL itself from
`LlmGateway:Provider:BaseUrl`, appending a fixed `chat/completions` path, and the named
`HttpClient` refuses redirects. A caller therefore cannot choose a host, a path, or a header that
reaches the provider ([LLM-05](../../SPEC.md#151-functional-requirements)). That construction is a
literal path constant, not something assembled from request input, and a test feeds a body
containing `url`, `base_url`, and `path` fields to show the call still goes to the configured
root. `/healthz` reports whether a key is configured, never its value.

**Grants are persisted in PostgreSQL, not held in process memory**
([ADR-0011](0011-stateless-services-and-grant-persistence.md)). The historical paragraph below
records what the first M0 cut did and why it was wrong for more than one instance.

~~**Grants were held in process memory for the first PoC cut.**~~ *(Superseded by
[ADR-0011](0011-stateless-services-and-grant-persistence.md).)* `GrantStore` was a concrete, process-local
`ConcurrentDictionary` keyed by token hash, and it owns the per-attempt budget and counters as well
as revocation. The state is not optional: the mint call and every later call that presents the
token are separate requests, and the per-attempt caps of [LLM-01](../../SPEC.md#151-functional-requirements)
and the reserve-then-reconcile rule of [LLM-02](../../SPEC.md#151-functional-requirements) cannot
be evaluated without a ledger that survives between them. A restart loses every grant, which fails
safe: an agent whose token vanished is refused rather than over-served.

~~It is deliberately a class, not an interface.~~ *(Superseded: the store is now the
`IGrantStore` interface of [ADR-0011](0011-stateless-services-and-grant-persistence.md), because the
atomicity boundary is the store's to define.)* There was one implementation and no test substitutes
it, so an interface would have been an abstraction with no second case — the opposite of the KISS
rule in [AGENTS.md](../../AGENTS.md). Revocation is a method on the store rather than a filter over
an enumerated collection, so no caller can observe another attempt's session.

**`Contracts` gained a small `Llm` namespace, not a hosting dependency.** The grant, the decision,
the token functions, and the metered record are domain vocabulary with no I/O, which keeps rule 2
of [AGENTS.md](../../AGENTS.md) intact while letting both a host and its tests speak the same
language.

**Minting is behind a separate operator credential and fails closed.** `LlmGateway:OperatorToken`
unset disables the mint endpoint entirely. This is local PoC authentication, not a production
issuer; selecting one remains open under [ADR-0003](0003-development-jwt-authentication.md).

## Consequences

- The Gateway has no notion of a user, a project, or a run beyond `AttemptId`. Attribution to a
  project and per-project limits ([§15.2](../../SPEC.md#152-gateway-musts-lifecycle-accounting))
  are not implemented.
- Streaming was not implemented in this PoC: a BYOK client asking for `stream: true` got a single
  JSON body. [ADR-0038](0038-gateway-streams-and-charges-a-broken-stream.md) adds it — the response
  is an event stream forwarded as the provider sent it, and a broken or disconnected stream charges
  its reservation rather than releasing it ([LLM-04](../../SPEC.md#151-functional-requirements)).
  A client disconnect closes the upstream request. Revocation does not: it withdraws the credential
  for new calls and deliberately leaves a live claim alone, so a revoked attempt's in-flight stream
  still runs to completion — that half of LLM-04 is not implemented, and [§27](../../SPEC.md#27-contract-status)
  keeps it `PoC required`.
- Usage accounting depends on the provider reporting `usage`. When it does not, the reservation is
  held and flagged `UsageEstimated`, so [LLM-03](../../SPEC.md#151-functional-requirements) holds
  conservatively rather than claiming a precise cap.
- The input estimate is a character-count heuristic, deliberately high. It can refuse a request
  that would have fit, which is the safe direction, and it is not a tokenizer.
- Provider-specific wire details — which model ids exist, whether a provider accepts
  `max_completion_tokens` — are operational facts. The Gateway overwrites both fields, so a caller
  cannot widen them, but a provider that ignores the cap still bills for what it generates.
- Real-provider behavior is unverified by the automated suite. The tests use a fake provider and
  prove Forge Fleet's own rules only; see [M0 evidence](../m0-poc.md) for what was and was not
  run against a real provider.

## Verification

`dotnet test ForgeFleet.sln`. The `Contracts` tests cover each refusal reason and the precedence
between them; the `LlmGateway` tests boot the real pipeline and cover a forwarded request, an
unknown/expired/revoked token, a model outside the grant, the request cap, budget refusal before
forwarding, usage settlement, unknown-usage holding, provider transport failure, the output clamp,
per-attempt concurrency, and that the key appears in no response, header, or health payload.
`HttpProviderClientTests` exercises the real HTTP client, which the endpoint tests bypass, covering
URL construction, key placement, and usage parsing.
