using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Llm;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// A grant plus the accounting that belongs to it, as read from the store. It is a value, not a
/// live object: mutating it changes nothing until the next store operation succeeds, which is what
/// keeps the Gateway free of state that only one instance can see. SPEC §15.2.
/// </summary>
public sealed record GrantSnapshot
{
    public required ModelAccessGrant Grant { get; init; }

    public required RunBudgetState Budget { get; init; }

    /// <summary>
    /// Requests made through the credential that presented this token. The attempt-wide total is
    /// <see cref="RequestsUsed"/>; per-credential counting is what lets a finalization credential
    /// spend its own allowance after ordinary work has exhausted the ordinary one. SPEC §15.2,
    /// ADR-0019.
    /// </summary>
    public required int CredentialRequestsUsed { get; init; }

    public required int RequestsUsed { get; init; }

    /// <summary>Live in-flight claims, each with its lease. Expired claims are excluded when read.</summary>
    public required InFlightLeaseSet InFlight { get; init; }
}
