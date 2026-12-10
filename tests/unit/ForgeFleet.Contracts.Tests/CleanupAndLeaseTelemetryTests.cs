using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Contracts.Tests;

/// <summary>
/// Cleanup timing and lease-end classification: the two facts the observability metric needs that the
/// status vocabulary alone cannot express. SPEC §16.11, §19.2, LC-13, ADR-0021.
/// </summary>
public sealed class CleanupAndLeaseTelemetryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CleanupCompletedAt_RecordsTheInstantCleanupSucceeded()
    {
        var run = FinishedRun();
        var completed = Now.AddMinutes(3);

        Assert.True(run.TryAdvanceCleanup(CleanupStatus.InProgress, Now.AddMinutes(1)));
        Assert.True(run.TryAdvanceCleanup(CleanupStatus.Succeeded, completed));

        Assert.Equal(completed, run.CleanupCompletedAt);
        Assert.Equal(TimeSpan.FromMinutes(3), run.CleanupLag);
        Assert.Equal(TimeSpan.FromMinutes(3), AgentRun.CleanupLagBetween(run.FinishedAt, run.CleanupCompletedAt));
    }

    [Fact]
    public void CleanupLag_IsNull_WhenCleanupNeverSucceeded()
    {
        var run = FinishedRun();

        Assert.True(run.TryAdvanceCleanup(CleanupStatus.InProgress, Now.AddMinutes(1)));
        Assert.True(run.TryAdvanceCleanup(CleanupStatus.Failed, Now.AddMinutes(2)));

        // Null, not zero: an unfinished reclaim has no duration, and rendering it as 0 would look like
        // an instantaneous cleanup. SPEC §16.11, LC-13.
        Assert.Null(run.CleanupCompletedAt);
        Assert.Null(run.CleanupLag);
    }

    [Fact]
    public void LeaseEndReasons_ClassifyAnExpiryVersusARelease()
    {
        var expiresAt = Now.AddMinutes(1);
        var expired = new Lease
        {
            LeaseId = 1,
            RunId = 1,
            AttemptId = "attempt-1",
            WorkerId = "worker-1",
            LeaseEpoch = 1,
            ExpiresAt = expiresAt,
            HeartbeatAt = Now,
            // The store writes the expiry instant for an expiry, and this is what makes it distinguishable.
            EndedAt = expiresAt,
        };

        var released = expired with { LeaseId = 2, EndedAt = Now.AddSeconds(30) };
        var live = expired with { LeaseId = 3, EndedAt = null };

        Assert.Equal(LeaseEndReasons.Expired, LeaseEndReasons.Of(expired));
        Assert.Equal(LeaseEndReasons.Released, LeaseEndReasons.Of(released));
        Assert.Null(LeaseEndReasons.Of(live));

        // The metric projects the columns rather than materialising a Lease, so the same rule must be
        // reachable from the two values. ADR-0037.
        Assert.Equal(LeaseEndReasons.Expired, LeaseEndReasons.FromTimestamps(expiresAt, expiresAt));
        Assert.Equal(LeaseEndReasons.Released, LeaseEndReasons.FromTimestamps(Now.AddSeconds(30), expiresAt));
        Assert.Null(LeaseEndReasons.FromTimestamps(null, expiresAt));
    }

    private static AgentRun FinishedRun()
    {
        var run = new AgentRun
        {
            RunId = 1,
            ProjectId = 1,
            TaskId = 1,
            RequirementsRevision = 1,
            RepositoryUrl = "https://github.com/acme/repo.git",
            Branch = "main",
            Instruction = "do the work",
            AgentId = "developer",
            AttemptId = "attempt-1",
            Deadline = Now.AddMinutes(90),
            CreatedAt = Now,
        };

        run.AdvanceLeaseEpoch();
        run.TryTransition(AgentRunState.Starting, Now);
        run.TryTransition(AgentRunState.Running, Now);
        run.TryTransition(AgentRunState.Terminating, Now);
        run.TryTransition(AgentRunState.Finished, Now);
        return run;
    }
}
