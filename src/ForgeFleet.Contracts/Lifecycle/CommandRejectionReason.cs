namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Why a command was refused before it changed anything. Each value is an explicit refusal
/// that the caller must surface; an unsupported case is never a silent no-op. SPEC §16.3.
/// </summary>
public enum CommandRejectionReason
{
    /// <summary>The command's own deadline passed before it could be applied. SPEC §16.4.</summary>
    Expired,

    /// <summary>The run's current state does not permit this command. SPEC §9.1.</summary>
    NotAcceptableInCurrentState,

    /// <summary>
    /// Applying the command needs validation or support this build does not have, so the command
    /// is refused instead of being applied on a guess. Today this is only
    /// <see cref="AgentCommandType.ExtendBudget"/>, which cannot be applied without the Gateway
    /// validating new limits against consumed budget and outstanding reservations.
    /// SPEC §16.3, §16.9.
    /// </summary>
    NotImplemented,
    BelowConsumedUsage,
}
