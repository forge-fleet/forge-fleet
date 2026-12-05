namespace ForgeFleet.Contracts.Runtime;

/// <summary>
/// Whether a runtime host started the run's session. <c>Started</c> is the adapter's confirmation, so a caller
/// may report <c>Starting → Running</c>; <c>Refused</c> is explicit and names a code, because a run the runtime
/// will not start must not be left looking started. SPEC §12.3, §16.3.
/// </summary>
public sealed record RunStartReport(bool Started, string? ErrorCode = null, string? Detail = null)
{
    public static RunStartReport Accepted() => new(true);

    public static RunStartReport Refused(string errorCode, string? detail = null) =>
        new(false, errorCode, detail);
}
