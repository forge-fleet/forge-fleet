namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// Configuration for the Control Plane's tracing. The request spans are always produced; what the endpoint
/// gates is *export*. A span pipeline with nowhere to send spans costs a process resources and proves nothing,
/// so an empty endpoint registers no exporter. SPEC §19.2.
/// </summary>
public sealed class ObservabilityOptions
{
    public const string SectionName = "ControlPlane:Observability";

    /// <summary>
    /// The OTLP/HTTP collector URL. Empty disables export; a non-empty value must be an absolute URL, or
    /// startup fails rather than silently leaving tracing off for a value that looks configured.
    /// The attributes a span carries are the
    /// <see cref="ForgeFleet.Contracts.Observability.ObservabilityAttributes"/> allowlist and nothing else.
    /// SPEC §16.11, §16.3, §19.2.
    /// </summary>
    public string? OtlpEndpoint { get; set; }

    /// <summary>
    /// Empty means "tracing off"; a non-empty value must be an absolute <c>http</c>/<c>https</c> URL. The
    /// scheme is required, not merely absoluteness: <c>Uri</c> parses <c>collector:4318</c> as an absolute URI
    /// with scheme <c>collector</c>, which no OTLP/HTTP exporter can use. A rejected value fails startup in
    /// <see cref="ObservabilityRegistration"/>. SPEC §16.3, §19.2.
    /// </summary>
    public static bool IsValid(ObservabilityOptions options) =>
        string.IsNullOrWhiteSpace(options.OtlpEndpoint)
        || (Uri.TryCreate(options.OtlpEndpoint, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps));
}
