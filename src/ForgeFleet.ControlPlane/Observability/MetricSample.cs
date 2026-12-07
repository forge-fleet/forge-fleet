namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// One Prometheus sample: the label set, the value, and — for a histogram — which of the family's suffixes
/// this line carries (<c>_bucket</c>, <c>_sum</c>, <c>_count</c>). Labels are pairs because a series is
/// selected by the whole set, and their order is not significant to Prometheus.
/// </summary>
/// <param name="Labels">The label set; a histogram bucket carries <c>le</c>.</param>
/// <param name="Value">The sample's value.</param>
/// <param name="Suffix">The histogram suffix, or <see langword="null"/> for a single-valued family.</param>
public sealed record MetricSample(
    IReadOnlyList<KeyValuePair<string, string>> Labels,
    double Value,
    string? Suffix = null);
