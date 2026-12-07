using System.Diagnostics;
using System.Globalization;
using ForgeFleet.Contracts.Observability;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Proves the tracing wiring itself, not just <see cref="Observability.ObservabilityActivity"/> in isolation:
/// a request through the real host produces an ASP.NET Core span that carries the allowlisted correlation
/// attributes. Deleting the endpoint's annotation or the instrumentation registration would fail this test,
/// which an <see cref="ActivitySource"/>-only unit test cannot see. SPEC §16.11, §19.2.
/// </summary>
public sealed class ObservabilityEndpointTracingTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const long RunId = 77;

    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ARunInspectionRequest_CarriesTheCorrelationAttributesOnItsSpan()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();

        var attemptId = await SeedRunAsync(factory);

        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            // Listen to every source so whatever the host's instrumentation names its source is captured.
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (activities)
                {
                    activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var response = await client.GetAsync($"/v1/agent-runs/{RunId.ToString(CultureInfo.InvariantCulture)}");
        response.EnsureSuccessStatusCode();
        _ = await response.Content.ReadAsStringAsync();

        // The server span stops as the request completes, which can be marginally after the client sees the
        // response, so the assertion waits for it rather than racing the stop callback.
        Activity? span = null;
        for (var attempt = 0; attempt < 50 && span is null; attempt++)
        {
            lock (activities)
            {
                span = activities.FirstOrDefault(a =>
                    a.GetTagItem(ObservabilityAttributes.RunId.Key) is { } run
                    && Equals(run, RunId)
                    && Equals(a.GetTagItem(ObservabilityAttributes.AttemptId.Key), attemptId));
            }

            if (span is null)
            {
                await Task.Delay(20);
            }
        }

        Assert.NotNull(span);
        Assert.NotNull(span.GetTagItem(ObservabilityAttributes.TraceId.Key));
        Assert.Equal("Running", span.GetTagItem(ObservabilityAttributes.State.Key));
    }

    private static async Task<string> SeedRunAsync(ControlPlaneFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        var now = DateTimeOffset.UtcNow;
        var run = new Contracts.Lifecycle.AgentRun
        {
            RunId = RunId,
            ProjectId = factory.ProjectId,
            TaskId = "task-1",
            AgentId = "developer",
            AttemptId = "attempt-trace",
            Deadline = now.AddHours(1),
            CreatedAt = now,
        };

        run.AdvanceLeaseEpoch();
        run.TryTransition(Contracts.Lifecycle.AgentRunState.Starting, now);
        run.TryTransition(Contracts.Lifecycle.AgentRunState.Running, now);

        db.AgentRuns.Add(AgentRunRecord.FromDomain(run));
        await db.SaveChangesAsync();
        return run.AttemptId;
    }
}
