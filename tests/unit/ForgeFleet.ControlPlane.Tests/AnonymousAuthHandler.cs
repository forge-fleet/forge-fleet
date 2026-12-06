using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Supplies no principal at all, so the authorization pipeline's challenge is exercised without a shared,
/// static switch that another test class running in parallel could flip. The 401 a protected endpoint
/// answers comes from that challenge, not from the endpoint's handler. SPEC §9.1, ADR-0003.
/// </summary>
public sealed class AnonymousAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AnonymousOperator";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
        Task.FromResult(AuthenticateResult.NoResult());
}
