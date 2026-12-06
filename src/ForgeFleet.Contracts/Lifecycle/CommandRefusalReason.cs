namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Why the submit path would refuse a command for a run as it stands. Each case names exactly one
/// refusal a console can explain, so the answer is never a bare "not allowed". SPEC §9.1, §11.2.
/// </summary>
public abstract record CommandRefusalReason
{
    private CommandRefusalReason()
    {
    }

    /// <summary>
    /// The caller's token does not carry the capability this command type needs, which the submit path
    /// refuses with <c>403</c> before the handler runs. SPEC §9.1, ADR-0031.
    /// </summary>
    public sealed record Capability(string Name) : CommandRefusalReason;

    /// <summary>
    /// The command type has no authorization policy at all, so the submit path refuses it rather than
    /// allowing it by default. SPEC §9.1, ADR-0031.
    /// </summary>
    public sealed record PolicyMissing : CommandRefusalReason;

    /// <summary>
    /// The run's state does not accept this command — the submit path's <c>422</c> with
    /// <see cref="CommandRejectionReason.NotAcceptableInCurrentState"/>. SPEC §9.1.
    /// </summary>
    public sealed record StateMachine : CommandRefusalReason;

    /// <summary>
    /// The command is acceptable for the run's state, but the closed table has no edge to the state the
    /// command moves it to — the submit path's <c>409</c> with
    /// <see cref="CommandConflictReason.IllegalTransition"/>. SPEC §11.2.
    /// </summary>
    public sealed record Transition : CommandRefusalReason;
}
