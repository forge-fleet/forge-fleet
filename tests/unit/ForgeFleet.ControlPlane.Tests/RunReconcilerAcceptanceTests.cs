using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Events;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane;
using ForgeFleet.ControlPlane.GitHub;
using ForgeFleet.ControlPlane.Persistence;
using ForgeFleet.ControlPlane.Reconciliation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The acceptance path for a deadline: a run past its deadline reaches <c>Finished</c> with
/// <see cref="AgentRunOutcome.Lost"/>, and <c>AgentTerminated</c> and <c>RunFinished</c> are readable back in
/// order through the real endpoint. Also proves the sweep never holds a run's row lock across a call to the
/// Gateway, which is the coupling ADR-0011 forbids. SPEC §11.2, §16.5, §12.3.
/// </summary>
public sealed class RunReconcilerAcceptanceTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();

        // The run row references a project; these tests seed runs directly rather than through the
        // endpoint, so they seed the project the row is bound to. SPEC §10, ADR-0030.
        await using var db = await fixture.CreateDbContextAsync();
        _projectId = await TestProjects.SeedAsync(db);
        await TestTasks.SeedAsync(db, _projectId);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static long _projectId;

    [Fact]
    public async Task ADeadlineRun_IsFinishedAsLost_AndItsEventsReadBackInOrder()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();

        var runId = await CreateRunAsync(client, factory.SeedTask());
        await ExpireAsync(runId);

        // Drive one sweep through the host's own store, as the background service would.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IRunReconcilerStore>();
            await store.ReconcileAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None);
        }

        var inspection = await client.GetFromJsonAsync<JsonObject>($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}");
        Assert.Equal("Finished", inspection!["state"]!.GetValue<string>());
        Assert.Equal("Lost", inspection["outcome"]!.GetValue<string>());
        Assert.Equal("Succeeded", inspection["cleanupStatus"]!.GetValue<string>());

        var events = await client.GetFromJsonAsync<JsonObject>($"/v1/agent-runs/{runId.ToString(CultureInfo.InvariantCulture)}/events");
        var types = events!["events"]!.AsArray()
            .Select(e => e!["type"]!.GetValue<string>())
            .ToList();

        var terminatedAt = types.IndexOf(AgentEventNames.AgentTerminated);
        var finishedAt = types.IndexOf(AgentEventNames.RunFinished);
        Assert.True(terminatedAt >= 0, "AgentTerminated was not emitted.");
        Assert.True(finishedAt > terminatedAt, "RunFinished must follow AgentTerminated in the run's stream.");
        Assert.Contains(AgentEventNames.CleanupCompleted, types);
    }

    [Fact]
    public async Task TheSweep_DoesNotHoldTheRunLock_AcrossTheGatewayCall()
    {
        var runId = Random.Shared.NextInt64(1, long.MaxValue);
        await using (var seed = await fixture.CreateDbContextAsync())
        {
            var record = AgentRunRecord.FromDomain(TerminatingRun(runId));
            record.CredentialExpiresAt = Now.AddHours(3);
            seed.AgentRuns.Add(record);
            await seed.SaveChangesAsync();
        }

        // The revoke blocks until the test says so. While it is blocked, another transaction must be able to
        // take the run's row lock: if the sweep held it, that update would wait for the Gateway, which is the
        // coupling this asserts against.
        var gateway = new RecordingLifecycleGatewayClient
        {
            RevokeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
            ContinueRevoke = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
        };

        var sweep = new PostgresRunReconcilerStore(
            new ControlPlaneDbContext(fixture.BuildOptions()),
            gateway,
            DisabledGitHubCredentialClient.Instance,
            NullLogger<PostgresRunReconcilerStore>.Instance);

        var pass = Task.Run(() => sweep.ReconcileAsync(DateTimeOffset.UtcNow, 100, CancellationToken.None));
        await gateway.RevokeEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using (var rival = await fixture.CreateDbContextAsync())
        await using (var transaction = await rival.Database.BeginTransactionAsync())
        {
            rival.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
            var locked = await rival.AgentRuns
                .FromSql($"""SELECT * FROM control_plane.agent_runs WHERE "RunId" = {runId} FOR UPDATE""")
                .ToListAsync();
            Assert.Single(locked);
            await transaction.RollbackAsync();
        }

        gateway.ContinueRevoke.TrySetResult(true);
        await pass;
    }

    private static AgentRun TerminatingRun(long runId)
    {
        var run = new AgentRun
        {
            RunId = runId,
            ProjectId = _projectId,
            TaskId = 1,
            RequirementsRevision = 1,
            RepositoryUrl = "https://github.com/acme/repo.git",
            Branch = "main",
            Instruction = "do the work",
            AgentId = "developer",
            AttemptId = $"attempt-{runId.ToString(CultureInfo.InvariantCulture)}",
            Deadline = Now.AddSeconds(-1),
            CreatedAt = Now,
        };

        run.AdvanceLeaseEpoch();
        run.TryTransition(AgentRunState.Starting, Now);
        run.TryTransition(AgentRunState.Running, Now);
        run.TryTransition(AgentRunState.Terminating, Now);
        run.SetOutcome(AgentRunOutcome.Lost);
        return run;
    }

    private static async Task<long> CreateRunAsync(HttpClient client, long taskId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/agent-runs")
        {
            Content = JsonContent.Create(new
            {
                taskId,
                requirementsRevision = Contracts.Tasks.TaskRevision.FirstRevision,
                agentId = "developer",
                attemptId = $"attempt-{Guid.NewGuid():n}",
                durationMinutes = 30,
            }),
        };
        request.Headers.Add("Idempotency-Key", $"key-{Guid.NewGuid():n}");

        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        return body!["runId"]!.GetValue<long>();
    }

    /// <summary>Moves the stored deadline into the past, which the create endpoint would refuse to accept.</summary>
    private async Task ExpireAsync(long runId)
    {
        await using var db = await fixture.CreateDbContextAsync();
        var record = await db.AgentRuns.SingleAsync(r => r.RunId == runId);
        record.Deadline = DateTimeOffset.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
    }
}
