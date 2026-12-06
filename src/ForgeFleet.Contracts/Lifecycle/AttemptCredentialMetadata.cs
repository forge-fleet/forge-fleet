namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// The metadata the Control Plane keeps about an attempt's credential, without the token itself. It is
/// a domain value rather than a persistence row so a service reports it from the domain model, and the
/// raw credential never leaves the response that minted it (ADR-0026).
/// </summary>
public sealed record AttemptCredentialMetadata(
    DateTimeOffset? ExpiresAt,
    int? RequestLimit,
    int? MaxConcurrentRequests,
    long? InputTokenLimit,
    long? OutputTokenLimit);
