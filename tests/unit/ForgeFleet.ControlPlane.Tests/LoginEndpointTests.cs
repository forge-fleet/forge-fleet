using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeFleet.ControlPlane.Auth;
using ForgeFleet.ControlPlane.Persistence;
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
public sealed class LoginEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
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
        IReadOnlyList<string>? capabilities = null)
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
        Audit.IAuthorizationAudit? authorizationAudit = null) =>
        new(
            fixture.ConnectionString,
            extraSettings: Settings(enabled, capabilities),
            scoping: ProjectScopingOptions.NoClaim,
            environment: environment,
            useRealJwtBearer: useRealJwtBearer,
            authorizationAudit: authorizationAudit);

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
        var token = body!["token"]!.GetValue<string>();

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
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        var jwt = new JsonWebToken(body!["token"]!.GetValue<string>());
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
        var login = await loginResponse.Content.ReadFromJsonAsync<JsonObject>();
        var token = login!["token"]!.GetValue<string>();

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
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("CapabilityRequired", problem!["reason"]!.GetValue<string>());
        Assert.Equal("tasks", problem["capability"]!.GetValue<string>());
        Assert.Equal("tasks", Assert.Single(audit.Refusals).Capability);
    }

    [Fact]
    public void A_bootstrap_user_with_an_unknown_capability_is_refused_at_startup()
    {
        using var factory = Factory(capabilities: ["tsks"]);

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
