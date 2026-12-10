using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The console sign-in contract end to end: configured credentials mint a signed token whose project and
/// capabilities the API will read, a wrong credential is <c>401</c>, and a refused body field is <c>400</c>.
/// The host runs the real options validation and issuer; only the connection string is unused, because
/// login issues identity and leaves project ownership to the scoped endpoints (ADR-0030). ADR-0003.
/// </summary>
public sealed class LoginEndpointTests
{
    private const string Username = "local-operator";
    private const string Password = "correct horse battery staple";
    private const string ActorId = "operator-7";
    private const long ProjectId = 12;
    private const string Issuer = "dotnet-user-jwts-test";
    private const string Audience = "forgefleet-control-plane";
    private static readonly string SigningSecret = Convert.ToBase64String(
        Encoding.UTF8.GetBytes("a-development-signing-key-32-bytes"));

    private static Dictionary<string, string?> Settings(
        bool enabled = true,
        IReadOnlyList<string>? capabilities = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ControlPlane:Auth:Enabled"] = enabled ? "true" : "false",
            ["ControlPlane:Auth:Lifetime"] = "01:00:00",
            ["ControlPlane:Auth:Audience"] = Audience,
            ["ControlPlane:Auth:Credentials:0:Username"] = Username,
            ["ControlPlane:Auth:Credentials:0:Password"] = Password,
            ["ControlPlane:Auth:Credentials:0:ActorId"] = ActorId,
            ["ControlPlane:Auth:Credentials:0:ProjectId"] = ProjectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Authentication:Schemes:Bearer:ValidIssuer"] = Issuer,
            ["Authentication:Schemes:Bearer:ValidAudiences:0"] = Audience,
        };

        var granted = capabilities ?? ["steer", "tasks"];
        for (var index = 0; index < granted.Count; index++)
        {
            settings[$"ControlPlane:Auth:Credentials:0:Capabilities:{index}"] = granted[index];
        }

        // A disabled install has no issuer configuration at all. The endpoint must answer 503 without
        // constructing a signer that would throw over the missing key.
        if (enabled)
        {
            settings["Authentication:Schemes:Bearer:SigningKeys:0:Issuer"] = Issuer;
            settings["Authentication:Schemes:Bearer:SigningKeys:0:Value"] = SigningSecret;
        }

        return settings;
    }

    private static ControlPlaneFactory Factory(
        bool enabled = true,
        string environment = "Development",
        IReadOnlyList<string>? capabilities = null,
        bool useRealJwtBearer = false,
        Audit.IAuthorizationAudit? authorizationAudit = null) =>
        new(
            "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused",
            extraSettings: Settings(enabled, capabilities),
            scoping: ProjectScopingOptions.NoClaim,
            environment: environment,
            useRealJwtBearer: useRealJwtBearer,
            authorizationAudit: authorizationAudit);

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    [Fact]
    public async Task Login_issues_a_signed_token_carrying_the_configured_project_and_capabilities()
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
        Assert.Equal(ProjectId.ToString(System.Globalization.CultureInfo.InvariantCulture), jwt.GetPayloadValue<string>("project"));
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
    public async Task The_minted_token_is_authenticated_by_the_real_bearer_pipeline_and_still_refused_without_a_capability()
    {
        // The credential deliberately lacks `tasks`, so the call must reach authorization and answer 403. A 401
        // here means the token did not survive the real JwtBearer handler, which is the wiring this test keeps
        // honest. The policy refuses before the handler; a recorder stands in for the refusal's audit write, so
        // this test needs no database.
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
            $"/v1/projects/{ProjectId}/tasks")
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
    public void A_credential_with_an_unknown_capability_is_refused_at_startup()
    {
        using var factory = Factory(capabilities: ["tsks"]);

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "capabilities this build enforces",
            exception.ToString(),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("wrong-password", Password)]
    [InlineData(Username, "wrong-password")]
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
            Json(new { username = Username, password = Password, project = ProjectId }));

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
}
