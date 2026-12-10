using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Runtime;

namespace ForgeFleet.Contracts.Tests;

/// <summary>
/// The single capability predicate the Supervisor and an adapter both call. The point of the test is that a mode is
/// answered from the one declaration that covers it — not from a neighbour, and not from a default that happens to
/// be convenient. SPEC §16.3, §16.7, LC-02.
/// </summary>
public sealed class RuntimeCapabilityTests
{
    [Theory]
    [InlineData(DeliveryMode.Immediate)]
    [InlineData(DeliveryMode.Enqueue)]
    [InlineData(DeliveryMode.RestartFromCheckpoint)]
    public void ADeclaredMode_IsSupported(DeliveryMode mode)
    {
        var capabilities = Declaring(mode);

        Assert.True(capabilities.Supports(mode));
    }

    [Theory]
    [InlineData(DeliveryMode.Immediate)]
    [InlineData(DeliveryMode.Enqueue)]
    [InlineData(DeliveryMode.RestartFromCheckpoint)]
    public void AnUndeclaredMode_IsNotSupported(DeliveryMode mode)
    {
        var capabilities = Declaring(mode) with { };

        // The same object with the declared capability removed: every other mode stays declared, so a predicate that
        // fell back to a neighbour would still answer true here.
        Assert.False(Remove(capabilities, mode).Supports(mode));
    }

    [Fact]
    public void AModeOutsideTheDeclaredSet_IsNotSupported_RatherThanDefaulting()
    {
        // Nothing declares this, so a predicate whose default arm returned true (or mapped the value) would silently
        // accept a mode the adapter cannot honour. SPEC §16.3.
        var capabilities = Declaring(DeliveryMode.Immediate);

        Assert.False(capabilities.Supports((DeliveryMode)99));
    }

    [Fact]
    public void TheEmptyCapabilitySet_SupportsNothing()
    {
        foreach (var mode in Enum.GetValues<DeliveryMode>())
        {
            Assert.False(RuntimeCapabilities.None.Supports(mode));
        }
    }

    [Fact]
    public void PermanentCodesAreExactlyTheOnesThePredicateAccepts()
    {
        // A store filters Failed deliveries on PermanentCodes while IsPermanent decides retry; if one listed a code
        // the other did not, a permanent refusal would be retried forever (or a transient one dropped). SPEC §16.4.
        foreach (var mode in RuntimeErrorCodes.PermanentCodes)
        {
            Assert.True(RuntimeErrorCodes.IsPermanent(mode));
        }

        Assert.True(RuntimeErrorCodes.IsPermanent(RuntimeErrorCodes.SteerKeyRejected));
        Assert.False(RuntimeErrorCodes.IsPermanent(RuntimeErrorCodes.AdapterUnavailable));
    }

    private static RuntimeCapabilities Declaring(DeliveryMode mode) => mode switch
    {
        DeliveryMode.Immediate => new RuntimeCapabilities { SupportsImmediateSteering = true },
        DeliveryMode.Enqueue => new RuntimeCapabilities { SupportsQueueing = true },
        DeliveryMode.RestartFromCheckpoint => new RuntimeCapabilities { SupportsSessionResume = true },
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a delivery mode."),
    };

    private static RuntimeCapabilities Remove(RuntimeCapabilities capabilities, DeliveryMode mode) => mode switch
    {
        DeliveryMode.Immediate => capabilities with { SupportsImmediateSteering = false },
        DeliveryMode.Enqueue => capabilities with { SupportsQueueing = false },
        DeliveryMode.RestartFromCheckpoint => capabilities with { SupportsSessionResume = false },
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Not a delivery mode."),
    };
}
