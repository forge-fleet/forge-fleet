# ADR-0042: Event retention prunes terminal runs by age and records what expired

|                  |                                                                                                                                                                                                                                                                                                                      |
| ---------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| **Status**       | Accepted (PoC)                                                                                                                                                                                                                                                                                                       |
| **Date**         | 2026-12-10                                                                                                                                                                                                                                                                                                           |
| **Spec**         | [§10 Data model](../../SPEC.md#10-data-model) · [§12.3 Control Plane API](../../SPEC.md#123-control-plane-api--agent-runs) · [§16.11 Events and observability](../../SPEC.md#1611-events-and-observability) · [§19 Reliability, data, and operations](../../SPEC.md#19-reliability-data-and-operations) · [§27 Contract status](../../SPEC.md#27-contract-status) |
| **Related**      | [ADR index](README.md) · [ADR-0023](0023-durable-agent-event-log.md) the event log · [ADR-0034](0034-durable-audit-trail.md) audit rows · [ADR-0037](0037-metrics-from-durable-tables.md) the event-count gauge · [#54](https://github.com/forge-fleet/forge-fleet/issues/54) |
| **Verification** | [PostgresEventRetentionStoreTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/PostgresEventRetentionStoreTests.cs) · [AgentEventEndpointTests](../../tests/unit/ForgeFleet.ControlPlane.Tests/AgentEventEndpointTests.cs)                                                                                       |

## Context

[ADR-0023](0023-durable-agent-event-log.md) made `control_plane.agent_events` the durable event log and
recorded one deliberate gap: nothing deleted a row, so the table grew with every run. [§19](../../SPEC.md#19-reliability-data-and-operations)
names a disk-full incident as a failure mode, and the metrics gauge `events_recorded` was an O(rows)
count on every scrape ([ADR-0037](0037-metrics-from-durable-tables.md)). The issue that tracked the gap
([#54](https://github.com/forge-fleet/forge-fleet/issues/54)) asks for a policy, a bounded sweep, a
history read that can say "expired" rather than "nothing happened", and an exception for security and
audit records.

The event log is also a *per-run ordered stream*: `Sequence` is dense from 1 as a property of the write,
and the history endpoint pages by it. Retention must therefore delete rows without renumbering a
survivor or letting a later append reuse a deleted number. State lives on `agent_runs`, not in the
event log, so deleting history loses evidence but never the terminal outcome or cleanup status
(ADR-0023).

## Decision

### Retain by run age, never prune an in-flight run

`ControlPlane:EventRetention` owns the policy. The default window is **30 days** measured from
`agent_runs.FinishedAt`; the interval is one hour and a pass deletes at most 1,000 events. A run with
no `FinishedAt` is excluded by the query, not by a caller's filter, so history still being written is
never a candidate. The window is configuration rather than a constant because how long an operator
needs evidence is a deployment choice. The operational half — checking a backlog, stopping or retuning
the sweep, and recovering an over-prune — is [the event-retention runbook](../runbooks/event-retention.md).

### One bounded statement, safe under two instances

`PostgresEventRetentionStore.PruneExpiredAsync` is one SQL statement. Its candidate CTE joins
`agent_events` to finished `agent_runs`, orders by `EventId`, takes the configured bound, and locks the
rows with `FOR UPDATE SKIP LOCKED`; a second instance skips what the first holds instead of blocking or
deleting it twice. The delete returns each removed row's run and sequence, and an `UPDATE` advances
the run's high-water mark with `GREATEST`, so a concurrent pass can never move it backwards. A pass
whose backlog exceeds the bound drains over later passes, in the same order.

### The marker is a high-water mark, not a re-key

`agent_runs.EventHistoryPrunedThroughSequence` is the highest deleted sequence, or null before any
prune. It serves two rules:

- The history endpoint returns `historyExpired: true` when it is set, including on an empty page, so
  an aged-out run is distinguishable from one where nothing ever happened. Surviving rows keep their
  original `Sequence`, and the cursor still pages over them; the gap is the record that history was
  removed.
- `AgentEventLog.NextSequenceAsync` takes `max(highest surviving sequence, high-water mark) + 1`, so
  deleting every event from a run still does not let a later append reuse a deleted number.

### Security and audit records are the policy's exception list

`ExemptEventTypes` names event types the sweep keeps. The default is `CredentialRevoked`, the
security event in this vocabulary. `audit_events` is a different table and the sweep never reads or
deletes it; an audit row outlives the event history it describes ([ADR-0034](0034-durable-audit-trail.md)).
The exception list is configuration, so a deployment that has another security event to keep adds it
without a code change.

## Consequences

- [§27](../../SPEC.md#27-contract-status) moves `AgentEvent` from "no retention" to a tested policy,
  bounded sweep, and explicit expiry marker.
- `events_recorded` is now bounded by the window rather than by uptime; it remains a gauge because a
  pass can make it fall ([ADR-0037](0037-metrics-from-durable-tables.md)).
- The history endpoint carries one compatible field, `historyExpired`; clients that ignore it still
  receive the same paged events. The page is read before the marker, so a prune that empties the page
  has already committed the marker; a prune after the marker read leaves the pre-prune page.
- Audit-event retention, archival to cold storage, and export remain out of scope. The event log's
  terminal state is still readable from `agent_runs` after its history expires.
