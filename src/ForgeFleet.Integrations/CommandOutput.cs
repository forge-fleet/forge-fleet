namespace ForgeFleet.Integrations;

/// <summary>
/// Where a one-shot command writes. Injected rather than reaching for <see cref="Console"/>
/// directly so the command's output — and the fact that it never contains a token — can be
/// asserted in a test.
/// </summary>
public sealed record CommandOutput(TextWriter Out, TextWriter Error)
{
    /// <summary>Writes to the process's standard streams.</summary>
    public static CommandOutput Console { get; } = new(System.Console.Out, System.Console.Error);
}
