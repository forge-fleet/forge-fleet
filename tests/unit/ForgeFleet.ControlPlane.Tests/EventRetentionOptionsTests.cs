using ForgeFleet.Contracts.Events;
using ForgeFleet.ControlPlane.Events;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// Pins the documented retention defaults. The window is policy rather than a constant, so a change to
/// the default is a deliberate edit here and in the ADR, not an accidental one. ADR-0042.
/// </summary>
public sealed class EventRetentionOptionsTests
{
    [Fact]
    public void Defaults_AreTheDocumentedPolicy()
    {
        var options = new EventRetentionOptions();

        Assert.True(options.Enabled);
        Assert.Equal(TimeSpan.FromDays(30), options.Window);
        Assert.Equal(TimeSpan.FromHours(1), options.Interval);
        Assert.Equal(1000, options.MaxEventsPerPass);
        Assert.Equal([AgentEventNames.CredentialRevoked], options.ExemptEventTypes);
    }
}
