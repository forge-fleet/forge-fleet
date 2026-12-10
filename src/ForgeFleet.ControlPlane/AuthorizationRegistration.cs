using ForgeFleet.ControlPlane.Auth;
using ForgeFleet.ControlPlane.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;

namespace ForgeFleet.ControlPlane;

/// <summary>
/// The Control Plane's authentication and authorization wiring: which scheme a request is authenticated with, and the
/// named policies every endpoint requires. It is one extension because the two cannot be reasoned about apart — a
/// capability is a claim the scheme produced and a policy the pipeline enforces — and because the Development/other
/// branch is a decision about the host, not a step in a list. SPEC §9.1, ADR-0003, ADR-0031, ADR-0048.
/// </summary>
internal static class AuthorizationRegistration
{
    public static WebApplicationBuilder AddControlPlaneAuthorization(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // Development uses locally issued JWTs so command identity still comes from a signed token. The console receives one
        // as an HttpOnly cookie rather than a body field, so script cannot read it; the bearer handler validates it either way.
        // Other environments stay fail-closed until a trusted production issuer is configured. SPEC §9.1, ADR-0048.
        if (builder.Environment.IsDevelopment())
        {
            builder.Services
                .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options => options.UseOperatorCookieSession());
        }
        else
        {
            builder.Services.AddAuthentication();
        }

        // Capabilities are named policies, so a missing one is refused by the authorization pipeline with 403
        // and an endpoint never keeps its own capability `if` that the next endpoint has to remember. SPEC §9.1, ADR-0031.
        builder.Services.AddAuthorization(options =>
        {
            foreach (var capability in ControlPlaneCapabilities.All)
            {
                options.AddPolicy(capability, policy =>
                    policy.RequireAuthenticatedUser().AddRequirements(new CapabilityRequirement(capability)));
            }
        });
        builder.Services.AddSingleton<IAuthorizationHandler, CapabilityAuthorizationHandler>();

        // A capability refusal keeps its name in the body: the framework's default 403 has none, and a client
        // branches on `reason`/`capability` rather than on prose. The decision stays the pipeline's; this only
        // decorates a failed CapabilityRequirement. SPEC §9.1, ADR-0031, ADR-0033.
        builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, CapabilityAuthorizationResultHandler>();
        builder.Services.AddSingleton<ICommandCapabilityPolicy, CommandCapabilityPolicy>();

        return builder;
    }
}
