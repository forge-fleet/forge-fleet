using System.Text.Json;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// The identity of a request that owns a concurrency slot: which grant and claim it holds, which
/// attempt and request it belongs to, the prepared body, and the budget it reserved. Grouping them
/// keeps <see cref="RequestScope"/> from taking every value as its own constructor argument, and they
/// travel together on every path that releases or meters the claim. SPEC §15.2, LLM-05.
/// </summary>
/// <param name="TokenHash">Hashed attempt token, so the raw token is never carried around.</param>
/// <param name="ClaimId">The lease handle required to release or extend the claim.</param>
/// <param name="Context">Attempt and request identity, plus the start timestamp for latency.</param>
/// <param name="Body">The prepared provider request body.</param>
/// <param name="Stream">Whether the caller asked for a streamed answer.</param>
/// <param name="ReservedInputTokens">Input estimate held at reservation time.</param>
/// <param name="ReservedOutputTokens">Output cap held at reservation time.</param>
internal sealed record ScopedRequest(
    string TokenHash,
    string ClaimId,
    RequestContext Context,
    JsonElement Body,
    bool Stream,
    long ReservedInputTokens,
    long ReservedOutputTokens);
