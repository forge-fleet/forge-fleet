using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.AgentRuns;

/// <summary>
/// One entry of the command-permission read: the command type, whether the submit path would accept it,
/// and whether a surface must confirm it first. SPEC §16.10.
/// </summary>
/// <param name="Type">The command type.</param>
/// <param name="Allowed">Whether the submit path would accept the command right now.</param>
/// <param name="Reason">
/// The stable refusal reason when <paramref name="Allowed"/> is <see langword="false"/>, or
/// <see langword="null"/> when it is allowed. Paired with <see cref="Capability"/> so a surface can name
/// the missing capability rather than only the word "refused".
/// </param>
/// <param name="Capability">
/// The capability the refusal names, when <paramref name="Reason"/> is <c>Capability</c>; otherwise
/// <see langword="null"/>.
/// </param>
/// <param name="Confirmation">Whether the surface must obtain an explicit confirmation first.</param>
public sealed record CommandPermissionResponse(
    AgentCommandType Type,
    bool Allowed,
    string? Reason,
    string? Capability,
    CommandConfirmation Confirmation)
{
    /// <summary>Projects one Contracts verdict onto the wire shape. SPEC §16.10.</summary>
    public static CommandPermissionResponse FromDomain(CommandPermission permission)
    {
        ArgumentNullException.ThrowIfNull(permission);

        return permission.Verdict switch
        {
            CommandVerdict.Allowed => new(
                permission.Type,
                Allowed: true,
                Reason: null,
                Capability: null,
                permission.Confirmation),
            CommandVerdict.Refused { Reason: CommandRefusalReason.Capability capability } => new(
                permission.Type,
                Allowed: false,
                Reason: nameof(CommandRefusalReason.Capability),
                capability.Name,
                permission.Confirmation),
            CommandVerdict.Refused { Reason: CommandRefusalReason.PolicyMissing } => new(
                permission.Type,
                Allowed: false,
                Reason: nameof(CommandRefusalReason.PolicyMissing),
                Capability: null,
                permission.Confirmation),
            CommandVerdict.Refused { Reason: CommandRefusalReason.StateMachine } => new(
                permission.Type,
                Allowed: false,
                Reason: nameof(CommandRefusalReason.StateMachine),
                Capability: null,
                permission.Confirmation),
            CommandVerdict.Refused { Reason: CommandRefusalReason.Transition } => new(
                permission.Type,
                Allowed: false,
                Reason: nameof(CommandRefusalReason.Transition),
                Capability: null,
                permission.Confirmation),
            CommandVerdict.Refused refused => throw new InvalidOperationException(
                $"Unhandled refusal reason {refused.Reason.GetType().Name}."),
            var verdict => throw new InvalidOperationException($"Unhandled verdict {verdict.GetType().Name}."),
        };
    }
}
