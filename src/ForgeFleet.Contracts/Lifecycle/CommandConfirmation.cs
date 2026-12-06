namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Whether a surface must obtain an explicit confirmation before it sends a command. It is data on the
/// permission read rather than a branch in each client, so two surfaces cannot disagree about which
/// actions are consequential. SPEC §16.10.
/// </summary>
public enum CommandConfirmation
{
    /// <summary>Safe or reversible: the surface may send it without asking. SPEC §16.10.</summary>
    NotRequired,

    /// <summary>Consequential: the surface must obtain an explicit confirmation. SPEC §16.10.</summary>
    Required,

    /// <summary>
    /// Consequential for a human operator, but an automated security-incident policy may initiate it
    /// without a user confirmation. SPEC §16.10 (Kill during an incident).
    /// </summary>
    RequiredExceptIncidentAutomation,
}
