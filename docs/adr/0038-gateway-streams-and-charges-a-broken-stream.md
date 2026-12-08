# ADR-0038: The Gateway streams one provider answer through the same admission and charges a broken stream

|                  |                                                                                                                                                                                                                                                                                                                                                                   |
| ---------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC)                                                                                                                                                                                                                                                                                                                                                    |
| **Date**         | 2026-12-07                                                                                                                                                                                                                                                                                                                                                        |
| **Spec**         | [§15 LLM Gateway](../../SPEC.md#15-llm-gateway-and-budget-accounting) · [LLM-02…LLM-05](../../SPEC.md#151-functional-requirements) · [§15.2 Gateway MUSTs](../../SPEC.md#152-gateway-musts-lifecycle-accounting)                                                                                                                                            |
| **Related**      | [ADR-0008](0008-attempt-scoped-llm-tokens.md) the non-streaming PoC this extends · [ADR-0012](0012-crash-safe-in-flight-request-accounting.md) the heartbeat that now must outlive a stream · [ADR-0015](0015-claim-scoped-budget-reservations.md) · [ADR-0016](0016-cancel-and-failure-charge-the-reservation.md) the charge rule applied to a broken stream |
| **Verification** | [GatewayStreamingTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/GatewayStreamingTests.cs) · [HttpProviderClientTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/HttpProviderClientTests.cs) · [GatewayMeteringTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/GatewayMeteringTests.cs)                                                             |

## Context

Copilot CLI requires a streaming provider, and [§15](../../SPEC.md#15-llm-gateway-and-budget-accounting)
says the Gateway "preserves original tool-call and streaming semantics". The PoC forwarded only a
non-streamed JSON body ([ADR-0008](0008-attempt-scoped-llm-tokens.md)), which left the streaming case
unanswered for three rules that already exist:

- [LLM-02](../../SPEC.md#151-functional-requirements) requires the reservation before forwarding, so the
  token, allowlist, and caps must be enforced *before* the first response byte or a stream could start and
  then discover it was over budget.
- [LLM-04](../../SPEC.md#151-functional-requirements) says a dropped connection does not prove the
  provider stopped billing, so a stream that breaks must not release its reservation.
- [LLM-03](../../SPEC.md#151-functional-requirements) says missing usage is held and surfaced as unknown,
  and a stream's trailing `usage` object is the only report an OpenAI-compatible provider is guaranteed to
  send.

The open question was implementation shape: how one request path serves both transports without a second
copy of admission and metering.

## Decision

### Admission runs once, before the transport is chosen

[`GatewayService.HandleAsync`](../../src/ForgeFleet.LlmGateway/GatewayService.cs) admits the request — token,
grant, model allowlist, request/concurrency caps, reservation — and only then branches on the caller's
`stream` flag. A refused request never touches the provider and never writes a byte, so the streaming
refusal is the same JSON error the non-streaming path returns. The `stream` flag is read from the body, refused if it is present and not a boolean, and
then owned by the Gateway: it is sent upstream as `true` or `false` so the provider cannot disagree with the
chosen transport, and a provider that ignores it is handled rather than parsed as events.

While streaming, the Gateway also sets `stream_options: { include_usage: true }`. An OpenAI-compatible
provider only appends the trailing `usage` event when asked, and a stream without it settles as unknown at
the reserved output cap — holding budget the provider never spent for the rest of the attempt. The option is
requested only on the streaming path, because it is meaningless on a JSON call and a provider may reject an
unknown field. A provider that still reports nothing is handled by the unknown-usage rule below.

### The response write is behind a sink, so the Gateway writes no HTTP

[`IGatewayStreamSink`](../../src/ForgeFleet.LlmGateway/IGatewayStreamSink.cs) is the seam: the service starts
the committed response on the first provider event, forwards each frame and flushes it, and can abort the
connection on a mid-stream provider failure. An abort is a truncated stream, not a fabricated `[DONE]`,
because a client that saw a clean end would believe an incomplete answer was complete.

### Four endings, and a successful stream is the only one recorded `Succeeded`

[`RequestOutcome`](../../src/ForgeFleet.LlmGateway/RequestOutcome.cs) makes the endings explicit. Two settle
and two charge, so the choice is not "settle unless something went wrong" but "settle against what the
provider reported, or charge the reservation":

| Ending | Ledger | Metered status |
| --- | --- | --- |
| The stream ended without error | settle, usage reported or held as unknown | `Succeeded` |
| The client disconnected | charge the reservation | `Cancelled` |
| The read failed, the body ended mid-event, or a `200` stream produced no event | charge the reservation, answer `502` | `ProviderError` |
| The provider refused before streaming | settle against what it reported (nothing) | `ProviderError` |

Nothing is written to a log on any of these paths. The Gateway logs no request, response, or frame body,
and `AStreamingRequest_DoesNotLeakTheProviderKeyOrThePrompt` asserts over a real log sink that neither the
key, the attempt token, the prompt text, nor a forwarded frame's payload appears in any message.

The provider's `[DONE]` marker ends the read: the Gateway stops enumerating there rather than waiting for
the socket to close, so a keep-alive connection cannot hold the claim and the reservation until the HTTP
timeout, and a reset after a completed answer settles on the usage the provider already reported instead of
charging. A clean end also settles when the provider never sent `[DONE]`: providers differ on that
terminator, and treating its absence as a failure would charge a complete answer twice over. "Broken" is an
interrupted read before the answer finished, never a stream that merely stopped.

Settle and charge were already the two rules ([ADR-0016](0016-cancel-and-failure-charge-the-reservation.md));
streaming makes the "broken" case ordinary rather than exceptional, so the outcome is a closed type instead of
a set of `catch` blocks whose coverage a reader must reconstruct. The reservation is never released as unused
after the provider was handed the request, and it is charged as actual rather than unknown because the
reserved worst case is known — unknown is reserved for a provider that finished and said nothing.

### The upstream connection's lifetime is the sequence's lifetime

[`HttpProviderClient.StreamAsync`](../../src/ForgeFleet.LlmGateway/HttpProviderClient.cs) returns an
`IAsyncEnumerable<ProviderStreamEvent>` that disposes the `HttpResponseMessage` when enumeration ends — by
completion, by a read failure, or by the consumer's `await foreach` stopping early. A client disconnect stops
the consumer, disposes the response, and closes the upstream request, so the provider is not left generating
into a buffer and the reservation is not held past `LapsedHoldDuration`. The existing heartbeat
([ADR-0012](0012-crash-safe-in-flight-request-accounting.md)) keeps a long stream's claim alive, which is the
mechanism that ADR anticipated for exactly this case.

## Consequences

- A stream's usage is whatever the provider reports in its events; the Gateway does not count tokens itself,
  even after asking for `include_usage`, so a provider that still reports nothing leaves the stream held at the
  reservation and flagged, exactly as the non-streaming path does.
- Each event's payload is forwarded unmodified, so a tool-call delta or a provider-specific field reaches the
  client intact. Line endings are normalised to LF — the form an SSE client parses — so the framing is valid
  SSE rather than a byte-for-byte copy of a CRLF provider. The Gateway parses only `data:` lines for `usage`
  and `[DONE]`, and writes no frame content to a log.
- A request that is still streaming when its lease lapses keeps its reservation under
  [ADR-0017](0017-lapsed-lease-holds-the-reservation.md); a stream that outlives `LapsedHoldDuration` is
  charged on completion if its row survives, and is otherwise reported through the reservation that was
  already held.
- A *revoke* does not stop a stream in flight. It withdraws the credential for new calls and leaves a live
  claim alone ([ADR-0021](0021-lease-lifecycle-and-expiry.md)), so the run-to-completion half of
  [LLM-04](../../SPEC.md#151-functional-requirements) is unimplemented and [§27](../../SPEC.md#27-contract-status)
  keeps it `PoC required`. Only a client disconnect closes the upstream request today.
- Tool-call fidelity beyond forwarding, provider-specific usage extensions, and mid-turn steering remain
  unverified; [§27](../../SPEC.md#27-contract-status) keeps them separate rows.

## Verification

`dotnet test ForgeFleet.sln`. [GatewayStreamingTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/GatewayStreamingTests.cs)
boots the real pipeline and covers ordered forwarding, the unchanged non-streaming body, a refusal with no
token and over the request cap before any byte, settle on reported usage, charge on a mid-stream break, the
unknown-usage hold, the upstream close and charge on a client disconnect, a provider refusal, and the absence
of the key and the prompt in the stream. [HttpProviderClientTests](../../tests/unit/ForgeFleet.LlmGateway.Tests/HttpProviderClientTests.cs)
covers the wire edge: chunk-split reading, the usage on the last event, the `[DONE]` marker, an
EOF-truncated body flagged rather than settled, CRLF framing normalised to LF, a JSON answer that is not a
stream, and an error status that keeps its body.
