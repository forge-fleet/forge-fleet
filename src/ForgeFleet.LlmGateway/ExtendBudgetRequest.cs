namespace ForgeFleet.LlmGateway;

/// <summary>
/// Operator request to change an attempt's budget ceilings. Every value is a positive ceiling the
/// Gateway applies; the endpoint refuses a non-positive value rather than clamping it, so a caller
/// cannot silently widen or shrink a limit it did not intend to. SPEC §15.2.
/// </summary>
/// <remarks>
/// Public and top-level on purpose: the minimal-API request-delegate generator can only bind a body
/// type it can see, so an inaccessible nested type would send this endpoint back to runtime
/// generation (ASP.NET Core diagnostic RDG012).
/// </remarks>
public sealed record ExtendBudgetRequest(
    long InputTokenLimit,
    long OutputTokenLimit,
    int RequestLimit,
    int MaxConcurrentRequests);
