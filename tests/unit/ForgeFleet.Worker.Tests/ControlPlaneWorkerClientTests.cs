using System.Net;
using System.Text;
using ForgeFleet.Contracts.Lifecycle;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// The registration client's protocol handling. These are the cases the loop cannot see through
/// <see cref="IWorkerClient"/>: a 2xx body that does not name a state this client understands must not
/// be read as permission to claim, and a non-success must be a refusal rather than a silent success.
/// SPEC §16.3, ADR-0025.
/// </summary>
public sealed class ControlPlaneWorkerClientTests
{
    private static (ControlPlaneWorkerClient Client, StubHandler Handler) CreateClient()
    {
        var handler = new StubHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://control-plane.test/") };
        var options = new WorkerControlPlaneOptions
        {
            BaseUrl = "http://control-plane.test",
            WorkerId = "worker-a",
            Token = "token",
        };

        return (new ControlPlaneWorkerClient(http, options, NullLogger<ControlPlaneWorkerClient>.Instance), handler);
    }

    [Theory]
    [InlineData("{\"workerId\":\"worker-a\"}")]                 // no state at all
    [InlineData("{\"workerId\":\"worker-a\",\"state\":\"Bogus\"}")] // a state this version cannot read
    [InlineData("{\"workerId\":\"worker-a\",\"state\":\"7\"}")]     // the numeric form a loose parse allows
    public async Task AnAcceptedRegistrationWithoutAReadableState_IsRefused(string body)
    {
        var (client, handler) = CreateClient();
        handler.Respond(HttpStatusCode.OK, body);

        var result = await client.RegisterAsync(WorkerState.Ready, CancellationToken.None);

        // Defaulting to Ready would turn a protocol error into permission to claim. SPEC §16.3.
        Assert.Equal(WorkerRegistrationOutcome.Refused, result.Outcome);
        Assert.False(result.CanClaim);
    }

    [Fact]
    public async Task AnAcceptedRegistrationThatKeepsUnready_IsNotPermissionToClaim()
    {
        var (client, handler) = CreateClient();
        handler.Respond(HttpStatusCode.OK, "{\"workerId\":\"worker-a\",\"state\":\"Unready\"}");

        var result = await client.RegisterAsync(WorkerState.Ready, CancellationToken.None);

        // The call succeeded, but the platform kept its verdict; the worker must not claim on that.
        Assert.Equal(WorkerRegistrationOutcome.Registered, result.Outcome);
        Assert.False(result.CanClaim);
    }

    [Fact]
    public async Task AReadyRegistration_IsPermissionToClaim()
    {
        var (client, handler) = CreateClient();
        handler.Respond(HttpStatusCode.Created, "{\"workerId\":\"worker-a\",\"state\":\"Ready\"}");

        var result = await client.RegisterAsync(WorkerState.Ready, CancellationToken.None);

        Assert.True(result.CanClaim);
    }

    [Fact]
    public async Task ANumericStateValue_IsRefused_NotThrown()
    {
        var (client, handler) = CreateClient();
        handler.Respond(HttpStatusCode.OK, "{\"workerId\":\"worker-a\",\"state\":7}");

        // A numeric JSON value cannot bind to the string property, so the deserializer throws; that is a
        // protocol failure to refuse, not a crash that faults the loop. SPEC §16.3, ADR-0025.
        var result = await client.RegisterAsync(WorkerState.Ready, CancellationToken.None);

        Assert.Equal(WorkerRegistrationOutcome.Refused, result.Outcome);
    }

    [Fact]
    public async Task ANonJsonBody_IsRefused_NotThrown()
    {
        var (client, handler) = CreateClient();
        handler.Respond(HttpStatusCode.OK, "<html>proxy error</html>", "text/html");

        var result = await client.RegisterAsync(WorkerState.Ready, CancellationToken.None);

        Assert.Equal(WorkerRegistrationOutcome.Refused, result.Outcome);
    }

    [Fact]
    public async Task AMalformedHeartbeat_IsUnconfirmed_NotThrown()
    {
        var (client, handler) = CreateClient();
        handler.Respond(HttpStatusCode.OK, "<html>proxy error</html>", "text/html");

        var state = await client.HeartbeatAsync(CancellationToken.None);

        Assert.Null(state);
    }

    [Fact]
    public async Task ANonSuccess_IsRefused()
    {
        var (client, handler) = CreateClient();
        handler.Respond(HttpStatusCode.BadRequest, "{\"reason\":\"InvalidRequest\"}");

        var result = await client.RegisterAsync(WorkerState.Ready, CancellationToken.None);

        Assert.Equal(WorkerRegistrationOutcome.Refused, result.Outcome);
        Assert.False(result.CanClaim);
    }

    /// <summary>A one-shot scripted response, so no network is involved.</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private HttpStatusCode _status = HttpStatusCode.OK;
        private string _body = "{}";
        private string _contentType = "application/json";

        public void Respond(HttpStatusCode status, string body, string contentType = "application/json")
        {
            _status = status;
            _body = body;
            _contentType = contentType;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, _contentType),
            });
    }
}
