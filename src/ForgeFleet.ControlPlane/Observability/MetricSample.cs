namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// One Prometheus sample: the label set and the value. Labels are pairs because a series is selected by the
/// whole set, and their order is not significant to Prometheus.
/// </summary>
public sealed record MetricSample(IReadOnlyList<KeyValuePair<string, string>> Labels, double Value);
