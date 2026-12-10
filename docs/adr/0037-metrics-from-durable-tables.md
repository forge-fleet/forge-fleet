# ADR-0037: Metrics are derived from durable tables; one attribute allowlist serves metrics and traces

|                  |                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| ---------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC)                                                                                                                                                                                                                                                                                                                                                                                                                                                                                       |
| **Date**         | 2026-12-07                                                                                                                                                                                                                                                                                                                                                                                                                                                                                           |
| **Spec**         | [§16.11 Events and observability](../../SPEC.md#1611-events-and-observability) · [§19.2 Observability and operations](../../SPEC.md#192-observability-and-operations)                                                                                                                                                                                                                                                                                                                                |
| **Related**      | [ADR-0011](0011-stateless-services-and-grant-persistence.md) stateless services · [ADR-0021](0021-lease-lifecycle-and-expiry.md) lease expiry writes `EndedAt = ExpiresAt` · [ADR-0023](0023-durable-agent-event-log.md) the event log · [ADR-0031](0031-capabilities-as-authorization-policies.md) capabilities are policies · [ADR-0033](0033-worker-list-is-a-platform-wide-read.md) the sibling platform-wide read · [ADR-0042](0042-event-retention-by-run-age.md) event retention |
| **Verification** | [MetricsEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/MetricsEndpointTests.cs) · [ObservabilityActivityTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/ObservabilityActivityTests.cs) · [ObservabilityEndpointTracingTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/ObservabilityEndpointTracingTests.cs) · [CleanupAndLeaseTelemetryTests](../../tests/unit/ForgeFleet.Contracts.Tests/CleanupAndLeaseTelemetryTests.cs)                                               |

## Context

[§16.11](../../SPEC.md#1611-events-and-observability) and
[§19.2](../../SPEC.md#192-observability-and-operations) name the counters and traces a status view shows.
Two constraints shape how they are produced:

- **A Control Plane may run as several instances** (AGENTS.md rule 4). A counter held in a field, a `static`,
  or an `IMemoryCache` would make a scrape's answer depend on which instance served it, and two instances
  would disagree.
- **Some counters a status view shows cannot be answered from today's schema.** Cleanup lag has no timestamp
  (`agent_runs` carried `CleanupStatus` and nothing saying when it changed); a windowed event count is
  undermined by retention ([#54](https://github.com/forge-fleet/forge-fleet/issues/54)), which may delete
  rows.

## Decision

### Every metric is counted in the database over a durable table, read per scrape

[`PostgresMetricsStore`](../../src/ForgeFleet.ControlPlane/Observability/PostgresMetricsStore.cs) computes
each family on every `GET /metrics` from `commands`, `command_deliveries`, `agent_runs`, `leases`, and
`agent_events`, using one statement per family — `GROUP BY` or `COUNT(*) FILTER` — so no family issues a query per bucket and
none materializes a result set. The predicates that filter to a small subset are covered by the partial
indexes the migrations declare; the two grouping families use a composite `(State, CleanupStatus)`, and the
`events_recorded` row count remains O(rows) now that event retention bounds `agent_events` ([ADR-0042](0042-event-retention-by-run-age.md)) — a cost
[docs/observability.md](../observability.md) states rather than implies away.
Nothing is incremented in-process, so a restart, a second instance, or a rolled-back transaction changes
nothing about the next scrape — and
[MetricsEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/MetricsEndpointTests.cs) reads the same
body from two hosts against one database to prove the durable families agree. Queue age is excluded from that
equality: it is `now − min(CreatedAt)` and therefore relative to the scraping host's clock, so two hosts with
skewed clocks legitimately differ, and it has its own test.

The exposition is written by
[`PrometheusTextWriter`](../../src/ForgeFleet.ControlPlane/Observability/PrometheusTextWriter.cs) rather than
pulled from the OpenTelemetry Prometheus exporter, which is only published as a prerelease at the pinned
OpenTelemetry line. The hand-written writer keeps a stable, testable body and avoids a `-beta` dependency in
`Directory.Packages.props`; the metric names and types are the contract, not the mechanism that renders them.

### A lease expiry is distinguishable from a release without a new column

The lease store already writes `EndedAt = ExpiresAt` for an expiry and the release instant for a release
([ADR-0021](0021-lease-lifecycle-and-expiry.md)). The metric keeps two series — an expiry is work that stopped
on its own, a release is work stopped on purpose. The metric restates the equality in SQL (`COUNT(*) FILTER`) because a
`GROUP BY` cannot call a C# predicate, and `LeaseEndReasons` remains the documented rule a test pins the SQL
to; a second column would duplicate a fact the row already carries.

### A delivery gauge counts commands, not rows

`command_deliveries` is keyed `(CommandId, LeaseEpoch)`, so one command handed over in two epochs has two
rows — and a command not yet pulled has no row at all. The metric starts from the command table and takes
each command's latest epoch, falling back to the command row's own status when no delivery row exists: the
effective-status rule the command list already follows ([ADR-0036](0036-command-list-delivery-status.md)).
Counting delivery rows would omit every unpulled command (so `Accepted` would be structurally `0`), double a
redelivered command, and keep an earlier epoch's `Failed` after a later epoch reached `Applied`.

### Cleanup lag is a bounded histogram, not a per-run series

The lag is cut into fixed cumulative buckets (60, 300, 900, 3600 seconds and `+Inf`) plus `_sum`/`_count`, so
the family keeps a constant number of series. A `run_id` label would grow without bound because `agent_runs`
is never deleted, which contradicts "the metric label set is bounded" and makes the family unusable for a
quantile, and the statement returns each bound alongside its count, so the label a scrape renders is the bound
the database actually counted against rather than a second list of literals in C#. One test seeds lags across
every bound, so a bucket whose count no longer matches its label fails.

### Cleanup lag adds the one column the status implies

`agent_runs.CleanupCompletedAt` (migration `AddRunCleanupCompletedAt`, nullable, so a run with rows already
present migrates without a backfill; a run that finished cleanup before the migration therefore has no instant
and is absent from the lag histogram while still counted in `cleanup_status`). The same family also omits a
completion earlier than the finish, so two instances whose clocks disagree leave a `Succeeded` run unmeasured
rather than reporting a negative lag. records the instant cleanup reached `Succeeded`. `AgentRun.TryAdvanceCleanup`
now takes the observation instant and stamps it only on that move — a retry reporting `Failed` leaves it
absent. The metric emits a series only for a run whose cleanup completed, so an unfinished reclaim is
**absent**, never `0`. Rendering "not yet measured" as "instantaneous" is the false number the column exists
to avoid.

### The scrape is gated by a `metrics` capability

Every counter is platform-wide, so [SPEC §19.2](../../SPEC.md#192-observability-and-operations)'s "no public
API without auth/TLS" applies: `/metrics` is a named-policy read (ADR-0031), an anonymous scrape is `401`, and an
authenticated caller without `metrics` is `403`. This is the same decision [ADR-0033](0033-worker-list-is-a-platform-wide-read.md)
made for `GET /v1/workers`, applied to the second platform-wide read; the capability joins
`ControlPlaneCapabilities.All` so it is a policy like the rest, and a scraper carries an operator token.

### One allowlist for span attributes and metric labels

[`ObservabilityAttributes`](../../src/ForgeFleet.Contracts/Observability/ObservabilityAttributes.cs) holds
every dimension as a `(spanKey, metricLabel)` pair, and both
[`ObservabilityActivity`](../../src/ForgeFleet.ControlPlane/Observability/ObservabilityActivity.cs) and the
store read it rather than spelling a key. A dimension cannot be added to one surface and forgotten on the
other, and
[ObservabilityActivityTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/ObservabilityActivityTests.cs)
asserts the attribute set is a subset of the allowlist — which is how §16.11's "never store tokens, prompts,
or full payloads" is enforced structurally rather than by review — and
[ObservabilityEndpointTracingTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/ObservabilityEndpointTracingTests.cs)
drives a request through the real host so deleting the endpoint's annotation fails a test rather than only a
unit test of the helper.

### Tracing enriches the existing request span

The span on each endpoint is the ASP.NET Core request span `OpenTelemetry.Instrumentation.AspNetCore`
already creates; the endpoints decorate it with the allowlisted correlation attributes instead of starting a
second span, so there is one trace per request. Export is OTLP/HTTP and turns on only when
`ControlPlane:Observability:OtlpEndpoint` names a collector, so an unconfigured host produces its spans but
holds no exporter with nowhere to send them. The exporter is pinned to `HttpProtobuf`, matching the OTLP/HTTP URL the setting
documents; the exporter's default is gRPC, so leaving it unset would silently disagree with the name. A
non-empty endpoint that is not an absolute `http`/`https` URL throws at registration rather than leaving
tracing off for a value that looks configured.

## Consequences

- The event count is a **gauge** named `events_recorded`, not a `_total` counter, because retention
  ([ADR-0042](0042-event-retention-by-run-age.md)) may delete rows and a monotonic type would make
  every rate wrong. The same reasoning keeps it from being a windowed metric.
- Queue age is reported (`now − min(CreatedAt)` over `Pending` runs); it needs no new column because
  `CreatedAt` already records when a run was enqueued.
- Counters a durable table cannot answer — steering latency, finalization time, checkpoint ratio, tokens,
  budget overshoot, RPO, orphan resources, denied egress, build duration — are documented as not-derivable in
  [docs/observability.md](../observability.md) rather than reported as zero.
- The metric label set is bounded by the allowlist, so a new breakdown needs a `Contracts` change and a test
  update, not a string at a call site. The values behind a label are bounded too: no series is labelled by a
  run id, and the delivery gauge is per command rather than per delivery row.

## Verification

[MetricsEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/MetricsEndpointTests.cs) proves two
instances agree, that a lease expiry and a release occupy distinct series, that a command with no delivery
row counts at its submit status and a command delivered in two epochs counts once at its latest status, that a run whose cleanup never finished lands in no lag bucket while
a completed one is measured, and that an unfinished reclaim stays out of the `Succeeded` bucket.
[ObservabilityEndpointTracingTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/ObservabilityEndpointTracingTests.cs)
asserts a real host's request span carries `trace.id`, `run.id`, and `attempt.id`.
[ObservabilityActivityTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/ObservabilityActivityTests.cs)
asserts `traceId`/`runId`/`attemptId` are present, that every attached attribute is in the allowlist, and that
none names a token, prompt, or payload.
[CleanupAndLeaseTelemetryTests](../../tests/unit/ForgeFleet.Contracts.Tests/CleanupAndLeaseTelemetryTests.cs)
asserts the cleanup instant and lag are null until cleanup succeeds and that `LeaseEndReasons.Of` separates
an expiry from a release.
