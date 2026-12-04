using ForgeFleet.Contracts.Events;

namespace ForgeFleet.Contracts.Tests;

public sealed class AgentEventTests
{
    private static AgentEvent Create(AgentEventSource source) => new()
    {
        EventId = "evt-1",
        RunId = "run-1",
        Sequence = 1,
        Type = AgentEventNames.RunStarted,
        Source = source,
        OccurredAt = DateTimeOffset.UnixEpoch,
    };

    [Theory]
    [InlineData(AgentEventSource.Observed, true)]
    [InlineData(AgentEventSource.SelfReported, false)]
    public void IsAuthoritative_SeparatesObservationFromAnAgentsClaim(AgentEventSource source, bool expected)
    {
        // A consumer must be able to reject a self-reported claim as proof of state, which is the
        // distinction SPEC §11.4 draws and the forged-status failure mode in §16.12 relies on.
        Assert.Equal(expected, Create(source).IsAuthoritative);
    }

    [Fact]
    public void Payload_IsOptional()
    {
        Assert.Null(Create(AgentEventSource.Observed).Payload);
    }
}
