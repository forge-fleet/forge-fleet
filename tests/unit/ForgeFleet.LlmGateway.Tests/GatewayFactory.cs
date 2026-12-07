using System.Text.Json;
using ForgeFleet.Contracts.Llm;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace ForgeFleet.LlmGateway.Tests;

/// <summary>
/// Boots the real Gateway pipeline: the production endpoint wiring, the real grant and budget
/// services, the real PostgreSQL store, and the real HTTP client around a fake provider. Only the
/// provider transport and the clock are substituted — there is no in-process store to substitute,
/// because the Gateway does not have one.
/// </summary>
public sealed class GatewayFactory(PostgresGrantFixture fixture, string? operatorToken = null) : WebApplicationFactory<Program>
{
    private readonly string? _operatorToken = operatorToken;

    public PostgresGrantFixture Fixture { get; } = fixture;

    public const string OperatorToken = "operator-test-token";

    public const string ProviderApiKey = "sk-test-provider-key-never-leak";

    public FakeProviderClient Provider { get; } = new();

    /// <summary>
    /// Everything the host logged during a test. Wired through the real logging pipeline so a
    /// message written by any component is captured, not only one the test remembered to look at.
    /// </summary>
    public CapturingLoggerProvider Logs { get; } = new();

    public ManualTimeProvider Clock { get; } =
        new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");

        // UseSetting, not ConfigureAppConfiguration: the app's own appsettings.Development.json
        // carries a real connection string, and a later source would win over the in-memory one.
        // The test must talk to its own container, never to whatever the developer has running.
        builder.UseSetting("ConnectionStrings:LlmGateway", Fixture.ConnectionString);
        builder.UseSetting("LlmGateway:MigrateOnStartup", "false");

        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:LlmGateway"] = Fixture.ConnectionString,
                ["LlmGateway:MigrateOnStartup"] = "false",
                ["LlmGateway:OperatorToken"] = _operatorToken ?? OperatorToken,
                ["LlmGateway:AllowedModels:0"] = "deepseek-v4.1-flash:cloud",
                ["LlmGateway:AllowedModels:1"] = "other-model",
                ["LlmGateway:AttemptTtlMinutes"] = "60",
                ["LlmGateway:RequestsPerAttempt"] = "5",
                ["LlmGateway:MaxConcurrentRequestsPerAttempt"] = "1",
                ["LlmGateway:Provider:BaseUrl"] = "https://provider.invalid/v1",
                ["LlmGateway:Provider:ApiKey"] = ProviderApiKey,
                ["LlmGateway:Provider:DefaultMaxOutputTokens"] = "1024",
                ["LlmGateway:Provider:MaxOutputTokensPerRequest"] = "2048",

                // The fake provider never uses the HTTP timeout, so the only reason to set it is the
                // startup rule that the reservation hold must cover the longest possible call. Keep
                // it below the hold below, or the Gateway refuses to start.
                ["LlmGateway:Provider:TimeoutSeconds"] = "3",

                // A short lease so the crash-recovery and long-request tests do not wait minutes.
                ["LlmGateway:Lease:LeaseDuration"] = "00:00:02",
                ["LlmGateway:Lease:HeartbeatInterval"] = "00:00:00.500",

                // Short too, so the "genuinely abandoned" test reaches the hold deadline quickly.
                // Must stay at least the lease duration and the provider timeout (validated at
                // startup).
                ["LlmGateway:Lease:LapsedHoldDuration"] = "00:00:05",
            }));

        builder.ConfigureLogging(logging => logging.AddProvider(Logs));

        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IProviderClient>(Provider);

            // Replace the registered clock, not add a second one: the store and the service must
            // read the same time or a lease could appear expired to one and live to the other.
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
        });
    }

    /// <summary>Mints an attempt token through the real endpoint and returns the raw credential.</summary>
    public async Task<MintGrantResponse> MintAsync(
        string attemptId = "attempt-1",
        string[]? allowedModels = null,
        int? requestLimit = null,
        long? inputTokenLimit = null,
        long? outputTokenLimit = null,
        GrantScope? scope = null)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/attempt-grants")
        {
            Content = JsonContent.Create(new MintGrantRequest
            {
                AttemptId = attemptId,
                AllowedModels = allowedModels,
                RequestLimit = requestLimit,
                InputTokenLimit = inputTokenLimit,
                OutputTokenLimit = outputTokenLimit,
                Scope = scope,
            }),
        };
        request.Headers.Add("Authorization", $"Bearer {OperatorToken}");

        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();

        // The Gateway writes enums as names (a numeric status is unreadable and changes meaning if
        // a member moves), so the reader has to agree or every mint fails to deserialize.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());

        return await response.Content.ReadFromJsonAsync<MintGrantResponse>(options)
            ?? throw new InvalidOperationException("The mint endpoint returned no grant.");
    }

    public HttpClient CreateAgentClient(string attemptToken)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {attemptToken}");
        return client;
    }

    public static StringContent ChatRequest(
        string model = "deepseek-v4.1-flash:cloud",
        int? maxTokens = null,
        bool streaming = false)
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["model"] = model,
            ["max_completion_tokens"] = maxTokens,
            ["stream"] = streaming,
            ["messages"] = new[] { new { role = "user", content = "ping" } },
        });

        return new StringContent(body, System.Text.Encoding.UTF8, "application/json");
    }

    /// <summary>A request that asks for an event stream, so the Gateway takes the streaming path.</summary>
    public static StringContent StreamingChatRequest(string model = "deepseek-v4.1-flash:cloud") =>
        ChatRequest(model: model, streaming: true);
}
