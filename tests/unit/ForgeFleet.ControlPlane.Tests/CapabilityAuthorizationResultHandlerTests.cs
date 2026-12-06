using System.Text.Json.Nodes;
using ForgeFleet.ControlPlane.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The result handler that decorates a capability refusal. It is unit-tested rather than booted through the
/// host because the branch under test only exists outside Development, where no authentication scheme is
/// registered (ADR-0003); the test factory always supplies one, so an HTTP test could never reach it.
/// </summary>
public sealed class CapabilityAuthorizationResultHandlerTests
{
    /// <summary>A provider with no default challenge scheme, which is the production wiring of ADR-0003.</summary>
    private static readonly IAuthenticationSchemeProvider NoScheme =
        new AuthenticationSchemeProvider(Options.Create(new AuthenticationOptions()));

    private static async Task<(int StatusCode, JsonNode? Body)> ExerciseAsync(
        PolicyAuthorizationResult result,
        IAuthenticationSchemeProvider schemes)
    {
        // Results.Problem writes through IProblemDetailsService, which the real host registers and a bare
        // unit context must supply. The endpoint's own tests reach the same writer through HTTP.
        var services = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();

        var policy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
        var handler = new CapabilityAuthorizationResultHandler(schemes);

        await handler.HandleAsync(_ => Task.CompletedTask, context, policy, result);

        context.Response.Body.Position = 0;
        var body = await JsonNode.ParseAsync(context.Response.Body);
        return (context.Response.StatusCode, body);
    }

    [Fact]
    public async Task AChallenge_WithNoScheme_Is401_NotTheFrameworkThrow()
    {
        // Outside Development there is no scheme, so the framework's challenge throws and the request would
        // be a 500 — while SPEC §12.3 and ADR-0033 promise 401. Removing the explicit branch fails here.
        var (status, body) = await ExerciseAsync(PolicyAuthorizationResult.Challenge(), NoScheme);

        Assert.Equal(StatusCodes.Status401Unauthorized, status);
        Assert.Equal("Authentication required", body!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task ACapabilityRefusal_Is403_WithTheReasonAndCapability()
    {
        var requirement = new CapabilityRequirement(ControlPlaneCapabilities.Workers);
        var result = PolicyAuthorizationResult.Forbid(AuthorizationFailure.Failed([requirement]));

        var (status, body) = await ExerciseAsync(result, NoScheme);

        Assert.Equal(StatusCodes.Status403Forbidden, status);
        Assert.Equal("CapabilityRequired", body!["reason"]!.GetValue<string>());
        Assert.Equal(ControlPlaneCapabilities.Workers, body["capability"]!.GetValue<string>());
    }
}
