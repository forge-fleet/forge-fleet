using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Contracts.Tests;

public sealed class RuntimeCredentialRenderingTests
{
    [Fact]
    public void AgentTask_NeverRendersEitherCredential()
    {
        var task = new AgentTask
        {
            RunId = 7,
            TaskId = 11,
            AttemptId = "attempt-1",
            RequirementsRevision = 3,
            RepositoryUrl = "https://example.test/repo.git",
            Branch = "task/110",
            Instruction = "steer me",
            AttemptToken = "attempt-token-value",
            SteerKey = "steer-key-value",
        };

        var rendered = task.ToString();

        Assert.DoesNotContain("attempt-token-value", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("steer-key-value", rendered, StringComparison.Ordinal);
        Assert.Contains("attemptToken=present", rendered, StringComparison.Ordinal);
        Assert.Contains("steerKey=present", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentRunAssignment_NeverRendersEitherCredential()
    {
        var assignment = new AgentRunAssignment
        {
            RunId = 7,
            TaskId = 11,
            AttemptId = "attempt-1",
            LeaseEpoch = 5,
            RequirementsRevision = 3,
            RepositoryUrl = "https://example.test/repo.git",
            Branch = "task/110",
            Instruction = "steer me",
            AttemptToken = "attempt-token-value",
            SteerKey = "steer-key-value",
        };

        var rendered = assignment.ToString();

        Assert.DoesNotContain("attempt-token-value", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("steer-key-value", rendered, StringComparison.Ordinal);
        Assert.Contains("attemptToken=present", rendered, StringComparison.Ordinal);
        Assert.Contains("steerKey=present", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentInstruction_NeverRendersTheSteerKey()
    {
        var instruction = new AgentInstruction(
            "steer me",
            DeliveryMode.Immediate,
            "operator",
            "steer-key-value");

        var rendered = instruction.ToString();

        Assert.DoesNotContain("steer-key-value", rendered, StringComparison.Ordinal);
        Assert.Contains("steerKey=present", rendered, StringComparison.Ordinal);
    }
}
