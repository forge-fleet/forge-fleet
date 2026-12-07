namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// The persistence boundary behind <c>/metrics</c>. Every method is a read over a durable table, so the
/// answer does not depend on which instance serves the scrape (AGENTS.md rule 4). SPEC §16.11, §19.2.
/// </summary>
public interface IMetricsStore
{
    /// <summary>
    /// Every metric family this build reports, each computed from the rows that already persist it. An
    /// empty table yields a family with zero-valued series rather than no family, so a dashboard's query
    /// keeps resolving. SPEC §16.11.
    /// </summary>
    Task<IReadOnlyList<MetricFamily>> ReadAsync(CancellationToken cancellationToken);
}
