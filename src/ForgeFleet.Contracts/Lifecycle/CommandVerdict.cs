namespace ForgeFleet.Contracts.Lifecycle;

/// <summary>
/// Whether a run accepts one command type right now, and — when it does not — the answer the submit
/// path would give. A surface reads this instead of re-deriving legality, which is how a console and
/// the server stay in agreement about what may be offered. SPEC §9.1, §16.10.
/// </summary>
public abstract record CommandVerdict
{
    private CommandVerdict()
    {
    }

    /// <summary>The submit path would accept the command for the run's current state.</summary>
    public sealed record Allowed : CommandVerdict;

    /// <summary>The submit path would refuse the command, for the stated reason.</summary>
    public sealed record Refused(CommandRefusalReason Reason) : CommandVerdict;
}
