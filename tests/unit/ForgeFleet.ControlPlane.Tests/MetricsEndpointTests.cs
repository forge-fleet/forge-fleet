using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Proves every metric on <c>/metrics</c> is read from a durable table: the values are asserted against rows
/// seeded straight into the database, and two hosts against one database agree on every durable family.
///
/// It does <em>not</em> prove the absence of a <c>static</c> or singleton cache — both hosts live in one test
/// process, so such a cache would be shared and both bodies would still agree. Ruling that out needs a second
/// process; what this class shows is that a value cannot be a per-host field, because a host that never seeded
/// a row still reports it. SPEC §16.11, §19.2, AGENTS.md rule 4.
/// </summary>
public sealed class MetricsEndpointTests(PostgresFixture fixture)
    : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public async Task InitializeAsync() => await fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task TwoInstances_ReportTheSameCounters_FromOneDatabase()
    {
        var first = new ControlPlaneFactory(fixture.ConnectionString);
        var second = new ControlPlaneFactory(fixture.ConnectionString, subject: "operator-other");

        using var firstClient = first.CreateClient();
        using var secondClient = second.CreateClient();

        await SeedAsync(fixture, runs: 3, deliveries: 2, events: 5);

        var firstBody = await firstClient.GetStringAsync("/metrics");
        var secondBody = await secondClient.GetStringAsync("/metrics");

        // Both hosts read the same rows, so every durable family agrees — a `static` or in-process counter
        // would make one host's numbers depend on what the other seeded. Queue age is excluded from the
        // equality because it mixes the scraping host's clock with the table and two skewed clocks would
        // legitimately differ; it has its own test. SPEC §16.11, AGENTS.md rule 4.
        var durableFamilies = firstBody
            .Split('\n')
            .Where(line => !line.StartsWith("forgefleet_control_plane_queue_age_seconds", StringComparison.Ordinal))
            .ToArray();

        var durableSecond = secondBody
            .Split('\n')
            .Where(line => !line.StartsWith("forgefleet_control_plane_queue_age_seconds", StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(durableFamilies, durableSecond);
        Assert.Contains($"forgefleet_control_plane_runs{{state=\"Running\"}} 3", firstBody, StringComparison.Ordinal);
        Assert.Contains($"forgefleet_control_plane_command_deliveries{{delivery_status=\"Delivered\"}} 2", firstBody, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_events_recorded 5", firstBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandDeliveries_CountCommands_AtTheirLatestEpoch()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();

        // One command handed over in two epochs: Delivered at epoch 1, then Failed at epoch 2. Counting rows
        // would report one Delivered and one Failed; counting the latest epoch per command reports only the
        // current status. SPEC §12.3, ADR-0036.
        await SeedDeliveryEpochsAsync(fixture, epochs: [(1, CommandDeliveryStatus.Delivered), (2, CommandDeliveryStatus.Failed)]);

        var body = await client.GetStringAsync("/metrics");

        Assert.Contains("forgefleet_control_plane_command_deliveries{delivery_status=\"Delivered\"} 0", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_command_deliveries{delivery_status=\"Failed\"} 1", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAnonymousScrape_IsRefused()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString, authenticated: false);
        using var client = factory.CreateClient();

        // The counters are platform-wide, so SPEC §19.2's "no public API without auth" governs the scrape:
        // an unauthenticated caller learns nothing, not even a count. ADR-0037.
        var response = await client.GetAsync("/metrics");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AnAuthenticatedCallerWithoutTheMetricsCapability_IsRefused()
    {
        using var factory = new ControlPlaneFactory(
            fixture.ConnectionString,
            capabilities: [ForgeFleet.ControlPlane.Authorization.ControlPlaneCapabilities.Workers]);
        using var client = factory.CreateClient();

        // A capability the caller lacks is 403 with the capability named, as the worker list is (ADR-0033).
        var response = await client.GetAsync("/metrics");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("metrics", body!["capability"]!.GetValue<string>());
    }

    [Fact]
    public async Task QueueAge_IsTheOldestPendingRun_WaitingTime()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();

        // CreatedAt is what a Pending run was enqueued at, so queue age needs no new column: the oldest
        // Pending run's wait, measured against the host's clock. SPEC §19.2.
        await SeedPendingRunsAsync(fixture, ages: [TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(2)]);

        var body = await client.GetStringAsync("/metrics");

        // The age is measured against the host's live clock, so it is the ~600 s wait of the oldest run, not
        // an exact integer; the assertion reads the value out of the exposition rather than matching a string.
        var age = ReadSingleSample(body, "forgefleet_control_plane_queue_age_seconds");
        Assert.InRange(age, 590, 610);
    }

    [Fact]
    public async Task QueueAge_IsZero_WhenNothingIsQueued()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();

        await SeedAsync(fixture, runs: 1, deliveries: 0, events: 0);

        var body = await client.GetStringAsync("/metrics");

        Assert.Equal(0, ReadSingleSample(body, "forgefleet_control_plane_queue_age_seconds"));
    }

    [Fact]
    public async Task CommandDeliveries_CountACommandWithNoDeliveryRow_AtItsSubmitStatus()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();

        // A command accepted and not yet pulled has no delivery row at all; reading command_deliveries alone
        // would omit it and the Accepted series would be structurally 0. SPEC §12.3, ADR-0036.
        await SeedUndeliveredCommandsAsync(fixture);

        var body = await client.GetStringAsync("/metrics");

        Assert.Contains("forgefleet_control_plane_command_deliveries{delivery_status=\"Accepted\"} 2", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_command_deliveries{delivery_status=\"Rejected\"} 1", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LeaseEnds_DistinguishAnExpiryFromARelease()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();

        await SeedLeasesAsync(fixture, expired: 4, released: 1);

        var body = await client.GetStringAsync("/metrics");

        // The lease store writes EndedAt = ExpiresAt for an expiry and the release instant for a release;
        // the metric must keep them apart rather than counting every ended lease as an expiration.
        // SPEC §16.11, §19.2, ADR-0021.
        Assert.Contains($"forgefleet_control_plane_lease_ends_total{{lease_end_reason=\"Expired\"}} 4", body, StringComparison.Ordinal);
        Assert.Contains($"forgefleet_control_plane_lease_ends_total{{lease_end_reason=\"Released\"}} 1", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CleanupLag_IsAbsent_ForARunWhoseCleanupNeverFinished()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();

        await SeedCleanupAsync(fixture, CleanupStatus.InProgress, completedAt: null);
        await SeedCleanupAsync(fixture, CleanupStatus.Succeeded, completedAt: Now.AddMinutes(-4));

        var body = await client.GetStringAsync("/metrics");

        // Only the completed run is measured: one run in the +Inf bucket, and none below a 60-second bound
        // because its lag is 60 s. An unfinished reclaim contributes to no bucket, so it is never rendered as
        // a 0-second lag. SPEC §16.11, LC-13.
        Assert.Contains("forgefleet_control_plane_cleanup_lag_seconds_bucket{le=\"60\"} 1", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_cleanup_lag_seconds_bucket{le=\"+Inf\"} 1", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_cleanup_lag_seconds_count 1", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_cleanup_lag_seconds_sum 60", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CleanupLag_BucketsEveryBound_Cumulatively()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();

        // Lags of 30 s, 120 s, and 600 s. Cumulative means the 300 s bucket holds the 30 s and 120 s runs too,
        // and the 900 s bucket holds all three; every bound in the SQL is therefore exercised, so a literal
        // that drifted from its label would show here rather than only the 60 s pair.
        await SeedCleanupAsync(fixture, CleanupStatus.Succeeded, completedAt: Now.AddSeconds(-(5 * 60 - 30)));
        await SeedCleanupAsync(fixture, CleanupStatus.Succeeded, completedAt: Now.AddSeconds(-(5 * 60 - 120)));
        await SeedCleanupAsync(fixture, CleanupStatus.Succeeded, completedAt: Now.AddSeconds(-(5 * 60 - 600)));

        var body = await client.GetStringAsync("/metrics");

        Assert.Contains("forgefleet_control_plane_cleanup_lag_seconds_bucket{le=\"60\"} 1", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_cleanup_lag_seconds_bucket{le=\"300\"} 2", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_cleanup_lag_seconds_bucket{le=\"900\"} 3", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_cleanup_lag_seconds_bucket{le=\"3600\"} 3", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_cleanup_lag_seconds_bucket{le=\"+Inf\"} 3", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_cleanup_lag_seconds_count 3", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Runs_RendersEveryState_EvenWhenEmpty()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();

        // One run is Running, so every other state has no row but must still render — a dashboard's "runs in
        // state X" query must not vanish because the last run left that state. SPEC §11.2.
        await SeedAsync(fixture, runs: 1, deliveries: 0, events: 0);

        var body = await client.GetStringAsync("/metrics");

        Assert.Contains("forgefleet_control_plane_runs{state=\"Running\"} 1", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_runs{state=\"Pending\"} 0", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_runs{state=\"Finished\"} 0", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CleanupStatuses_KeepAnUnfinishedReclaimOutOfSucceeded()
    {
        using var factory = new ControlPlaneFactory(fixture.ConnectionString);
        using var client = factory.CreateClient();

        await SeedCleanupAsync(fixture, CleanupStatus.Failed, completedAt: null);

        var body = await client.GetStringAsync("/metrics");

        Assert.Contains("forgefleet_control_plane_cleanup_status{cleanup_status=\"Succeeded\"} 0", body, StringComparison.Ordinal);
        Assert.Contains("forgefleet_control_plane_cleanup_status{cleanup_status=\"Failed\"} 1", body, StringComparison.Ordinal);
    }

    private static async Task SeedAsync(PostgresFixture fixture, int runs, int deliveries, int events)
    {
        await using var db = await fixture.CreateDbContextAsync();
        var projectId = await TestProjects.SeedAsync(db);
        await TestTasks.SeedAsync(db, projectId);

        for (var i = 1; i <= runs; i++)
        {
            var taskId = await TestTasks.SeedAsync(db, projectId);
            var run = Run(i, projectId, AgentRunState.Running, taskId);
            db.AgentRuns.Add(AgentRunRecord.FromDomain(run));

            for (var e = 1; e <= (i == 1 ? events : 0); e++)
            {
                db.AgentEvents.Add(new AgentEventRecord
                {
                    RunId = i,
                    Sequence = e,
                    Type = Contracts.Events.AgentEventNames.CommandAccepted,
                    Source = Contracts.Events.AgentEventSource.Observed,
                    OccurredAt = Now.AddTicks(e),
                });
            }
        }

        // CommandDelivery has an FK to commands, so the commands exist first and their generated ids are
        // the ones the deliveries reference.
        var commands = new List<CommandRecord>();
        for (var i = 1; i <= deliveries; i++)
        {
            var command = new CommandRecord
            {
                RunId = 1,
                Sequence = i,
                IdempotencyKey = $"key-{i.ToString(CultureInfo.InvariantCulture)}",
                Type = AgentCommandType.Steer,
                ActorId = "operator-test",
                Mode = Contracts.Lifecycle.DeliveryMode.Immediate,
                Status = CommandDeliveryStatus.Accepted,
                CreatedAt = Now,
                ExpiresAt = Now.AddMinutes(15),
            };
            commands.Add(command);
            db.Commands.Add(command);
        }

        await db.SaveChangesAsync();

        foreach (var command in commands)
        {
            db.CommandDeliveries.Add(new CommandDeliveryRecord
            {
                CommandId = command.CommandId,
                RunId = command.RunId,
                LeaseEpoch = 1,
                Status = CommandDeliveryStatus.Delivered,
                Attempt = 1,
            });
        }

        await db.SaveChangesAsync();
    }

    private static double ReadSingleSample(string body, string metricName)
    {
        // The family renders as one unlabelled line "name value"; the queue-age gauge is the only such line.
        var line = body.Split('\n').First(l => l.StartsWith(metricName + " ", StringComparison.Ordinal));
        return double.Parse(line[(metricName.Length + 1)..], CultureInfo.InvariantCulture);
    }

    private static async Task SeedPendingRunsAsync(PostgresFixture fixture, IReadOnlyList<TimeSpan> ages)
    {
        await using var db = await fixture.CreateDbContextAsync();
        var projectId = await TestProjects.SeedAsync(db);
        await TestTasks.SeedAsync(db, projectId);

        // The host's clock is the factory's MutableTimeProvider seeded at real UtcNow; CreatedAt is offset from
        // it by the requested age, so now - min(CreatedAt) is the largest age.
        var now = DateTimeOffset.UtcNow;
        var runId = 1L;
        foreach (var age in ages)
        {
            var taskId = await TestTasks.SeedAsync(db, projectId);
            var run = new AgentRun
            {
                RunId = runId,
                ProjectId = projectId,
                TaskId = taskId,
                RequirementsRevision = 1,
                RepositoryUrl = "https://github.com/acme/repo.git",
                Branch = "main",
                Instruction = "do the work",
                AgentId = "developer",
                AttemptId = $"attempt-{runId.ToString(CultureInfo.InvariantCulture)}",
                Deadline = now.AddHours(1),
                CreatedAt = now - age,
            };

            db.AgentRuns.Add(AgentRunRecord.FromDomain(run));
            runId++;
        }

        await db.SaveChangesAsync();
    }

    private static async Task SeedUndeliveredCommandsAsync(PostgresFixture fixture)
    {
        await using var db = await fixture.CreateDbContextAsync();
        var projectId = await TestProjects.SeedAsync(db);
        await TestTasks.SeedAsync(db, projectId);

        db.AgentRuns.Add(AgentRunRecord.FromDomain(Run(1, projectId, AgentRunState.Running)));

        // Two commands persisted and never handed over, plus one refused at submit. None has a delivery row.
        db.Commands.AddRange(
            Command(sequence: 1, CommandDeliveryStatus.Accepted, rejected: false),
            Command(sequence: 2, CommandDeliveryStatus.Accepted, rejected: false),
            Command(sequence: 3, CommandDeliveryStatus.Rejected, rejected: true));

        await db.SaveChangesAsync();

        static CommandRecord Command(long sequence, CommandDeliveryStatus status, bool rejected) => new()
        {
            RunId = 1,
            Sequence = sequence,
            IdempotencyKey = $"key-{sequence.ToString(CultureInfo.InvariantCulture)}",
            Type = AgentCommandType.Steer,
            ActorId = "operator-test",
            Mode = Contracts.Lifecycle.DeliveryMode.Immediate,
            Status = status,
            Rejected = rejected,
            RejectionReason = rejected ? Contracts.Lifecycle.CommandRejectionReason.NotImplemented : null,
            CreatedAt = Now,
            ExpiresAt = Now.AddMinutes(15),
        };
    }

    private static async Task SeedDeliveryEpochsAsync(
        PostgresFixture fixture,
        IReadOnlyList<(long Epoch, CommandDeliveryStatus Status)> epochs)
    {
        await using var db = await fixture.CreateDbContextAsync();
        var projectId = await TestProjects.SeedAsync(db);
        await TestTasks.SeedAsync(db, projectId);

        db.AgentRuns.Add(AgentRunRecord.FromDomain(Run(1, projectId, AgentRunState.Running)));

        var command = new CommandRecord
        {
            RunId = 1,
            Sequence = 1,
            IdempotencyKey = "key-1",
            Type = AgentCommandType.Steer,
            ActorId = "operator-test",
            Mode = Contracts.Lifecycle.DeliveryMode.Immediate,
            Status = CommandDeliveryStatus.Accepted,
            CreatedAt = Now,
            ExpiresAt = Now.AddMinutes(15),
        };
        db.Commands.Add(command);
        await db.SaveChangesAsync();

        foreach (var (epoch, status) in epochs)
        {
            db.CommandDeliveries.Add(new CommandDeliveryRecord
            {
                CommandId = command.CommandId,
                RunId = 1,
                LeaseEpoch = epoch,
                Status = status,
                Attempt = 1,
            });
        }

        await db.SaveChangesAsync();
    }

    private static async Task SeedLeasesAsync(PostgresFixture fixture, int expired, int released)
    {
        await using var db = await fixture.CreateDbContextAsync();
        var projectId = await TestProjects.SeedAsync(db);
        await TestTasks.SeedAsync(db, projectId);
        var runId = 100L;

        for (var i = 0; i < expired + released; i++)
        {
            var taskId = await TestTasks.SeedAsync(db, projectId);
            var run = Run(runId, projectId, AgentRunState.Running, taskId);
            db.AgentRuns.Add(AgentRunRecord.FromDomain(run));

            var expiresAt = Now.AddMinutes(-1);
            var isExpired = i < expired;
            db.Leases.Add(new LeaseRecord
            {
                RunId = runId,
                AttemptId = run.AttemptId,
                WorkerId = "worker-1",
                LeaseEpoch = run.LeaseEpoch,
                ExpiresAt = expiresAt,
                HeartbeatAt = expiresAt.AddMinutes(-1),
                EndedAt = isExpired ? expiresAt : Now,
            });

            runId++;
        }

        await db.SaveChangesAsync();
    }

    private static async Task<long> SeedCleanupAsync(
        PostgresFixture fixture,
        CleanupStatus cleanupStatus,
        DateTimeOffset? completedAt)
    {
        await using var db = await fixture.CreateDbContextAsync();
        var projectId = await TestProjects.SeedAsync(db);
        var taskId = await TestTasks.SeedAsync(db, projectId);

        var next = (await db.AgentRuns.MaxAsync(r => (long?)r.RunId) ?? 200) + 1;
        var run = Run(next, projectId, AgentRunState.Running, taskId);
        run.TryTransition(AgentRunState.Terminating, Now);
        run.TryTransition(AgentRunState.Finished, Now.AddMinutes(-5));

        if (cleanupStatus is not CleanupStatus.Pending)
        {
            run.TryAdvanceCleanup(CleanupStatus.InProgress, Now);
        }

        if (cleanupStatus is CleanupStatus.Succeeded or CleanupStatus.Failed)
        {
            run.TryAdvanceCleanup(cleanupStatus, completedAt ?? Now.AddMinutes(-4));
        }

        var record = AgentRunRecord.FromDomain(run);
        record.CleanupCompletedAt = completedAt;
        record.CleanupStatus = cleanupStatus;
        db.AgentRuns.Add(record);
        await db.SaveChangesAsync();

        return run.RunId;
    }

    private static AgentRun Run(long runId, long projectId, AgentRunState state, long taskId = 1)
    {
        var run = new AgentRun
        {
            RunId = runId,
            ProjectId = projectId,
            TaskId = taskId,
            RequirementsRevision = 1,
            RepositoryUrl = "https://github.com/acme/repo.git",
            Branch = "main",
            Instruction = "do the work",
            AgentId = "developer",
            AttemptId = $"attempt-{runId.ToString(CultureInfo.InvariantCulture)}",
            Deadline = Now.AddHours(1),
            CreatedAt = Now,
        };

        run.AdvanceLeaseEpoch();
        run.TryTransition(AgentRunState.Starting, Now);
        if (state is AgentRunState.Running)
        {
            run.TryTransition(AgentRunState.Running, Now);
        }

        return run;
    }
}
