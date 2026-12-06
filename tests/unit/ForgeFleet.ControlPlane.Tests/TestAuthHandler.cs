using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Supplies a test principal without minting JWTs. The endpoint still derives the actor from an
/// authenticated identity rather than from the request body. The 401 path uses a separate factory
/// with <see cref="AnonymousAuthHandler"/> rather than a static switch here, because a static flag
/// is shared by every test class running in parallel.
/// </summary>
/// <remarks>
/// The subject comes from <see cref="TestAuthOptions"/>, set per factory rather than from a static,
/// so one test can authenticate as an id of a particular length without changing what a parallel test
/// sees.
/// </remarks>
public sealed class TestAuthHandler(
    IOptionsMonitor<TestAuthOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<TestAuthOptions>(options, logger, encoder)
{
    public const string SchemeName = "TestOperator";
    public const string Subject = "operator-42";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, Options.Subject) };

        // The capability claims the authorization policies read. Empty models a token minted before
        // capabilities were enforced, or one deliberately issued without one. SPEC §9.1, ADR-0031.
        foreach (var capability in Options.Capabilities)
        {
            claims.Add(new Claim("capabilities", capability));
        }

        // A project claim is the request to act in a project; the endpoint proves ownership against the
        // stored row. A null value models a token issued before projects existed. SPEC §9.1, ADR-0030.
        foreach (var project in Options.Projects)
        {
            claims.Add(new Claim("project", project));
        }

        var identity = new ClaimsIdentity(claims, SchemeName);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

/// <summary>The subject <see cref="TestAuthHandler"/> authenticates as, one per factory.</summary>
public sealed class TestAuthOptions : AuthenticationSchemeOptions
{
    public string Subject { get; set; } = TestAuthHandler.Subject;

    /// <summary>
    /// The <c>capabilities</c> the token carries. The default is every capability this build enforces,
    /// modelling an operator token minted for its own project; a test that needs a refusal passes a
    /// narrower set or none. SPEC §9.1, ADR-0031.
    /// </summary>
    public IReadOnlyList<string> Capabilities { get; set; } = Authorization.ControlPlaneCapabilities.All;

    /// <summary>
    /// The `project` claims the token carries. Empty models a token issued before projects existed; more
    /// than one models an ambiguous token a caller must not be able to act with. ADR-0030.
    /// </summary>
    public IReadOnlyList<string> Projects { get; set; } = [];
}
