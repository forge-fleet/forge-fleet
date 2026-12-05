namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// Whether a runtime adapter applied a command or refused it. The refusal is explicit and carries a code,
/// because an adapter that cannot apply an instruction must say so rather than let the platform assume
/// success. SPEC §16.3, §12.3.
/// </summary>
public enum CommandApplicationOutcome
{
    /// <summary>The adapter confirmed it applied the instruction. Not proof the agent complied. SPEC §12.3.</summary>
    Applied,

    /// <summary>The adapter refused. <see cref="CommandApplication.ErrorCode"/> says why. SPEC §16.3.</summary>
    Refused,
}
