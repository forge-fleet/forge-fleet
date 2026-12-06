using System.Security.Claims;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Authorization;
using Microsoft.AspNetCore.Authorization;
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
/// ([ADR-0031](https://github.com/forge-fleet/forge-fleet/blob/main/docs/adr/0031-capabilities-as-authorization-policies.md)'s
/// mechanism), refused <c>403</c> for a caller that does not hold it and <c>401</c> for one the platform
/// cannot authenticate. No readiness value is read from a column, because none exists: it is the same
/// pure <see cref="Worker.ReadinessAt"/> a claim refuses with. SPEC §12.3, §19, ADR-0025, ADR-0033.
/// </remarks>
public static class WorkerListEndpoints
{
    public static IEndpointRouteBuilder MapWorkerListEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v1/workers", ListAsync);
        return endpoints;
    }

    /// <summary>
    /// <c>200</c> with the registry narrowed to <c>readiness</c> when it is supplied, or every registered
    /// worker when it is not. An unclassifiable verdict name is refused rather than treated as "all", so a
    /// filter a client believes it applied never silently returns the fleet. SPEC §16.3, ADR-0033.
    /// </summary>
    private static async Task<IResult> ListAsync(
        [FromQuery] string? readiness,
        ClaimsPrincipal user,
        IAuthorizationService authorization,
        IWorkerStore store,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // An unauthenticated caller learns nothing about the fleet: 401 before any authorization
        // decision, so the answer cannot distinguish "no capability" from "no identity". SPEC §9.1.
        if (OperatorIdentity.ActorIdOf(user) is null)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Listing workers needs an authenticated operator identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        // Reading the whole registry is a platform-wide read, so it is a named policy rather than an
        // implicit consequence of being authenticated. ADR-0033.
        var decision = await authorization.AuthorizeAsync(user, resource: null, ControlPlaneCapabilities.Workers);
        if (!decision.Succeeded)
        {
            return Results.Problem(
                title: "Capability required",
                detail: $"Listing the worker registry requires the '{ControlPlaneCapabilities.Workers}' capability, which this token does not carry. ADR-0033.",
                statusCode: StatusCodes.Status403Forbidden,
                extensions: new Dictionary<string, object?>
                {
                    ["reason"] = WorkerErrorCode.CapabilityRequired.ToString(),
                    ["capability"] = ControlPlaneCapabilities.Workers,
                });
        }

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
