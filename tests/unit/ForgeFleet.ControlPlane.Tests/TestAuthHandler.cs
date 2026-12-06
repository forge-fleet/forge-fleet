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

        // A project claim is the request to act in a project; the endpoint proves ownership against the
        // stored row. A null value models a token issued before projects existed. SPEC §9.1, ADR-0030.
        if (Options.Project is not null)
        {
            claims.Add(new Claim("project", Options.Project));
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

    /// <summary>The project the token names, or <see langword="null"/> for a token with no claim.</summary>
    public string? Project { get; set; }
}
