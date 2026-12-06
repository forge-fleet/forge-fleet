using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ForgeFleet.ControlPlane.Workers;

/// <summary>
/// The worker-registry read of <c>GET /v1/workers</c> from SPEC §12.3: every registered worker with its
/// readiness computed at this request's instant, optionally narrowed to one verdict. The path is a literal
/// collection segment, so it does not shadow the per-worker <c>/v1/workers/{workerId}</c> route.
/// </summary>
/// <remarks>
/// A worker belongs to no project (SPEC §10), so this is a platform-wide read rather than a
/// project-scoped one: the tenancy decision of ADR-0033 is a separate <c>workers</c> capability
/// enforced as a named policy, so the authorization pipeline refuses a caller that does not hold it
/// (<c>403</c>, with the capability named) and answers an unauthenticated caller <c>401</c> before this
/// handler runs. No readiness value is read from a column, because none exists: it is the same pure
/// <see cref="Worker.ReadinessAt"/> a claim refuses with. SPEC §12.3, §19, ADR-0025, ADR-0031, ADR-0033.
/// </remarks>
public static class WorkerListEndpoints
{
    public static IEndpointRouteBuilder MapWorkerListEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // The capability is endpoint metadata, so the authorization pipeline refuses a caller without it
        // before this handler is reached; the handler has no `if` to remember to repeat (ADR-0031).
        // CapabilityAuthorizationResultHandler adds the reason/capability body the client branches on.
        endpoints
            .MapGet("/v1/workers", ListAsync)
            .RequireAuthorization(ControlPlaneCapabilities.Workers);
        return endpoints;
    }

    /// <summary>
    /// <c>200</c> with the registry narrowed to <c>readiness</c> when it is supplied, or every registered
    /// worker when it is not. An unclassifiable verdict name is refused rather than treated as "all", so a
    /// filter a client believes it applied never silently returns the fleet. SPEC §16.3, ADR-0033.
    /// </summary>
    private static async Task<IResult> ListAsync(
        [FromQuery] string? readiness,
        IWorkerStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        WorkerReadiness? parsed = null;
        if (readiness is not null)
        {
            // Matched against the names rather than parsed: Enum.TryParse also accepts a numeric string, so
            // "3" would silently mean a verdict the caller never named. SPEC §16.3.
            var name = Enum.GetNames<WorkerReadiness>()
                .FirstOrDefault(n => string.Equals(n, readiness.Trim(), StringComparison.OrdinalIgnoreCase));

            if (name is null)
            {
                return Invalid(
                    $"'readiness' must be one of {string.Join(", ", Enum.GetNames<WorkerReadiness>())}.");
            }

            parsed = Enum.Parse<WorkerReadiness>(name);

            if (parsed is WorkerReadiness.NotRegistered)
            {
                // NotRegistered is the absence of a row, so no listed worker can hold it. Answering an
                // empty page would look like an empty fleet. SPEC §16.3, ADR-0033.
                return Invalid(
                    "'readiness' cannot be 'NotRegistered': a worker the platform does not know is not in the registry.");
            }
        }

        var workers = await store.ListAsync(parsed, timeProvider.GetUtcNow(), cancellationToken);

        return Results.Ok(new WorkerListResponse(workers));
    }

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "Invalid worker query", detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
