using System.Collections.Frozen;

namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Turns a run's state and a caller's capabilities into what a surface may offer, using the same
/// predicates the submit path uses rather than a second copy of them. A console that duplicated
/// <see cref="AgentRunTransitions"/> could disagree with the server; reading this instead makes the two
/// answers one computation. SPEC §9.1, §16.10.
/// </summary>
/// <remarks>
/// The order of the checks is the submit path's order, and that matters: the capability gate runs in
/// middleware before the handler, so a missing capability is reported even when the run's state would
/// also refuse the command. A divergence between this projection and the submit path is the bug the
/// table-driven test exists to catch.
/// </remarks>
public static class CommandPermissionProjection
{
    /// <summary>
    /// What a surface must confirm before sending a command, as data. SPEC §16.10: consequential
    /// commands require an explicit confirmation, and Kill during a security incident may be initiated
    /// by an automated policy without a user confirmation.
    /// </summary>
    private static readonly FrozenDictionary<AgentCommandType, CommandConfirmation> ConfirmationPolicy =
        new Dictionary<AgentCommandType, CommandConfirmation>
        {
            // Reversible instruction changes; nothing is destroyed by sending one. SPEC §16.10.
            [AgentCommandType.Steer] = CommandConfirmation.NotRequired,
            [AgentCommandType.Pause] = CommandConfirmation.NotRequired,
            [AgentCommandType.Resume] = CommandConfirmation.NotRequired,
            [AgentCommandType.Checkpoint] = CommandConfirmation.NotRequired,
            [AgentCommandType.RequestStatus] = CommandConfirmation.NotRequired,
            // Raising the limit spends money, and ending work is not reversible. SPEC §16.10.
            [AgentCommandType.ExtendBudget] = CommandConfirmation.Required,
            [AgentCommandType.Finalize] = CommandConfirmation.Required,
            [AgentCommandType.Cancel] = CommandConfirmation.Required,
            [AgentCommandType.Kill] = CommandConfirmation.RequiredExceptIncidentAutomation,
        }.ToFrozenDictionary();

    /// <summary>Every command type a surface may be offered, in the contract's own order.</summary>
    public static IReadOnlyList<AgentCommandType> CommandTypes { get; } =
        Enum.GetValues<AgentCommandType>();

    /// <summary>
    /// The confirmation a command type needs. A type with no entry is
    /// <see cref="CommandConfirmation.Required"/>: a command added to the contract without a policy is
    /// treated as consequential rather than silently safe, the same fail-closed direction the capability
    /// gate takes. SPEC §9.1, §16.10.
    /// </summary>
    public static CommandConfirmation ConfirmationFor(AgentCommandType type) =>
        ConfirmationPolicy.TryGetValue(type, out var confirmation)
            ? confirmation
            : CommandConfirmation.Required;

    /// <summary>
    /// The verdict the submit path would reach for <paramref name="type"/> on a run in
    /// <paramref name="state"/>, judged by the caller's capabilities. SPEC §9.1, §11.2, §16.10.
    /// </summary>
    /// <param name="requiredCapability">
    /// The capability <paramref name="type"/> needs, or <see langword="null"/> when the type has no
    /// policy — the same nullable answer the submit path's <c>ICommandCapabilityPolicy</c> gives.
    /// </param>
    /// <param name="callerHasCapability">
    /// Whether the caller holds the named capability. Not called when the type has no policy.
    /// </param>
    public static CommandVerdict VerdictFor(
        AgentCommandType type,
        AgentRunState state,
        string? requiredCapability,
        Func<string, bool> callerHasCapability)
    {
        ArgumentNullException.ThrowIfNull(callerHasCapability);

        // The command gate refuses a type with no policy before the handler runs, so it is a refusal in
        // its own right rather than a state answer. SPEC §9.1, ADR-0031.
        if (requiredCapability is not { } capability)
        {
            return new CommandVerdict.Refused(new CommandRefusalReason.PolicyMissing());
        }

        if (!callerHasCapability(capability))
        {
            return new CommandVerdict.Refused(new CommandRefusalReason.Capability(capability));
        }

        var command = CommandOf(type);

        // The applier's order: acceptance first. A command the run's state does not accept is the
        // submit path's 422, whatever the transition table would say about it. SPEC §9.1.
        if (!command.IsAcceptableIn(state))
        {
            return new CommandVerdict.Refused(new CommandRefusalReason.StateMachine());
        }

        return command.TargetState is { } target && !AgentRunTransitions.CanTransition(state, target)
            ? new CommandVerdict.Refused(new CommandRefusalReason.Transition())
            : new CommandVerdict.Allowed();
    }

    /// <summary>
    /// Every command type with its verdict and confirmation, so a surface renders the whole list and
    /// never infers that a missing entry means "not offered". SPEC §16.10.
    /// </summary>
    public static IReadOnlyList<CommandPermission> Project(
        AgentRunState state,
        Func<AgentCommandType, string?> requiredCapability,
        Func<string, bool> callerHasCapability)
    {
        ArgumentNullException.ThrowIfNull(requiredCapability);
        ArgumentNullException.ThrowIfNull(callerHasCapability);

        return [.. CommandTypes.Select(type => new CommandPermission(
            type,
            VerdictFor(type, state, requiredCapability(type), callerHasCapability),
            ConfirmationFor(type)))];
    }

    /// <summary>
    /// A minimal command instance of <paramref name="type"/>, built only so the one acceptance predicate
    /// can be asked. Every other field is a fixed placeholder: <see cref="AgentCommand.IsAcceptableIn"/>
    /// reads the type and the state and nothing else. SPEC §9.1.
    /// </summary>
    private static AgentCommand CommandOf(AgentCommandType type) => new()
    {
        CommandId = 0,
        RunId = 0,
        Sequence = 0,
        Type = type,
        ActorId = string.Empty,
        IdempotencyKey = string.Empty,
        ExpectedRunVersion = 0,
    };
}
