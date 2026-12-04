using System.Security.Claims;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Workers;

namespace ForgeFleet.ControlPlane;

/// <summary>
/// The worker identity check the delivery endpoints share: the caller must be authenticated and must
/// be the worker it names in the path. A mismatch is <c>403</c> rather than a silent substitution,
/// because acting under another worker's name would put the fence on the wrong party. SPEC §9.1,
/// §11.3, ADR-0003.
/// </summary>
public static class WorkerIdentity
{
    /// <returns>The refusal to return, or <see langword="null"/> when the caller is the named worker.</returns>
    public static IResult? Authorize(ClaimsPrincipal user, string workerId)
    {
        if (OperatorIdentity.ActorIdOf(user) is not { } caller)
        {
            return Results.Problem(
                title: "Authentication required",
                detail: "Command delivery needs an authenticated worker identity. Authentication is not configured yet (ADR-0003).",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (!string.Equals(caller, workerId, StringComparison.Ordinal))
        {
            return Results.Problem(
                title: "Worker identity mismatch",
                detail: "A worker may only read and report on commands for leases it holds under its own identity.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        return null;
    }

    /// <summary>
    /// <see cref="Authorize"/> plus the rules that keep the path id and the stored key the same string.
    /// </summary>
    /// <remarks>
    /// Identity is compared on the raw path value, so normalization must not happen after it: if a
    /// padded id were authorized and then trimmed for storage, <c>"w"</c> and <c>" w "</c> would be two
    /// identities addressing one row, and each could act for the other. Refusing a non-canonical id
    /// keeps the stored key and the authorized identity identical, so every later read — readiness, claim
    /// — finds the row the registration wrote. SPEC §9.1, §12.3, ADR-0025.
    /// </remarks>
    /// <returns>The refusal to return, or <see langword="null"/> when the caller is this canonical worker.</returns>
    public static IResult? AuthorizeCanonical(
        ClaimsPrincipal user,
        string rawWorkerId,
        out string workerId)
    {
        workerId = rawWorkerId;

        // Checked after identity, so a caller acting for another worker learns nothing about the shape
        // that worker's id must have.
        if (Authorize(user, rawWorkerId) is { } refusal)
        {
            return refusal;
        }

        // The id is the row key, so a value the column cannot store must be refused here rather than
        // failing the insert as a 500. SPEC §12.3, §16.3.
        if (IdentifierRules.Check(rawWorkerId) is { } problem)
        {
            return problem switch
            {
                IdentifierProblem.TooLong => Problem(
                    $"A worker id must be at most {ControlPlaneDbContext.MaxIdentifierLength} characters.",
                    WorkerErrorCode.FieldTooLong),
                IdentifierProblem.ControlCharacter => Problem(
                    "A worker id must not contain control characters.",
                    WorkerErrorCode.InvalidCharacter),
                // The path segment is non-empty by routing, so Missing cannot arise.
                IdentifierProblem.Missing => Problem("A worker id is required.", WorkerErrorCode.InvalidRequest),
                var other => throw new InvalidOperationException($"Unhandled identifier problem {other}."),
            };
        }

        return string.Equals(rawWorkerId, rawWorkerId.Trim(), StringComparison.Ordinal)
            ? null
            : Problem(
                "A worker id must not carry leading or trailing whitespace; the id is the worker's identity and is compared exactly.",
                WorkerErrorCode.NonCanonicalWorkerId);
    }

    private static IResult Problem(string detail, WorkerErrorCode code) =>
        Results.Problem(
            title: "Worker request refused",
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest,
            extensions: new Dictionary<string, object?> { ["reason"] = code.ToString() });
}
