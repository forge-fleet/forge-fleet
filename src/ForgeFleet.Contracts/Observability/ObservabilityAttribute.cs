namespace ForgeFleet.Contracts.Observability;

/// <summary>
/// One correlation dimension that telemetry may carry, as both the span attribute key and the
/// Prometheus label name. Keeping the pair in one value is what stops an attribute from being added
/// to a span and forgotten on a metric (or the reverse): a writer reads the allowlist rather than
/// spelling a key by hand. SPEC §16.11, §19.2.
/// </summary>
/// <remarks>
/// Nothing outside <see cref="ObservabilityAttributes.All"/> may be emitted as telemetry. An access
/// token, a prompt, or a full event payload is never one of these values — §16.11 forbids putting them
/// in logs, and the same rule governs traces. The <see cref="Key"/> is dotted because that is the
/// OpenTelemetry convention; <see cref="Label"/> is snake_case because that is Prometheus's.
/// </remarks>
/// <param name="Key">The span attribute key.</param>
/// <param name="Label">The metric label name carrying the same dimension.</param>
public sealed record ObservabilityAttribute(string Key, string Label);
