using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ForgeFleet.Contracts.Llm;
using Microsoft.Extensions.Options;

namespace ForgeFleet.LlmGateway;

/// <summary>
/// The Gateway's operator surface: mint a token, revoke a token, and read back what a
/// request was charged. All of it is behind the operator credential, never the attempt token.
/// SPEC LLM-01, LLM-04, LLM-05.
/// </summary>
public static class GatewayEndpoints
{
    /// <summary>
    /// The title every operator-only endpoint returns when the caller did not present the operator
    /// credential. One constant so the four refusals cannot drift apart, and so the value a test
    /// asserts is written once. SPEC §17 SEC-06.
    /// </summary>
    private const string OperatorCredentialRequired = "Operator credential required";

    public static IEndpointRouteBuilder MapGatewayEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v1/attempt-grants", MintAsync);
        endpoints.MapDelete("/v1/attempt-grants/{attemptId}", RevokeAsync);
        endpoints.MapPut("/v1/attempt-grants/{attemptId}/budget", ExtendBudgetAsync);
        endpoints.MapGet("/v1/usage/{attemptId}", GetUsageAsync);
        endpoints.MapPost("/v1/chat/completions", CompleteAsync);
        return endpoints;
    }

    /// <summary>
    /// Minting needs the operator credential. Its absence disables the endpoint rather than
    /// opening it, so an not configured Gateway fails closed. SPEC §17 SEC-06.
    /// </summary>
    private static async Task<IResult> MintAsync(
        MintGrantRequest? request,
        HttpRequest http,
        IOptions<GatewayOptions> options,
        GrantService service,
        CancellationToken cancellationToken)
    {
        if (!OperatorAuthorized(http, options.Value.OperatorToken))
        {
            return Results.Problem(
                title: OperatorCredentialRequired,
                detail: "Minting an attempt token needs the Gateway operator credential.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (request is null)
        {
            return Results.BadRequest(new { error = "An attempt grant body is required." });
        }

        try
        {
            return Results.Ok(await service.MintAsync(request, cancellationToken).ConfigureAwait(false));
        }
        catch (ArgumentException ex)
        {
            // The message names policy, never a credential.
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> ExtendBudgetAsync(
        string attemptId,
        ExtendBudgetRequest? request,
        HttpRequest http,
        IOptions<GatewayOptions> options,
        GrantService service,
        CancellationToken cancellationToken)
    {
        if (!OperatorAuthorized(http, options.Value.OperatorToken))
        {
            return Results.Problem(
                title: OperatorCredentialRequired,
                detail: "Changing attempt budget needs the Gateway operator credential.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (request is null
            || request.InputTokenLimit < 1
            || request.OutputTokenLimit < 1
            || request.RequestLimit < 1
            || request.MaxConcurrentRequests < 1)
        {
            return Results.BadRequest(new { error = "Positive inputTokenLimit, outputTokenLimit, requestLimit, and maxConcurrentRequests are required." });
        }

        try
        {
            var enforced = await service.ExtendBudgetAsync(
                attemptId,
                request.InputTokenLimit,
                request.OutputTokenLimit,
                request.RequestLimit,
                request.MaxConcurrentRequests,
                cancellationToken);
            return enforced is null
                ? Results.Conflict(new { error = "The requested ceiling is below consumed usage or outstanding reservations." })
                : Results.Ok(new
                {
                    inputTokenLimit = enforced.InputTokenLimit,
                    outputTokenLimit = enforced.OutputTokenLimit,
                    requestLimit = enforced.RequestLimit,
                    maxConcurrentRequests = enforced.MaxConcurrentRequests,
                });
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }

    private static async Task<IResult> RevokeAsync(
        string attemptId,
        string? scope,
        HttpRequest http,
        IOptions<GatewayOptions> options,
        GrantService service,
        CancellationToken cancellationToken)
    {
        if (!OperatorAuthorized(http, options.Value.OperatorToken))
        {
            return Results.Problem(
                title: OperatorCredentialRequired,
                detail: "Revoking an attempt token needs the Gateway operator credential.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        // A named scope withdraws only that credential — the transition to finalizing passes
        // Ordinary to end ordinary access while the finalization token stays usable. Omitting it
        // withdraws every credential for the attempt. An unknown scope is refused rather than
        // silently treated as "all", because quietly widening a revoke is a security change of the
        // wrong kind. SPEC §15.2, LLM-04, §16.3, ADR-0018.
        GrantScope? parsed = null;
        if (!string.IsNullOrEmpty(scope))
        {
            if (!Enum.TryParse<GrantScope>(scope, ignoreCase: true, out var requested)
                || !Enum.IsDefined(requested))
            {
                return Results.BadRequest(new { error = $"Unknown scope '{scope}'." });
            }

            parsed = requested;
        }

        var outcome = await service.RevokeAsync(attemptId, parsed, cancellationToken).ConfigureAwait(false);
        // An attempt the Gateway has never seen is a hard not-found. An attempt it knows with nothing
        // live left is the desired end state, so it is 200 with the count rather than an error: a Kill
        // during the window in which Finalizing has revoked the ordinary scope but not yet minted the
        // finalization credential must not be refused for having nothing to withdraw. SPEC §16.2,
        // §9.1, ADR-0026.
        return outcome.AttemptFound
            ? Results.Ok(new { revoked = outcome.RevokedCount })
            : Results.NotFound(new { error = $"No grant for attempt '{attemptId}'." });
    }

    /// <summary>Metered records for an attempt, without prompt or response bodies. SPEC LLM-05.</summary>
    private static async Task<IResult> GetUsageAsync(
        string attemptId,
        HttpRequest http,
        IOptions<GatewayOptions> options,
        IUsageRecorder usage,
        CancellationToken cancellationToken)
    {
        if (!OperatorAuthorized(http, options.Value.OperatorToken))
        {
            return Results.Problem(
                title: OperatorCredentialRequired,
                detail: "Reading usage needs the Gateway operator credential.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var records = await usage.ReadAsync(attemptId, cancellationToken).ConfigureAwait(false);
        return Results.Ok(records);
    }

    /// <summary>
    /// The OpenAI-compatible wire surface Copilot BYOK points at. Authentication is the attempt
    /// token; the upstream key never leaves <see cref="HttpProviderClient"/>. Whether the answer is
    /// JSON or an event stream is decided by the Gateway, after admission, so a refusal is always
    /// the same JSON error on both paths. SPEC LLM-01, LLM-04.
    /// </summary>
    private static async Task<IResult> CompleteAsync(
        HttpContext context,
        GatewayService service,
        CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);

        var authorization = context.Request.Headers.Authorization.ToString();
        var sink = new HttpEventStreamSink(context);
        var outcome = await service
            .HandleAsync(authorization, body, sink, cancellationToken)
            .ConfigureAwait(false);

        // The Gateway already wrote the stream, including its headers. Writing a second body here
        // would corrupt a committed response.
        if (sink.Started)
        {
            return Results.Empty;
        }

        if (outcome.RequestId is { } requestId)
        {
            context.Response.Headers["X-ForgeFleet-Request-Id"] = requestId;
        }

        // Budget the caller still has is safe to report and lets an agent slow down before it is
        // refused. Nothing here identifies the provider or its credential. SPEC LLM-03.
        if (outcome.RemainingInputTokens is { } remainingInput)
        {
            context.Response.Headers["X-ForgeFleet-Remaining-Input-Tokens"] =
                remainingInput.ToString(CultureInfo.InvariantCulture);
        }

        if (outcome.RemainingOutputTokens is { } remainingOutput)
        {
            context.Response.Headers["X-ForgeFleet-Remaining-Output-Tokens"] =
                remainingOutput.ToString(CultureInfo.InvariantCulture);
        }

        if (outcome.StatusCode is >= 200 and < 300)
        {
            return Results.Content(outcome.Body, "application/json", Encoding.UTF8, outcome.StatusCode);
        }

        // Error shape follows the OpenAI convention so a BYOK client surfaces it consistently.
        return Results.Json(
            new
            {
                error = new
                {
                    message = outcome.Body,
                    type = "forgefleet_gateway",
                    code = outcome.Denial.ToString(),
                    requestId = outcome.RequestId,
                },
            },
            statusCode: outcome.StatusCode);
    }

    /// <summary>
    /// Constant-time comparison so a wrong operator credential cannot be discovered by
    /// timing. An empty configured credential authorizes nobody. SPEC §17 SEC-06.
    /// </summary>
    private static bool OperatorAuthorized(HttpRequest http, string? expected)
    {
        if (string.IsNullOrEmpty(expected)
            || !AttemptToken.TryReadBearer(http.Headers.Authorization.ToString(), out var presented)
            || presented is null)
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var presentedBytes = Encoding.UTF8.GetBytes(presented);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, presentedBytes);
    }
}
