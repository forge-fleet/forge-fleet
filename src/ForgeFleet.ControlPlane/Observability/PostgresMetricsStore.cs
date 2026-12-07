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
/// Every aggregate below is counted in the database over rows the writers already persist, so the value is
/// derived rather than incremented — a restart, a second instance, or a rolled-back transaction changes
/// nothing about what the next scrape reports. Each family is one statement (`GROUP BY` or
/// `COUNT(*) FILTER`) so a scrape never issues a query per bucket. The predicates that filter to a small subset
/// are backed by partial indexes and the grouping families by a composite `(State, CleanupStatus)`; the one
/// family that is O(rows) — the event count — is stated as such in docs/observability.md rather than implied
/// away. SPEC §16.11, §19.2, ADR-0037.
/// </remarks>
public sealed class PostgresMetricsStore(ControlPlaneDbContext db, TimeProvider timeProvider) : IMetricsStore
{
    public async Task<IReadOnlyList<MetricFamily>> ReadAsync(CancellationToken cancellationToken) =>
    [
        await RunsAsync(cancellationToken),
        await QueueAgeAsync(cancellationToken),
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

    private async Task<MetricFamily> QueueAgeAsync(CancellationToken cancellationToken)
    {
        // The age of the oldest Pending run: now minus the earliest CreatedAt among Pending runs, and 0 when
        // nothing is queued. SPEC §19.2 names queue age, and CreatedAt is the instant the row was created, so
        // no column is added. It is deliberately "age of the oldest Pending run" rather than "time waited for
        // a worker": a lease that ended before work began requeues the same run (ADR-0021) without moving
        // CreatedAt, so a requeued run's age includes its failed attempt. That is bounded by the lease
        // duration and is stated here rather than presented as an exact queue wait.
        var now = timeProvider.GetUtcNow();
        var oldest = await db.AgentRuns
            .AsNoTracking()
            .Where(r => r.State == AgentRunState.Pending)
            .OrderBy(r => r.CreatedAt)
            .Select(r => (DateTimeOffset?)r.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        var age = oldest is { } createdAt && now > createdAt ? (now - createdAt).TotalSeconds : 0;

        return new MetricFamily(
            MetricNames.QueueAge,
            MetricType.Gauge,
            "Age in seconds of the oldest Pending run; 0 when the queue is empty (SPEC 19.2).",
            [new MetricSample([], age)]);
    }

    private async Task<MetricFamily> CommandDeliveriesAsync(CancellationToken cancellationToken)
    {
        // The effective status of a command is its latest-epoch delivery row, and the command row's own
        // status when no delivery row exists — the same projection GET /v1/agent-runs/{id}/commands uses
        // (ADR-0036). Reading command_deliveries alone would omit every command no worker has pulled, so the
        // Accepted series would be structurally 0 and the alert for a dead worker would never fire.
        // SPEC §12.3, ADR-0022, ADR-0036.
        var byStatus = await db.Commands
            .AsNoTracking()
            .GroupBy(command => db.CommandDeliveries
                .Where(delivery => delivery.CommandId == command.CommandId)
                .OrderByDescending(delivery => delivery.LeaseEpoch)
                .Select(delivery => (CommandDeliveryStatus?)delivery.Status)
                .FirstOrDefault() ?? command.Status)
            .Select(group => new { Status = group.Key, Count = group.LongCount() })
            .ToListAsync(cancellationToken);

        var counts = byStatus.ToDictionary(c => c.Status, c => c.Count);
        var samples = Enum.GetValues<CommandDeliveryStatus>()
            .Select(status => new MetricSample(
                [Label(ObservabilityAttributes.DeliveryStatus, status.ToString())],
                counts.GetValueOrDefault(status)))
            .ToList();

        return new MetricFamily(
            MetricNames.CommandDeliveries,
            MetricType.Gauge,
            "Commands in each effective delivery status, counting a command once at its latest epoch (SPEC 12.3, 16.4).",
            samples);
    }

    private async Task<MetricFamily> LeaseEndsAsync(CancellationToken cancellationToken)
    {
        // The store writes EndedAt = ExpiresAt for an expiry and the release instant for a release, so the
        // two are distinguishable without a second column: an expiry is work that stopped on its own, a
        // release is work stopped on purpose. SPEC §16.11, §19.2, ADR-0021.
        //
        // One statement with COUNT(*) FILTER, so the family is a single indexed scan rather than two, and the
        // equality is the SQL restatement of LeaseEndReasons (a GROUP BY cannot call a C# predicate).
        // A test pins the restatement to the Contracts rule. ADR-0037.
        var counts = await db.Database
            .SqlQuery<LeaseEndCounts>($"""
                SELECT
                    COUNT(*) FILTER (WHERE l."EndedAt" = l."ExpiresAt")::bigint AS "Expired",
                    COUNT(*) FILTER (WHERE l."EndedAt" <> l."ExpiresAt")::bigint AS "Released"
                FROM control_plane.leases l
                WHERE l."EndedAt" IS NOT NULL
                """)
            .SingleAsync(cancellationToken);

        return new MetricFamily(
            MetricNames.LeaseEnds,
            MetricType.Counter,
            "Leases that have ended, split by whether the expiry was noticed or a holder released it (ADR-0021).",
            [
                new MetricSample([Label(ObservabilityAttributes.LeaseEndReason, LeaseEndReasons.Expired)], counts.Expired),
                new MetricSample([Label(ObservabilityAttributes.LeaseEndReason, LeaseEndReasons.Released)], counts.Released),
            ]);
    }

    /// <summary>The two <c>COUNT(*) FILTER</c> results of one lease scan.</summary>
    [SuppressMessage(
        "Major Code Smell",
        "S1144:Unused private types or members should be removed",
        Justification = "EF Core assigns these from the projected columns of the SQL query.")]
    private sealed class LeaseEndCounts
    {
        public long Expired { get; set; }

        public long Released { get; set; }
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
        //
        // One statement returns the bounds with their counts, so the bucket label is the bound the database
        // counted against — there is no second list of literals in C# that could drift from the SQL. The
        // predicate is the SQL restatement of AgentRun.CleanupLag (completed at or after the finish).
        // ADR-0037.
        var buckets = await db.Database
            .SqlQuery<CleanupLagBucket>($"""
                WITH measured AS (
                    SELECT EXTRACT(EPOCH FROM (r."CleanupCompletedAt" - r."FinishedAt")) AS seconds
                    FROM control_plane.agent_runs r
                    WHERE r."CleanupCompletedAt" IS NOT NULL
                        AND r."FinishedAt" IS NOT NULL
                        AND r."CleanupCompletedAt" >= r."FinishedAt"
                ),
                bounds(bound) AS (VALUES (60.0), (300.0), (900.0), (3600.0))
                SELECT
                    b.bound::double precision AS "Bound",
                    COUNT(m.seconds)::bigint AS "Count",
                    (SELECT COUNT(*) FROM measured)::bigint AS "Total",
                    (SELECT COALESCE(SUM(seconds), 0) FROM measured)::double precision AS "TotalSeconds"
                FROM bounds b
                LEFT JOIN measured m ON m.seconds <= b.bound
                GROUP BY b.bound
                ORDER BY b.bound
                """)
            .ToListAsync(cancellationToken);

        // An empty bounds list would mean the SQL and this method disagree; the query always yields one row
        // per bound, so a missing row is a fault rather than an empty family.
        if (buckets.Count == 0)
        {
            throw new InvalidOperationException("The cleanup-lag query returned no buckets.");
        }

        var total = buckets[0].Total;
        var totalSeconds = buckets[0].TotalSeconds;

        var samples = new List<MetricSample>(buckets.Count + 3);
        foreach (var bucket in buckets)
        {
            samples.Add(new MetricSample(
                [new KeyValuePair<string, string>("le", bucket.Bound.ToString("0", CultureInfo.InvariantCulture))],
                bucket.Count,
                Suffix: "_bucket"));
        }

        samples.Add(new MetricSample(
            [new KeyValuePair<string, string>("le", "+Inf")],
            total,
            Suffix: "_bucket"));

        // A histogram's sum and count describe the same measured set: sum of the seconds and how many runs
        // were measured at all, so a consumer can compute an average without re-reading the buckets.
        samples.Add(new MetricSample([], totalSeconds, Suffix: "_sum"));
        samples.Add(new MetricSample([], total, Suffix: "_count"));

        return new MetricFamily(
            MetricNames.CleanupLag,
            MetricType.Histogram,
            "Runs whose cleanup completed within each cumulative lag bucket in seconds; an unfinished reclaim is in no bucket (LC-13).",
            samples);
    }

    /// <summary>
    /// One row of the cleanup-lag statement: a cumulative upper bound, the runs at or under it, and the total
    /// and sum repeated on every row so one statement yields the whole histogram.
    /// </summary>
    [SuppressMessage(
        "Major Code Smell",
        "S1144:Unused private types or members should be removed",
        Justification = "EF Core assigns these from the projected columns of the SQL query.")]
    private sealed class CleanupLagBucket
    {
        public double Bound { get; set; }

        public long Count { get; set; }

        public long Total { get; set; }

        public double TotalSeconds { get; set; }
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
