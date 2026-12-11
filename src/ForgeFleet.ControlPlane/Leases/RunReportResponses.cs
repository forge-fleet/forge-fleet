using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.ControlPlane.Leases;

/// <summary>
/// The answers the two leaseholder run reports share: a fenced call is always <c>409</c> with the same stable
/// <c>reason</c>/<c>fence</c> extensions, so a Supervisor can handle a refused start and a refused finish
/// identically. SPEC §11.3.
/// </summary>
internal static class RunReportResponses
{
    public static IResult Refused(LeaseFence fence) =>
        Results.Problem(
            title: "Lease refused",
            detail: fence switch
            {
                LeaseFence.WrongWorker => "The lease is held by another worker, so this report is not this caller's to make.",
                LeaseFence.StaleEpoch => "The presented epoch is not the run's current fencing epoch; a later holder has superseded this worker.",
                LeaseFence.Lapsed => "The lease has lapsed or ended, so it cannot carry this report.",
                _ => throw new InvalidOperationException($"Unhandled fence {fence}."),
            },
            statusCode: StatusCodes.Status409Conflict,
            extensions: Reason("LeaseRefused", fence.ToString(), "fence"));

    public static IResult Invalid(string title, string detail) =>
        Results.Problem(title: title, detail: detail, statusCode: StatusCodes.Status400BadRequest);

    public static Dictionary<string, object?> Reason(string reason, string? extraValue = null, string extraName = "state")
    {
        var extensions = new Dictionary<string, object?> { ["reason"] = reason };

        if (extraValue is not null)
        {
            extensions[extraName] = extraValue;
        }

        return extensions;
    }
}
