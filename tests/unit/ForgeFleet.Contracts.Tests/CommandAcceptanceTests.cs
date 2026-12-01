using ForgeFleet.Contracts.Lifecycle;

namespace ForgeFleet.Contracts.Tests;

public sealed class CommandAcceptanceTests
{
    public static TheoryData<AgentCommandType, AgentRunState, bool> AcceptanceMatrix => new()
    {
        // Kill outranks everything except a terminal run. SPEC §9.1 precedence 1.
        { AgentCommandType.Kill, AgentRunState.Running, true },
        { AgentCommandType.Kill, AgentRunState.Finalizing, true },
        { AgentCommandType.Kill, AgentRunState.Finished, false },

        // Consequential commands are rejected once finalization has begun. SPEC §9.1.
        { AgentCommandType.Steer, AgentRunState.Running, true },
        { AgentCommandType.Steer, AgentRunState.Paused, true },
        { AgentCommandType.Steer, AgentRunState.Finalizing, false },
        { AgentCommandType.Steer, AgentRunState.Terminating, false },

        { AgentCommandType.Finalize, AgentRunState.Running, true },
        { AgentCommandType.Finalize, AgentRunState.Finalizing, false },
        { AgentCommandType.Cancel, AgentRunState.Paused, true },
        { AgentCommandType.Cancel, AgentRunState.Pending, false },

        { AgentCommandType.ExtendBudget, AgentRunState.Running, true },
        { AgentCommandType.RequestStatus, AgentRunState.Running, true },
        { AgentCommandType.RequestStatus, AgentRunState.Pending, false },
    };

    [Theory]
    [MemberData(nameof(AcceptanceMatrix))]
    public void CommandAcceptance_FollowsStatePrecedence(AgentCommandType type, AgentRunState state, bool expected)
    {
        var command = new AgentCommand
        {
            CommandId = "cmd-1",
            RunId = "run-1",
            Sequence = 1,
            Type = type,
            ActorId = "owner-1",
            IdempotencyKey = "key-1",
            ExpectedRunVersion = 1,
            CreatedAt = DateTimeOffset.UnixEpoch,
            ExpiresAt = DateTimeOffset.UnixEpoch.AddHours(1),
        };

        Assert.Equal(expected, command.IsAcceptableIn(state));
    }

    [Fact]
    public void ExpiredCommand_IsReportedAsExpired_NotDelivered()
    {
        var now = DateTimeOffset.UnixEpoch.AddHours(2);
        var command = new AgentCommand
        {
            CommandId = "cmd-1",
            RunId = "run-1",
            Sequence = 1,
            Type = AgentCommandType.Steer,
            ActorId = "owner-1",
            IdempotencyKey = "key-1",
            ExpectedRunVersion = 1,
            CreatedAt = DateTimeOffset.UnixEpoch,
            ExpiresAt = DateTimeOffset.UnixEpoch.AddHours(1),
        };

        Assert.True(command.IsExpired(now));
    }
}
