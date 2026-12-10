using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.ControlPlane.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The console sign-in contract end to end: a user row mints a signed token whose project and capabilities the API
/// reads, a wrong password is <c>401</c>, a refused body field is <c>400</c>, and the user is a row rather than
/// configuration, so it survives the host that created it. The host runs the real options validation, issuer, and
/// store against PostgreSQL. ADR-0003, ADR-0047.
/// </summary>
[Collection(ConsoleAuthCollection.Name)]
public sealed class LoginEndpointTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const string Username = "local-operator";
    private const string Password = "correct-horse-battery-staple";
    private const string ActorId = TestProjects.OwnerId;
    private const string Issuer = "dotnet-user-jwts-test";
    private const string Audience = "forgefleet-control-plane";
    private static readonly string SigningSecret = Convert.ToBase64String(
        Encoding.UTF8.GetBytes("a-development-signing-key-32-bytes"));

    private long _projectId;

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        await using var db = await fixture.CreateDbContextAsync();
        // A user's token names a project it owns, so the seeded project is the one the bootstrap user points at.
        // Its id is database-assigned, never chosen. ADR-0030.
        _projectId = await TestProjects.SeedAsync(db);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Dictionary<string, string?> Settings(
        bool enabled = true,
        IReadOnlyList<string>? capabilities = null,
        int? rateLimitPermitLimit = null,
        string? rateLimitWindow = null)
    {
        var granted = capabilities ?? ["steer", "tasks"];
        var settings = new Dictionary<string, string?>
        {
            ["ControlPlane:Auth:Enabled"] = enabled ? "true" : "false",
            ["ControlPlane:Auth:Lifetime"] = "01:00:00",
            ["ControlPlane:Auth:Audience"] = Audience,
            ["Authentication:Schemes:Bearer:ValidIssuer"] = Issuer,
            ["Authentication:Schemes:Bearer:ValidAudiences:0"] = Audience,
        };

        // A fresh database has no user, so the host is started with a bootstrap seed. The seed is written into
        // control_plane.users and every later sign-in reads that row. ADR-0047.
        if (enabled)
        {
            settings["ControlPlane:Auth:Bootstrap:Username"] = Username;
            settings["ControlPlane:Auth:Bootstrap:Password"] = Password;
            settings["ControlPlane:Auth:Bootstrap:ActorId"] = ActorId;
            settings["ControlPlane:Auth:Bootstrap:ProjectId"] = _projectId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            for (var index = 0; index < granted.Count; index++)
            {
                settings[$"ControlPlane:Auth:Bootstrap:Capabilities:{index}"] = granted[index];
            }

            if (rateLimitPermitLimit is { } limit)
            {
                settings["ControlPlane:Auth:RateLimitPermitLimit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            if (rateLimitWindow is { } window)
            {
                settings["ControlPlane:Auth:RateLimitWindow"] = window;
            }

            settings["Authentication:Schemes:Bearer:SigningKeys:0:Issuer"] = Issuer;
            settings["Authentication:Schemes:Bearer:SigningKeys:0:Value"] = SigningSecret;
        }

        return settings;
    }

    private ControlPlaneFactory Factory(
        bool enabled = true,
        string environment = "Development",
        IReadOnlyList<string>? capabilities = null,
        bool useRealJwtBearer = false,
        Audit.IAuthorizationAudit? authorizationAudit = null,
        int? rateLimitPermitLimit = null,
        string? rateLimitWindow = null) =>
        new(
            fixture.ConnectionString,
            extraSettings: Settings(enabled, capabilities, rateLimitPermitLimit, rateLimitWindow),
            scoping: ProjectScopingOptions.NoClaim,
            environment: environment,
            useRealJwtBearer: useRealJwtBearer,
            authorizationAudit: authorizationAudit);

    /// <summary>The JWT the login cookie carries, read from the response the way a browser would store it.</summary>
    private static string SessionToken(HttpResponseMessage response)
    {
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), static header =>
            header.StartsWith(OperatorCookieAuthentication.CookieName, StringComparison.Ordinal));

        // HttpOnly is the point: the cookie is not script-readable. SameSite=Lax is the cross-site defense, and Secure is
        // unconditional — safe on the http loopback because a browser waives the https requirement for 127.0.0.1.
        // ADR-0048.
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);

        var value = cookie[(cookie.IndexOf('=', StringComparison.Ordinal) + 1)..];
        return value[..value.IndexOf(';', StringComparison.Ordinal)];
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    [Fact]
    public async Task Login_issues_a_signed_token_carrying_the_users_project_and_capabilities()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        var response = await client.PostAsync(
            "/v1/auth/login",
            Json(new { username = Username, password = Password }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();

        // The token leaves in the HttpOnly cookie, never in the body: script cannot read it. ADR-0048.
        Assert.False(body!.ContainsKey("token"));
        var token = SessionToken(response);

        var jwt = new JsonWebToken(token);
        Assert.Equal(Issuer, jwt.Issuer);
        Assert.Equal(Audience, Assert.Single(jwt.Audiences));
        Assert.Equal(_projectId.ToString(System.Globalization.CultureInfo.InvariantCulture), jwt.GetPayloadValue<string>("project"));
        Assert.Equal(ActorId, jwt.Subject);
        Assert.Equal(
            ["steer", "tasks"],
            jwt.Claims.Where(claim => claim.Type == "capabilities").Select(claim => claim.Value).ToArray());

        var validation = await new JsonWebTokenHandler().ValidateTokenAsync(
            token,
            new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Convert.FromBase64String(SigningSecret)),
                ValidateIssuer = true,
                ValidIssuer = Issuer,
                ValidateAudience = true,
                ValidAudience = Audience,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero,
            });
        Assert.True(validation.IsValid, validation.Exception?.Message);
    }

    [Fact]
    public async Task A_user_created_after_startup_signs_in_without_a_restart()
    {
        // The user is a row, not configuration: a row written by the `users` command is what the next sign-in reads,
        // so a host that started before the user existed can still authenticate it. AGENTS rule 4, ADR-0047.
        var project = await SeedProjectAsync();
        var store = await TestUsers.CreateStoreAsync(fixture);
        await store.CreateAsync(
            new NewUser
            {
                Username = "later-user",
                Password = "later-test-password",
                ActorId = "later-actor",
                ProjectId = project,
                Capabilities = ["steer"],
                CreatedAt = DateTimeOffset.UtcNow,
            },
            CancellationToken.None);

        using var factory = Factory();
        using var client = factory.CreateClient();

        var response = await client.PostAsync(
            "/v1/auth/login",
            Json(new { username = "later-user", password = "later-test-password" }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var jwt = new JsonWebToken(SessionToken(response));
        Assert.Equal("later-actor", jwt.Subject);
        Assert.Equal(project.ToString(System.Globalization.CultureInfo.InvariantCulture), jwt.GetPayloadValue<string>("project"));
    }

    [Fact]
    public async Task The_minted_token_is_authenticated_by_the_real_bearer_pipeline_and_still_refused_without_a_capability()
    {
        // The user deliberately lacks `tasks`, so the call must reach authorization and answer 403. A 401 here means
        // the token did not survive the real JwtBearer handler, which is the wiring this test keeps honest.
        var audit = new RecordingAuthorizationAudit();
        using var factory = Factory(
            capabilities: ["steer"],
            useRealJwtBearer: true,
            authorizationAudit: audit);
        using var client = factory.CreateClient();

        var loginResponse = await client.PostAsync(
            "/v1/auth/login",
            Json(new { username = Username, password = Password }));
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);

        // The test client does not persist cookies, so the browser's behaviour is reproduced explicitly: the next
        // request carries only the session cookie, with no Authorization header at all. ADR-0048.
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/projects/{_projectId}/tasks")
        {
            Content = Json(new
            {
                instruction = "Add a health endpoint",
                repositoryUrl = "https://example.test/repo",
                branch = "main",
            }),
        };
        request.Headers.Add("Cookie", $"{OperatorCookieAuthentication.CookieName}={SessionToken(loginResponse)}");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("CapabilityRequired", problem!["reason"]!.GetValue<string>());
        Assert.Equal("tasks", problem["capability"]!.GetValue<string>());
        Assert.Equal("tasks", Assert.Single(audit.Refusals).Capability);
    }

    [Fact]
    public async Task The_session_cookie_authenticates_me_and_logout_clears_it()
    {
        // The console restores a reload from GET /v1/auth/me using the cookie alone, and signs out by clearing the
        // same cookie. Both are the browser's flow with no token in script. ADR-0048.
        using var factory = Factory(useRealJwtBearer: true);
        using var client = factory.CreateClient();

        var login = await client.PostAsync("/v1/auth/login", Json(new { username = Username, password = Password }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var token = SessionToken(login);

        using var me = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/me");
        me.Headers.Add("Cookie", $"{OperatorCookieAuthentication.CookieName}={token}");
        var meResponse = await client.SendAsync(me);

        Assert.Equal(HttpStatusCode.OK, meResponse.StatusCode);
        var session = await meResponse.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(ActorId, session!["actorId"]!.GetValue<string>());
        Assert.Equal(_projectId, session["projectId"]!.GetValue<long>());
        Assert.False(session.ContainsKey("token"));

        var logout = await client.PostAsync("/v1/auth/logout", null);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        var cleared = Assert.Single(logout.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith($"{OperatorCookieAuthentication.CookieName}=", cleared, StringComparison.Ordinal);
        // An empty value with a past expiry is how a cookie is deleted.
        Assert.Contains("expires=", cleared, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Repeated_wrong_passwords_are_rate_limited_before_the_next_is_checked()
    {
        // Ten sign-ins a minute per client address, then 429. The limiter is the primary defense against online
        // guessing; the per-account lockout below is the second. ADR-0047.
        using var factory = Factory();
        using var client = factory.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var response = await client.PostAsync(
                "/v1/auth/login",
                Json(new { username = Username, password = "wrong-test-password" }));
            statuses.Add(response.StatusCode);
        }

        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        Assert.Equal(HttpStatusCode.Unauthorized, statuses[0]);
    }

    [Fact]
    public async Task The_limiter_refuses_the_attempt_that_would_have_locked_the_account()
    {
        // The lockout threshold is the permit limit plus six, so inside one window the limiter always refuses before the
        // lock can be reached: the lock is the slow-guess control, and the limiter is what keeps a burst from turning it
        // into a denial of service. This asserts that invariant over HTTP. The lock itself, which needs failures across
        // windows to reach, is asserted against the store in UserStoreTests. ADR-0047.
        const int permitLimit = 5;
        using var factory = Factory(rateLimitPermitLimit: permitLimit);
        using var client = factory.CreateClient();

        var statuses = new List<HttpStatusCode>();
        for (var attempt = 0; attempt < permitLimit + 6; attempt++)
        {
            var response = await client.PostAsync(
                "/v1/auth/login",
                Json(new { username = Username, password = "wrong-test-password" }));
            statuses.Add(response.StatusCode);
        }

        // The first permits are the ordinary 401, and the attempt after the budget is refused rather than counted
        // toward the lock.
        Assert.All(statuses.Take(permitLimit), status => Assert.Equal(HttpStatusCode.Unauthorized, status));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[permitLimit]);
    }

    [Fact]
    public async Task Me_answers_401_without_a_session_cookie()
    {
        using var factory = Factory(useRealJwtBearer: true);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/v1/auth/me");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public void A_bootstrap_user_with_an_unknown_capability_is_refused_at_startup()
    {
        using var factory = Factory(capabilities: ["admin"]);

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("capabilities this build enforces", exception.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("wrong-test-password", Password)]
    [InlineData(Username, "wrong-test-password")]
    [InlineData("unknown-operator", Password)]
    public async Task Login_refuses_any_mismatched_credential_with_401(string username, string password)
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        var response = await client.PostAsync(
            "/v1/auth/login",
            Json(new { username, password }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("InvalidCredentials", problem!["reason"]!.GetValue<string>());
        Assert.False(problem.ContainsKey("token"));
    }

    [Fact]
    public async Task Login_refuses_an_unknown_body_field_with_400()
    {
        using var factory = Factory();
        using var client = factory.CreateClient();

        var response = await client.PostAsync(
            "/v1/auth/login",
            Json(new { username = Username, password = Password, project = _projectId }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("UnsupportedField", problem!["reason"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false, "Development")]
    [InlineData(true, "Production")]
    public async Task Login_says_it_is_unavailable_instead_of_accepting_anyone(
        bool enabled,
        string environment)
    {
        using var factory = Factory(enabled, environment);
        using var client = factory.CreateClient();

        var response = await client.PostAsync(
            "/v1/auth/login",
            Json(new { username = Username, password = Password }));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("LoginDisabled", problem!["reason"]!.GetValue<string>());
    }

    private async Task<long> SeedProjectAsync()
    {
        await using var db = await fixture.CreateDbContextAsync();
        return await TestProjects.SeedAsync(db);
    }
}
