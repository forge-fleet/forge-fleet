using ForgeFleet.Contracts.Audit;

namespace ForgeFleet.ControlPlane.Audit;

/// <summary>
/// The authorization verdict the pipeline reached before an endpoint ran, carried from
/// <see cref="Authorization.CommandCapabilityMiddleware"/> to the handler that mutates state. The handler
/// hands it to the store call that performs the mutation, so the audit row is written in the same
/// transaction as the change it authorized — never by a second save after the handler returns, which
/// would make the pair non-atomic. SPEC §9.1, §10, LC-08, ADR-0023.
/// </summary>
/// <param name="ActorId">The authenticated actor the policy was evaluated for.</param>
/// <param name="Capability">The capability the action required and the token carried.</param>
public sealed record AuditAllowance(string ActorId, string Capability);
