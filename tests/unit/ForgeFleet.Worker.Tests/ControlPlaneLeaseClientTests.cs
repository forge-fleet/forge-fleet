using System.Net;
using System.Text;
using ForgeFleet.Contracts.Lifecycle;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.Worker.Tests;

/// <summary>
/// The lease client's protocol handling for the readiness gate. A <c>409</c> is the platform's verdict,
/// not an outage: the worker must be able to tell "you may not be given work, because you are draining"
/// from "the Control Plane is unreachable", or an operator reacts to a healthy server as if it were down.
/// SPEC §19, ADR-0025.
/// </summary>
public sealed class ControlPlaneLeaseClientTests
{
    private static (ControlPlaneLeaseClient Client, StubHandler Handler) CreateClient()
    {
        var handler = new StubHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://control-plane.test/") };
        var options = new WorkerControlPlaneOptions
        {
            BaseUrl = "http://control-plane.test",
            WorkerId = "worker-a",
            Token = "token",
        };

        return (new ControlPlaneLeaseClient(http, options, NullLogger<ControlPlaneLeaseClient>.Instance), handler);
    }

    [Theory]
    [InlineData("Draining", WorkerReadiness.Draining)]
    [InlineData("Unready", WorkerReadiness.Unready)]
    [InlineData("HeartbeatExpired", WorkerReadiness.HeartbeatExpired)]
    [InlineData("NotRegistered", WorkerReadiness.NotRegistered)]
    public async Task A409_IsNotReady_WithTheDocumentedReadiness(string readiness, WorkerReadiness expected)
    {
        var (client, handler) = CreateClient();
        handler.Respond(
            HttpStatusCode.Conflict,
            $$"""{"reason":"WorkerNotReady","readiness":"{{readiness}}"}""");

        var acquisition = await client.ClaimAsync(CancellationToken.None);

        var notReady = Assert.IsType<LeaseAcquisition.NotReady>(acquisition);
        Assert.Equal(expected, notReady.Reason);
    }

    [Fact]
    public async Task A409WithoutAReadableBody_IsNotReadyNotAnOutage()
    {
        // A body this client cannot read must not become Unavailable: the platform answered, so it is
        // up, and the closed case is to re-beat and ask again. ADR-0025.
        var (client, handler) = CreateClient();
        handler.Respond(HttpStatusCode.Conflict, "<html>proxy error</html>", "text/html");

        var acquisition = await client.ClaimAsync(CancellationToken.None);

        var notReady = Assert.IsType<LeaseAcquisition.NotReady>(acquisition);
        Assert.Equal(WorkerReadiness.NotRegistered, notReady.Reason);
    }

    [Fact]
    public async Task A500_IsStillUnavailable()
    {
        var (client, handler) = CreateClient();
        handler.Respond(HttpStatusCode.InternalServerError, "{}");

        Assert.IsType<LeaseAcquisition.Unavailable>(await client.ClaimAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A204_IsNothingAvailable()
    {
        var (client, handler) = CreateClient();
        handler.Respond(HttpStatusCode.NoContent, string.Empty);

        Assert.IsType<LeaseAcquisition.NothingAvailable>(await client.ClaimAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A201_IsAcquired()
    {
        var (client, handler) = CreateClient();
        handler.Respond(
            HttpStatusCode.Created,
            """{"leaseId":1,"runId":1,"leaseEpoch":2,"expiresAt":"2026-12-04T00:00:00Z","steerKey":"steer-key-from-the-lease"}""");

        var acquired = Assert.IsType<LeaseAcquisition.Acquired>(await client.ClaimAsync(CancellationToken.None));
        Assert.Equal(1, acquired.Lease.LeaseId);
        Assert.Equal(2, acquired.Lease.LeaseEpoch);
        Assert.Equal("steer-key-from-the-lease", acquired.Lease.SteerKey);
    }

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
