namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// What aborting a turn did. The value deliberately cannot say the provider stopped billing: revoking a
/// token or dropping a stream does not stop inference the provider already began, so an adapter that
/// claimed otherwise would be the false success LLM-04 forbids. SPEC LLM-04, §16.5.
/// </summary>
public sealed record RuntimeAbort
{
    /// <summary>The provider may still be billing for work it already accepted. Always true today.</summary>
    public const bool ProviderMayStillBeBilling = true;

    /// <summary>Whether the adapter stopped handing new work to the turn. Not a billing guarantee.</summary>
    public required bool TurnStopped { get; init; }

    public string? Detail { get; init; }

    public static RuntimeAbort Stopped(string? detail = null) => new() { TurnStopped = true, Detail = detail };

    public static RuntimeAbort AlreadyStopped(string? detail = null) => new() { TurnStopped = true, Detail = detail };
}
