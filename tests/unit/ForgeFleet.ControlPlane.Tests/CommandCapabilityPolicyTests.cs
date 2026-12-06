using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.ControlPlane.Authorization;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The capability table in [ADR-0031](../../../docs/adr/0031-capabilities-as-authorization-policies.md)
/// is a closed mapping: every command type this build defines names a capability, and every named
/// capability is one the platform registers as a policy. A type added without a row would be refused by
/// the middleware, so this test is what makes that omission loud in review rather than at runtime.
/// </summary>
public sealed class CommandCapabilityPolicyTests
{
    private readonly CommandCapabilityPolicy _policy = new();

    [Fact]
    public void EveryDefinedCommandType_HasACapabilityThatIsARegisteredPolicy()
    {
        foreach (var type in Enum.GetValues<AgentCommandType>())
        {
            var capability = _policy.RequiredCapability(type);
            Assert.NotNull(capability);
            Assert.Contains(capability, ControlPlaneCapabilities.All, StringComparer.Ordinal);
        }
    }

    [Theory]
    [InlineData(AgentCommandType.Steer, ControlPlaneCapabilities.Steer)]
    [InlineData(AgentCommandType.Pause, ControlPlaneCapabilities.Steer)]
    [InlineData(AgentCommandType.Resume, ControlPlaneCapabilities.Steer)]
    [InlineData(AgentCommandType.RequestStatus, ControlPlaneCapabilities.Steer)]
    [InlineData(AgentCommandType.Checkpoint, ControlPlaneCapabilities.Checkpoint)]
    [InlineData(AgentCommandType.ExtendBudget, ControlPlaneCapabilities.Budget)]
    [InlineData(AgentCommandType.Finalize, ControlPlaneCapabilities.Finalize)]
    [InlineData(AgentCommandType.Cancel, ControlPlaneCapabilities.Finalize)]
    [InlineData(AgentCommandType.Kill, ControlPlaneCapabilities.Kill)]
    public void CommandType_RequiresTheDocumentedCapability(AgentCommandType type, string capability) =>
        Assert.Equal(capability, _policy.RequiredCapability(type));

    [Fact]
    public void UndefinedCommandType_HasNoPolicy_SoTheMiddlewareRefusesIt()
    {
        var undefined = (AgentCommandType)(-1);
        Assert.False(Enum.IsDefined(undefined));
        Assert.Null(_policy.RequiredCapability(undefined));
    }
}
