using System.Threading.RateLimiting;
using ForgeFleet.ControlPlane.Auth;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace ForgeFleet.ControlPlane;

/// <summary>
/// The console sign-in's registration: the Identity user store and its policy, the options validation, and the
/// per-address rate limiter on <c>POST /v1/auth/login</c>. It is one extension because these settings are one decision —
/// how a caller proves who it is — and keeping them together is what lets <c>Program.cs</c> stay a list of the host's
/// parts. ADR-0003, ADR-0047, ADR-0048.
/// </summary>
internal static class ConsoleSignInRegistration
{
    public static WebApplicationBuilder AddConsoleSignIn(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // The console signs in with a project-scoped token minted for a user in control_plane.users. The signing key is
        // the Development key dotnet user-jwts owns, so the bearer pipeline validates what this endpoint issues.
        // Disabled by default, and the production issuer remains deferred rather than falling back to accept-all.
        // ADR-0003, ADR-0047.
        builder.Services
            .AddOptions<LoginOptions>()
            .Bind(builder.Configuration.GetSection(LoginOptions.SectionName))
            .Validate(
                options => !options.Enabled
                    || (options.Lifetime > TimeSpan.Zero && !string.IsNullOrWhiteSpace(options.Audience)),
                "ControlPlane:Auth needs a positive Lifetime and a non-blank Audience when enabled.")
            .Validate(
                options => options.RateLimitPermitLimit > 0 && options.RateLimitWindow > TimeSpan.Zero,
                "ControlPlane:Auth needs a positive RateLimitPermitLimit and RateLimitWindow, or sign-in is either unlimited or always refused.")
            .Validate(
                options => !options.Enabled || DevelopmentSigningKey.TryRead(builder.Configuration, out _),
                "ControlPlane:Auth:Enabled needs exactly one Development signing key under Authentication:Schemes:Bearer:SigningKeys. Run 'dotnet user-jwts key --reset --force', or mint a local token once, from the Control Plane project. ADR-0003.")
            .ValidateOnStart();

        // The one user a fresh database may be seeded with, so someone can sign in before any user exists. It is written
        // into users once; every later user is created by the `users` command. ADR-0047.
        builder.Services
            .AddOptions<LoginBootstrapOptions>()
            .Bind(builder.Configuration.GetSection(LoginBootstrapOptions.SectionName))
            .Validate(
                options => string.IsNullOrWhiteSpace(options.Username)
                    // The actor defaults to the username, which is what UserSeeding does; validating the raw null would
                    // reject a seed the seeder would happily create. ADR-0047.
                    || UserRules.ProblemWith(
                        options.Username,
                        options.Password,
                        string.IsNullOrWhiteSpace(options.ActorId) ? options.Username : options.ActorId,
                        options.ProjectId,
                        options.Capabilities is { Count: > 0 } capabilities ? capabilities : UserRules.DefaultCapabilities) is null,
                "ControlPlane:Auth:Bootstrap needs a password, an actorId (or a username to default from), a positive projectId, and capabilities this build enforces.")
            .ValidateOnStart();

        builder.Services.AddSingleton<IAccessTokenIssuer, DevelopmentAccessTokenIssuer>();

        // A user is a row, not configuration: created and deleted at runtime, shared by every instance. ASP.NET Core
        // Identity owns the password hash and the unique username; UserStore is a thin wrapper over UserManager.
        // AGENTS rule 4, ADR-0047. AddIdentityCore adds no cookie scheme, so bearer authentication is unaffected.
        builder.Services
            .AddIdentityCore<User>()
            .AddEntityFrameworkStores<ControlPlaneDbContext>();
        builder.Services.AddScoped<IUserStore, UserStore>();

        // Identity's password policy is a length floor, not a character-class rule: a generated password's strength is
        // its length, and a class rule would only reject a strong generated value. Lockout is the second line behind the
        // limiter: after the threshold below the account stops accepting any password for fifteen minutes, which is
        // what stops a slow guess against one account. ADR-0047.
        // A delegate reads the limiter's budget, so the lockout threshold can be derived from it rather than hardcoded
        // above it: raising the permit limit must not put the lock back inside one window.
        builder.Services.AddOptions<IdentityOptions>()
            .Configure<IOptions<LoginOptions>>((options, login) =>
        {
            options.Password.RequiredLength = 12;
            options.Password.RequireDigit = false;
            options.Password.RequireLowercase = false;
            options.Password.RequireUppercase = false;
            options.Password.RequireNonAlphanumeric = false;

            // The threshold is the limiter's budget plus a margin, so the limiter refuses the attempts that would reach
            // the lock before the lock can be reached in one window. The residual is deliberate: a caller who waits for
            // the next window can still lock an operator for fifteen minutes, which is the cost of having a lock at all.
            // The generated 64-hex password makes guessing infeasible, so the lock is defence in depth, not the primary
            // control. ADR-0047.
            options.Lockout.AllowedForNewUsers = true;
            // The sum is bounded, not plain: a configured permit limit near int.MaxValue would otherwise wrap negative
            // and the first failure would satisfy the comparison, locking every account on its first mistake.
            options.Lockout.MaxFailedAccessAttempts = Math.Min(
                login.Value.RateLimitPermitLimit + 6,
                int.MaxValue / 2);
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        });

        // A fixed-window limiter per client address on the sign-in endpoint: the primary defense against online
        // guessing, because lockout alone lets a caller deny service to a known username by failing on purpose.
        // Partitioned by address so one attacker cannot exhaust another caller's budget. The queue is zero: a refused
        // request is 429 now, not queued behind a window that may never free.
        //
        // The partition is the client address. Behind a proxy that would be the proxy's address for every caller, so a
        // deployment behind one must enable forwarded headers; the loopback stack is unaffected. ADR-0047.
        // The budget is read from the same options bag the endpoint validates, so an install that needs a different
        // number changes a setting rather than the host.
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy<string>(LoginRateLimiter.PolicyName, context =>
            {
                var login = context.RequestServices.GetRequiredService<IOptions<LoginOptions>>().Value;
                return RateLimitPartition.GetFixedWindowLimiter(
                    LoginRateLimiter.PartitionKey(context, login),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = login.RateLimitPermitLimit,
                        Window = login.RateLimitWindow,
                        QueueLimit = 0,
                    });
            });
        });

        return builder;
    }
}
