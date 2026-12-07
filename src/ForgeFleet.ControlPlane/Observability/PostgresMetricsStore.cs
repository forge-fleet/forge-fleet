using System.Globalization;
using ForgeFleet.Contracts.Lifecycle;
using ForgeFleet.Contracts.Observability;
using ForgeFleet.ControlPlane.Persistence;
using Microsoft.EntityFrameworkCore;

namespace ForgeFleet.ControlPlane.Observability;

/// <summary>
/// Computes every metric from a durable table on each read. There is no counter object and no in-process
/// cache: two Control Plane instances behind one load balancer must report the same number, and a field on
/// a singleton or a <c>static</c> would make the answer depend on which instance served the scrape
/// (AGENTS.md rule 4). SPEC §16.11, §19.2.
/// </summary>
/// <remarks>
/// Every aggregate below is a <c>GROUP BY</c> over rows the writers already persist, so the value is
/// derived rather than incremented — a restart, a second instance, or a rolled-back transaction changes
/// nothing about what the next scrape reports.
/// </remarks>
public sealed class PostgresMetricsStore(ControlPlaneDbContext db) : IMetricsStore
{
    /// <summary>
    /// The cumulative upper bounds, in seconds, the cleanup-lag buckets are cut at. Fixed, so the family
    /// keeps a constant number of series however many runs finish. ADR-0037.
    /// </summary>
    private static readonly double[] CleanupLagBoundsSeconds = [60, 300, 900, 3600];

    public async Task<IReadOnlyList<MetricFamily>> ReadAsync(CancellationToken cancellationToken) =>
    [
        await RunsAsync(cancellationToken),
        await CommandDeliveriesAsync(cancellationToken),
        await LeaseEndsAsync(cancellationToken),
        await CleanupStatusesAsync(cancellationToken),
        await CleanupLagAsync(cancellationToken),
        await EventsRecordedAsync(cancellationToken),
    ];

    private async Task<MetricFamily> RunsAsync(CancellationToken cancellationToken)
    {
        // Every state gets a series even when empty, so a dashboard's "runs in state X" never disappears
        // because the last one left. SPEC §11.2.
        var counts = await db.AgentRuns
            .AsNoTracking()
            .GroupBy(r => r.State)
            .Select(g => new { State = g.Key, Count = g.LongCount() })
            .ToListAsync(cancellationToken);

        var byState = counts.ToDictionary(c => c.State, c => c.Count);
        var samples = Enum.GetValues<AgentRunState>()
            .Select(state => new MetricSample(
                [Label(ObservabilityAttributes.State, state.ToString())],
                byState.GetValueOrDefault(state)))
            .ToList();

        return new MetricFamily(
            MetricNames.Runs,
            MetricType.Gauge,
            "Agent runs currently in each lifecycle state (SPEC 11.2).",
            samples);
    }

    private async Task<MetricFamily> CommandDeliveriesAsync(CancellationToken cancellationToken)
    {
        // A command has one delivery row per claiming epoch, so counting rows would count a re-delivered
        // command twice and keep an earlier epoch's Failed row after a later epoch reached Applied. The
        // latest epoch per command is the command's current status — the same rule the command list
        // follows — so this counts commands, not delivery rows. SPEC §12.3, ADR-0022, ADR-0036.
        var statuses = await db.CommandDeliveries
            .AsNoTracking()
            .Where(d => d.LeaseEpoch == db.CommandDeliveries
                .Where(other => other.CommandId == d.CommandId)
                .Max(other => other.LeaseEpoch))
            .Select(d => d.Status)
            .ToListAsync(cancellationToken);

        var counts = statuses
            .GroupBy(status => status)
            .Select(g => new { Status = g.Key, Count = g.LongCount() })
            .ToList();

        var byStatus = counts.ToDictionary(c => c.Status, c => c.Count);
        var samples = Enum.GetValues<CommandDeliveryStatus>()
            .Select(status => new MetricSample(
                [Label(ObservabilityAttributes.DeliveryStatus, status.ToString())],
                byStatus.GetValueOrDefault(status)))
            .ToList();

        return new MetricFamily(
            MetricNames.CommandDeliveries,
            MetricType.Gauge,
            "Command delivery rows in each delivery status (SPEC 12.3, 16.4).",
            samples);
    }

