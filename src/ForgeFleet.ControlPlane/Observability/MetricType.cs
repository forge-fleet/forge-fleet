namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// The Prometheus metric types this service emits. The type is part of a metric's contract: a scraper
/// treats a `_total` counter as monotonic and takes a rate over it, and reads a histogram's `_bucket`
/// lines as cumulative counts, so emitting a value under the wrong type would make every rate or
/// quantile over it wrong. SPEC §19.2.
/// </summary>
public enum MetricType
{
    /// <summary>A value that can go up or down between scrapes.</summary>
    Gauge,

    /// <summary>A monotonic total; it is only ever incremented.</summary>
    Counter,

    /// <summary>
    /// A distribution: <c>_bucket</c> lines with cumulative counts, a <c>_sum</c>, and a <c>_count</c>.
    /// Used where a per-item series would grow without bound, so the family keeps a constant shape.
    /// </summary>
    Histogram,
}
