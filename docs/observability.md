# Observability

The Control Plane's Prometheus metrics and OpenTelemetry traces. Covers what a status view shows (SPEC
[§16.11](../SPEC.md#1611-events-and-observability), [§19.2](../SPEC.md#192-observability-and-operations)),
the one attribute allowlist that both surfaces share, and the metrics a status view shows that are not
derivable yet.

## Metrics

Every number is computed from a durable table on each scrape by
[`PostgresMetricsStore`](../src/ForgeFleet.ControlPlane/Observability/PostgresMetricsStore.cs); there is no
counter object and no in-process cache, so two Control Plane instances against one database return the
same body for every durable family (AGENTS.md rule 4). Queue age is the one exception: it is measured against
the scraping host's clock, so it is host-relative by design. The endpoint is `GET /metrics` in Prometheus text format, rendered by
[`PrometheusTextWriter`](../src/ForgeFleet.ControlPlane/Observability/PrometheusTextWriter.cs).

### The scrape requires the `metrics` capability

The counters are platform-wide — a run belongs to a project, but a count of runs does not — so
[SPEC §19.2](../SPEC.md#192-observability-and-operations)'s "no public API without auth/TLS" governs the
scrape exactly as [ADR-0033](adr/0033-worker-list-is-a-platform-wide-read.md) governs the worker registry: an
unauthenticated caller is `401`, and an authenticated caller without the `metrics` capability is `403` with the
capability named. A scraper therefore sends an operator token. This also bounds who can trigger the scans
below.

| Metric                                         | Type      | Labels             | Derived from                                                                                                     |
| ---------------------------------------------- | --------- | ------------------ | ---------------------------------------------------------------------------------------------------------------- |
| `forgefleet_control_plane_runs`                | gauge     | `state`            | `agent_runs` grouped by `State`; every state gets a series even at zero                                          |
| `forgefleet_control_plane_queue_age_seconds`   | gauge     | —                  | age of the oldest `Pending` run (`now − min(CreatedAt)`); 0 when empty                                           |
| `forgefleet_control_plane_command_deliveries`  | gauge     | `delivery_status`  | each command's effective status (latest-epoch delivery row, else the command row)                                |
| `forgefleet_control_plane_lease_ends_total`    | counter   | `lease_end_reason` | `leases` where `EndedAt` is set, split `Expired`/`Released` by `EndedAt = ExpiresAt`                             |
| `forgefleet_control_plane_cleanup_status`      | gauge     | `cleanup_status`   | finished `agent_runs` grouped by `CleanupStatus`                                                                 |
| `forgefleet_control_plane_cleanup_lag_seconds` | histogram | `le`               | `CleanupCompletedAt − FinishedAt`, bucketed (60/300/900/3600 s + `+Inf`), only where the completion instant was recorded |
| `forgefleet_control_plane_events_recorded`     | gauge     | —                  | `count(agent_events)`; a durable total, not a windowed rate (a full scan — see scrape cost)                      |

The names and types live in [`MetricNames`](../src/ForgeFleet.ControlPlane/Observability/MetricNames.cs);
this table and that file change together.

### Lease expirations versus releases

A lease row records only `EndedAt`. The store writes `EndedAt = ExpiresAt` when an expiry is noticed and the
release instant when a holder hands the lease back ([ADR-0021](adr/0021-lease-lifecycle-and-expiry.md)), so
the two are distinguishable without a second column — and they must stay distinct: an expiry is work that
stopped on its own, a release is work stopped on purpose.

### Command deliveries count commands, not rows

The gauge starts from the command table and takes each command's latest-epoch delivery row, falling back to
the command row's own status when no delivery row exists — the same effective-status projection
`GET /v1/agent-runs/{id}/commands` uses ([ADR-0036](adr/0036-command-list-delivery-status.md)). Counting
`command_deliveries` rows would omit every command no worker has pulled, so `Accepted` would be structurally
`0` and the alert for a dead worker would never fire; counting rows would also double a redelivered command
and keep an earlier epoch's `Failed` after a later epoch reached `Applied`.

### Cleanup lag is a bounded histogram, and absent when not measured

The lag is cut into fixed cumulative buckets (60, 300, 900, 3600 seconds and `+Inf`) plus `_sum`/`_count`,
so the family keeps a constant number of series however many runs finish; a per-run `run_id` label would grow
without bound because `agent_runs` is never deleted.

A run is measured only when `CleanupCompletedAt` is set, which is when cleanup reached `Succeeded` through
[`AgentRun.TryAdvanceCleanup`](../src/ForgeFleet.Contracts/Lifecycle/AgentRun.cs). Two cases make a
`Succeeded` run absent from this family while it still counts in `cleanup_status{cleanup_status="Succeeded"}`:

- **Pre-migration history.** The column was added nullable with no backfill (`AddRunCleanupCompletedAt`, per
  [ADR-0037](adr/0037-metrics-from-durable-tables.md)), so a run that reached `Succeeded` before that migration
  has no instant.
- **Clock skew between instances.** The histogram also excludes a completion earlier than the finish (the SQL
  restatement of `AgentRun.CleanupLagBetween`), and `FinishedAt` is stamped by whichever instance ran the
  reconciler while `CleanupCompletedAt` is stamped by whichever instance served the worker's report. A
  Control Plane may run as several instances (AGENTS.md rule 4), so a run that reached `Succeeded` with
  `CleanupCompletedAt < FinishedAt` is measured by nobody. The exclusion is deliberate — a negative lag is not
  a duration — so the run is left unmeasured rather than reported as a bogus value. Every bucket, `+Inf`, `_sum`, and `_count` is still rendered on every scrape (the histogram
convention), so "nothing measured yet" is `_count 0`, not an absent family — and an unfinished reclaim
(`Pending`/`InProgress`/`Failed`) is never counted as `0` seconds.

Every family is counted in the database in **one statement** — `GROUP BY` or `COUNT(*) FILTER` — so a scrape
does not issue a query per bucket. `lease_end_reason` restates in SQL the equality `LeaseEndReasons`
documents, because a `GROUP BY` cannot call a C# predicate; a test pins the restatement to the rule
(ADR-0037). The cleanup-lag statement returns each bucket's bound with its count, so the rendered `le` label is
the bound the database counted against rather than a parallel list in C#.

**Scrape cost is not uniform.** The migrations declare partial indexes for the predicates that filter to a
small subset — `agent_runs.CreatedAt` where `State = 'Pending'` (queue age), `(FinishedAt, CleanupCompletedAt)`
where cleanup completed (cleanup lag), and `leases.EndedAt` where it is set (lease ends). The two grouping
families share a composite `(State, CleanupStatus)`: `cleanup_status` filters `State = Finished` and groups by
`CleanupStatus`, so that index serves it directly; `runs` groups all of `agent_runs` by `State`, which the same
index serves by prefix but still aggregates the whole table. `events_recorded` is the one family that cannot be
index-supported — a row count over `agent_events`, which is bounded by the configured retention window
([ADR-0042](adr/0042-event-retention-by-run-age.md)) but can still fall when a pass deletes rows — so it is O(rows) on
every scrape. The retention sweep caps the table's growth rather than making the count free; the cost is stated here rather than
implied away.

## Traces

`/metrics` and every endpoint run under `OpenTelemetry.Instrumentation.AspNetCore`; the request span is the
one that already exists, and
[`ObservabilityActivity`](../src/ForgeFleet.ControlPlane/Observability/ObservabilityActivity.cs) adds the
correlation attributes to it. Export is OTLP/HTTP and turns on only when
`ControlPlane:Observability:OtlpEndpoint` names a collector ([`ObservabilityOptions`](../src/ForgeFleet.ControlPlane/Observability/ObservabilityOptions.cs)),
so an unconfigured host starts without one.

### The attribute allowlist

[`ObservabilityAttributes`](../src/ForgeFleet.Contracts/Observability/ObservabilityAttributes.cs) is the
**one** closed set both surfaces use: each entry carries a span key and the Prometheus label of the same
name, so a dimension cannot be added to a trace and forgotten on a metric (or the reverse). A test
enumerates it.

| Span attribute            | Metric label       | Meaning                                                     |
| ------------------------- | ------------------ | ----------------------------------------------------------- |
| `trace.id`                | `trace_id`         | The trace's own id                                          |
| `run.id`                  | `run_id`           | The run (only used as a span attribute; not a series label) |
| `attempt.id`              | `attempt_id`       | The attempt's external identity (the Gateway grant key)     |
| `task.id`                 | `task_id`          | The task the attempt works on                               |
| `command.id`              | `command_id`       | The command a delivery or lifecycle step concerns           |
| `run.state`               | `state`            | Run state ([§11.2](../SPEC.md#112-agentrun))       |
| `run.outcome`             | `outcome`          | Terminal outcome                                            |
| `run.cleanup_status`      | `cleanup_status`   | Cleanup progress                                            |
| `command.delivery_status` | `delivery_status`  | Command delivery state                                      |
| `lease.end_reason`        | `lease_end_reason` | `Expired` or `Released`                                     |

No token, prompt, or full event payload is ever an attribute: SPEC §16.11 forbids storing them in logs, and
the same rule governs traces. A test asserts the attached attributes are a subset of this set.

## Metrics a status view shows that are not derivable yet

[§16.11](../SPEC.md#1611-events-and-observability) and [§19.2](../SPEC.md#192-observability-and-operations)
name more counters than the durable tables can currently answer. They are listed here rather than reported
as zero, because a plausible zero is worse than a documented gap.

| Counter                      | Status                                                                                                                      |
| ---------------------------- | --------------------------------------------------------------------------------------------------------------------------- |
| Steering delivery latency    | Not derivable — no submit-to-delivery interval is persisted per command.                                                    |
| Failed/expired command ratio | Partially derivable: the `Failed` and `Expired` series of `command_deliveries` exist; the ratio itself is a UI computation. |
| Actual input/output tokens   | Not derivable in the Control Plane — the ledger lives in the LLM Gateway (SPEC §15).                                        |
| Unknown usage                | Not derivable in the Control Plane — Gateway ledger.                                                                        |
| Budget overshoot             | Not derivable in the Control Plane — Gateway ledger.                                                                        |
| Finalization time            | Not derivable yet — no `Finalizing` timestamp is persisted (only `FinishedAt`).                                             |
| Checkpoint success ratio     | Not derivable yet — `CheckpointStarted`/`Saved`/`Failed` have no producer (SPEC §27).                                       |
| RPO                          | Not derivable — an operational value, not a row.                                                                            |
| Orphan resources             | Not derivable yet — the Worker's janitor does not report a count.                                                           |
| Queue age                    | **Derivable, reported.** `forgefleet_control_plane_queue_age_seconds` is `now − min(CreatedAt)` over `Pending` runs.        |
| Denied egress                | Not derivable in the Control Plane — the egress proxy owns it.                                                              |
| Build duration               | Not derivable in the Control Plane — the build subsystem owns it.                                                           |
