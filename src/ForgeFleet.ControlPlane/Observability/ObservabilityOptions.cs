namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// Configuration for the Control Plane's tracing. Tracing is off unless an OTLP endpoint is configured:
/// a span pipeline with nowhere to send spans costs a process resources and proves nothing, so the
/// endpoint's presence is what turns it on. SPEC §19.2.
/// </summary>
public sealed class ObservabilityOptions
{
    public const string SectionName = "ControlPlane:Observability";

    /// <summary>
    /// The OTLP/HTTP collector base URL. Empty disables export; setting it turns tracing on. The
    /// attributes a span carries are the <see cref="ForgeFleet.Contracts.Observability.ObservabilityAttributes"/>
    /// allowlist and nothing else. SPEC §16.11, §19.2.
    /// </summary>
    public string? OtlpEndpoint { get; set; }
}