    private async Task<MetricFamily> LeaseEndsAsync(CancellationToken cancellationToken)
    {
        // The store writes EndedAt = ExpiresAt for an expiry and the release instant for a release, so the
        // two are distinguishable without a second column. An operator release must not be counted as an
        // expiry — that is the difference between "work stopped on its own" and "someone stopped it".
        // SPEC §16.11, §19.2, ADR-0021.
        var ended = await db.Leases
            .AsNoTracking()
            .Where(l => l.EndedAt != null)
            .Select(l => new { l.EndedAt, l.ExpiresAt })
            .ToListAsync(cancellationToken);

        // The classification is the Contracts rule, not a second copy of the equality here: an expiry and a
        // release must be read the same way by the metric and by any other caller. ADR-0021, ADR-0037.
        var reasons = ended
            .Select(l => LeaseEndReasons.FromTimestamps(l.EndedAt, l.ExpiresAt))
            .ToList();

        var expired = reasons.LongCount(r => r == LeaseEndReasons.Expired);
        var released = reasons.LongCount(r => r == LeaseEndReasons.Released);

        return new MetricFamily(
            MetricNames.LeaseEnds,
            MetricType.Counter,
            "Leases that have ended, split by whether the expiry was noticed or a holder released it (ADR-0021).",
            [
                new MetricSample([Label(ObservabilityAttributes.LeaseEndReason, LeaseEndReasons.Expired)], expired),
                new MetricSample([Label(ObservabilityAttributes.LeaseEndReason, LeaseEndReasons.Released)], released),
            ]);
    }

    private async Task<MetricFamily> CleanupStatusesAsync(CancellationToken cancellationToken)
    {
        var counts = await db.AgentRuns
            .AsNoTracking()
            .Where(r => r.State == AgentRunState.Finished)
            .GroupBy(r => r.CleanupStatus)
            .Select(g => new { Status = g.Key, Count = g.LongCount() })
            .ToListAsync(cancellationToken);

        var byStatus = counts.ToDictionary(c => c.Status, c => c.Count);
        var samples = Enum.GetValues<CleanupStatus>()
            .Select(status => new MetricSample(
                [Label(ObservabilityAttributes.CleanupStatus, status.ToString())],
                byStatus.GetValueOrDefault(status)))
            .ToList();

        return new MetricFamily(
            MetricNames.CleanupStatuses,
            MetricType.Gauge,
            "Finished runs by cleanup status; a run whose reclaim has not completed stays out of Succeeded (LC-13).",
            samples);
    }

    private async Task<MetricFamily> CleanupLagAsync(CancellationToken cancellationToken)
    {
        // Only a run whose cleanup actually completed is measured. A run whose cleanup is Pending, InProgress,
        // or Failed has no CleanupCompletedAt, so it contributes nothing to any bucket or to the count —
        // rendering "not yet measured" as "instantaneous" is exactly the false number this avoids.
        //
        // The lags are aggregated into fixed cumulative buckets rather than labelled by run id: one series
        // per run would grow without bound as agent_runs accumulates, which is neither a bounded label set
        // nor an aggregate a dashboard can consume. SPEC §16.11, §19.2, LC-13.
        var completed = await db.AgentRuns
            .AsNoTracking()
            .Where(r => r.CleanupCompletedAt != null && r.FinishedAt != null)
            .Select(r => new { r.FinishedAt, r.CleanupCompletedAt })
            .ToListAsync(cancellationToken);

        // The measurement is the Contracts rule, so the metric and any other reader compute the lag the
        // same way. ADR-0037.
        var lags = completed
            .Select(r => AgentRun.CleanupLagBetween(r.FinishedAt, r.CleanupCompletedAt))
            .OfType<TimeSpan>()
            .Select(lag => lag.TotalSeconds)
            .ToList();

        var samples = new List<MetricSample>(CleanupLagBoundsSeconds.Length + 3);
        foreach (var bound in CleanupLagBoundsSeconds)
        {
            samples.Add(new MetricSample(
                [new KeyValuePair<string, string>("le", bound.ToString("0", CultureInfo.InvariantCulture))],
                lags.Count(seconds => seconds <= bound),
                Suffix: "_bucket"));
        }

        samples.Add(new MetricSample(
            [new KeyValuePair<string, string>("le", "+Inf")],
            lags.Count,
            Suffix: "_bucket"));

        // A histogram's sum and count describe the same measured set: sum of the seconds and how many runs
        // were measured at all, so a consumer can compute an average without re-reading the buckets.
        samples.Add(new MetricSample([], lags.Sum(seconds => seconds), Suffix: "_sum"));
        samples.Add(new MetricSample([], lags.Count, Suffix: "_count"));

        return new MetricFamily(
            MetricNames.CleanupLag,
            MetricType.Histogram,
            "Runs whose cleanup completed within each cumulative lag bucket in seconds; an unfinished reclaim is in no bucket (LC-13).",
            samples);
    }

    private async Task<MetricFamily> EventsRecordedAsync(CancellationToken cancellationToken)
    {
        // A durable total, not a window: #54 may delete event rows, so a rate over a time window would not
        // be honest, while "how many rows the log holds now" is. SPEC §16.11, ADR-0023.
        var total = await db.AgentEvents.AsNoTracking().LongCountAsync(cancellationToken);

        return new MetricFamily(
            MetricNames.EventsRecorded,
            MetricType.Gauge,
            "Agent event rows the durable log currently holds (ADR-0023); a total, not a windowed rate.",
            [new MetricSample([], total)]);
    }

    private static KeyValuePair<string, string> Label(ObservabilityAttribute attribute, string value) =>
        new(attribute.Label, value);
}
