using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Audit;
using ForgeFleet.ControlPlane.Audit;
using ForgeFleet.ControlPlane.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The result handler that renders a capability refusal and the no-scheme challenge. It is unit-tested
/// because it must be driven with an exact <see cref="PolicyAuthorizationResult"/> and a scheme provider
/// that has no default challenge scheme — the branch a host reaches only in an environment with no
/// authentication registered (ADR-0003). The same branch is also reached end to end by
/// <c>WorkerListEndpointTests.List_AnonymousOutsideDevelopment_Is401_NotA500_BecauseNoSchemeIsRegistered</c>,
/// which boots the host in Production; these tests pin the handler's two outcomes directly.
/// </summary>
public sealed class CapabilityAuthorizationResultHandlerTests
{
    /// <summary>A provider with no default challenge scheme, which is the production wiring of ADR-0003.</summary>
    private static readonly IAuthenticationSchemeProvider NoScheme =
        new AuthenticationSchemeProvider(Options.Create(new AuthenticationOptions()));

    private static async Task<(int StatusCode, JsonNode? Body, RecordingAuthorizationAudit Audit)> ExerciseAsync(
        PolicyAuthorizationResult result,
        IAuthenticationSchemeProvider schemes)
    {
        // Results.Problem writes through IProblemDetailsService and logs through ILoggerFactory; a host
        // supplies both, and a bare unit context must as well. The endpoint's tests reach the same writer
        // over HTTP.
        var audit = new RecordingAuthorizationAudit();
        var services = new ServiceCollection()
            .AddLogging()
            .AddProblemDetails()
            .AddScoped<IAuthorizationAudit>(_ => audit)
            .BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = services.CreateScope().ServiceProvider };
        context.Response.Body = new MemoryStream();

        var policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
        var handler = new CapabilityAuthorizationResultHandler(schemes);

        await handler.HandleAsync(_ => Task.CompletedTask, context, policy, result);

        context.Response.Body.Position = 0;
        var body = await JsonNode.ParseAsync(context.Response.Body);
        return (context.Response.StatusCode, body, audit);
    }

    [Fact]
    public async Task AChallenge_WithNoScheme_Is401_NotTheFrameworkThrow()
    {
        // Outside Development there is no scheme, so the framework's challenge throws and the request would
        // be a 500 — while SPEC §12.3 and ADR-0033 promise 401. Removing the explicit branch fails here.
        var (status, body, audit) = await ExerciseAsync(PolicyAuthorizationResult.Challenge(), NoScheme);

        // A challenge is not an authorization decision, so it writes no audit row. LC-08.
        Assert.Empty(audit.Refusals);

        Assert.Equal(StatusCodes.Status401Unauthorized, status);
        Assert.Equal("Authentication required", body!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task ACapabilityRefusal_Is403_WithTheReasonAndCapability()
    {
        var requirement = new CapabilityRequirement(ControlPlaneCapabilities.Workers);
        var result = PolicyAuthorizationResult.Forbid(AuthorizationFailure.Failed([requirement]));

        var (status, body, audit) = await ExerciseAsync(result, NoScheme);

        Assert.Equal(StatusCodes.Status403Forbidden, status);
        Assert.Equal("CapabilityRequired", body!["reason"]!.GetValue<string>());
        Assert.Equal(ControlPlaneCapabilities.Workers, body["capability"]!.GetValue<string>());

        // The refusal is recorded once, in its own commit, because the handler it refused never runs. The
        // reason names the capability so a query filters on it without a second field. LC-08.
        var refusal = Assert.Single(audit.Refusals);
        Assert.Equal(ControlPlaneCapabilities.Workers, refusal.Capability);
        Assert.Equal(AuditDecisionReason.WorkersCapabilityRequired, refusal.Reason);
        Assert.Equal(AuditTarget.None, refusal.Target);
    }
}
