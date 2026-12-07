using ForgeFleet.ControlPlane.Observability;

namespace ForgeFleet.ControlPlane.Tests;

/// <summary>
/// The OTLP endpoint is either empty (tracing off) or an absolute URL. A value that is neither is refused at
/// startup rather than silently leaving tracing off for a configuration the operator believes works — the
/// "no silent substitution" rule of SPEC §16.3. The registration throws on the value it receives, and this
/// pins the predicate it uses. SPEC §16.11, §19.2.
/// </summary>
public sealed class ObservabilityOptionsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AnEmptyEndpoint_IsValid_AndMeansTracingOff(string? endpoint)
    {
        Assert.True(ObservabilityOptions.IsValid(new ObservabilityOptions { OtlpEndpoint = endpoint }));
    }

    [Theory]
    [InlineData("http://collector:4318")]
    [InlineData("https://collector.example.com/v1/traces")]
    public void AnAbsoluteEndpoint_IsValid(string endpoint)
    {
        Assert.True(ObservabilityOptions.IsValid(new ObservabilityOptions { OtlpEndpoint = endpoint }));
    }

    [Theory]
    [InlineData("localhost:4318/v1/traces")]
    [InlineData("not-a-url")]
    [InlineData("collector:4318")]
    public void AMalformedEndpoint_IsRefused(string endpoint)
    {
        // A value with no scheme is neither "off" nor usable; treating it as "off" would hide the typo.
        Assert.False(ObservabilityOptions.IsValid(new ObservabilityOptions { OtlpEndpoint = endpoint }));
    }

    [Fact]
    public void RegisteringAMalformedEndpoint_Throws()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddControlPlaneObservability(new ObservabilityOptions { OtlpEndpoint = "localhost:4318" }));

        Assert.Contains("OtlpEndpoint", exception.Message, StringComparison.Ordinal);
    }
}
