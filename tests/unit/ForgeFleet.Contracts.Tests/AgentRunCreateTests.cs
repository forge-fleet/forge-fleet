using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Tasks;

namespace ForgeFleet.Contracts.Tests;

/// <summary>
/// The creation factory is the only way a run comes into existence with server-assigned fields, so
/// it is what keeps a client from choosing its own state, version, or fencing epoch. SPEC §9.1, §11.2.
/// </summary>
public sealed class AgentRunCreateTests
{
    private const string RepositoryUrl = "https://github.com/acme/repo.git";
    private const string Branch = "main";
    private const string Instruction = "do the work";

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static TaskRevision Revision() =>
        new(1, 1, Instruction, RepositoryUrl, Branch, Now);

    [Fact]
    public void Create_StartsPending_AtVersionZero_WithNoLease()
    {
        var run = AgentRun.Create(1, 1, Revision(), "developer", "attempt-1", Now.AddHours(1), Now);

        Assert.Equal(AgentRunState.Pending, run.State);
        Assert.Equal(0, run.Version);
        Assert.Equal(0, run.LeaseEpoch);
        Assert.Null(run.Outcome);
        Assert.Equal(CleanupStatus.Pending, run.CleanupStatus);
        Assert.Null(run.StartedAt);
        Assert.Null(run.FinishedAt);
        Assert.Equal(Now.AddHours(1), run.Deadline);
        Assert.Equal(Now, run.CreatedAt);
    }

    [Fact]
    public void Create_DeadlineAtCreationTime_IsRefused()
    {
        // A run that is born expired is a caller bug, not a state: every attempt has a bounded
        // lifetime that starts when it is created. SPEC §3.
        Assert.Throws<ArgumentOutOfRangeException>(
            () => AgentRun.Create(1, 1, Revision(), "developer", "attempt-1", Now, Now));
    }

    [Fact]
    public void Create_DeadlineBeforeCreationTime_IsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => AgentRun.Create(1, 1, Revision(), "developer", "attempt-1", Now.AddMinutes(-1), Now));
    }

    [Theory]
    [InlineData("", "attempt-1")]
    [InlineData("developer", "")]
    public void Create_MissingIdentity_IsRefused(string agentId, string attemptId)
    {
        Assert.ThrowsAny<ArgumentException>(
            () => AgentRun.Create(1, 1, Revision(), agentId, attemptId, Now.AddHours(1), Now));
    }
}
