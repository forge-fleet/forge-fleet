namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// The Prometheus metric types this service emits. The type is part of a metric's contract: a scraper
/// treats a `_total` counter as monotonic and takes a rate over it, so emitting a value that can go down
/// under that name would make every rate wrong. SPEC §19.2.
/// </summary>
public enum MetricType
{
    /// <summary>A value that can go up or down between scrapes.</summary>
    Gauge,

    /// <summary>A monotonic total; it is only ever incremented.</summary>
    Counter,
}
