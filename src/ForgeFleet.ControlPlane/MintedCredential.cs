namespace ForgeFleet.ControlPlane;

/// <summary>A Gateway credential returned only to an in-memory caller for immediate delivery.</summary>
public sealed record MintedCredential(
    string Token,
    DateTimeOffset ExpiresAt,
    int RequestLimit,
    int MaxConcurrentRequests,
    long InputTokenLimit,
    long OutputTokenLimit);
