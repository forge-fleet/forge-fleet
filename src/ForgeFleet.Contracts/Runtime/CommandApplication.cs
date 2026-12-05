namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// The result of handing one <see cref="Lifecycle.AgentCommand"/> to a runtime adapter. <c>Applied</c> is the
/// adapter's confirmation that it applied the instruction, never a claim that the agent complied;
/// <c>Refused</c> is an explicit capability or adapter error that retrying cannot fix when
/// <see cref="RuntimeErrorCodes.IsPermanent"/> says so. SPEC §12.3, §16.3.
/// </summary>
public sealed record CommandApplication(CommandApplicationOutcome Outcome, string? ErrorCode = null, string? Detail = null)
{
    public static CommandApplication Applied() => new(CommandApplicationOutcome.Applied);

    public static CommandApplication Refused(string errorCode, string? detail = null) =>
        new(CommandApplicationOutcome.Refused, errorCode, detail);

    /// <summary>Whether this is a refusal the platform must not retry. SPEC §16.4.</summary>
    public bool IsPermanentRefusal =>
        Outcome is CommandApplicationOutcome.Refused && RuntimeErrorCodes.IsPermanent(ErrorCode);
}
