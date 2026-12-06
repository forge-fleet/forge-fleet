namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// One command type's availability on a run: the verdict the submit path would reach, and whether the
/// surface must confirm before sending it. SPEC §9.1, §16.10.
/// </summary>
/// <param name="Type">The command type this entry answers for.</param>
/// <param name="Verdict">Whether the submit path would accept it.</param>
/// <param name="Confirmation">Whether an explicit confirmation is required.</param>
public sealed record CommandPermission(
    AgentCommandType Type,
    CommandVerdict Verdict,
    CommandConfirmation Confirmation);
