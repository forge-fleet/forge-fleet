# Event retention runbook

[ADR-0042](../adr/0042-event-retention-by-run-age.md) bounds `control_plane.agent_events`. This runbook
is the operational half ADR-0023 promised: how to confirm the sweep is working, how to stop or retune
it, and what cannot be undone.

## Policy in one paragraph

The Control Plane deletes events belonging to `Finished` runs whose `FinishedAt` is older than
`ControlPlane:EventRetention:Window`. The default window is **30 days**; the default pass runs hourly
and deletes at most 1,000 events. A run without `FinishedAt` is never pruned. `CredentialRevoked` is
kept by default through `ExemptEventTypes`, and `control_plane.audit_events` is never touched. A
surviving event keeps its `Sequence`; the per-run endpoint reports `historyExpired: true` once any of
its history has been pruned.

## Normal operation

- The host logs `Event retention pruned history for N run(s)…` when a pass changes something, and
  `Event retention pass failed; retrying at the next interval` when it does not complete.
- `GET /metrics` still reports `events_recorded`; retention bounds its growth but does not make the
  count index-supported ([docs/observability.md](../observability.md)).
- Two instances may sweep at once. Each pass locks candidates with `FOR UPDATE SKIP LOCKED`; a second
  instance skips them rather than blocking or double-deleting.

Check how much is currently eligible for the configured window:

```sql
SELECT count(*)
FROM control_plane.agent_events e
JOIN control_plane.agent_runs r ON r."RunId" = e."RunId"
WHERE r."State" = 'Finished'
  AND r."FinishedAt" < now() - interval '30 days'
  AND e."Type" NOT IN ('CredentialRevoked');
```

Check which runs have already lost history:

```sql
SELECT "RunId", "FinishedAt", "EventHistoryPrunedThroughSequence"
FROM control_plane.agent_runs
WHERE "EventHistoryPrunedThroughSequence" IS NOT NULL
ORDER BY "FinishedAt" DESC
LIMIT 20;
```

Check one run's surviving stream and its gap:

```sql
SELECT "Sequence", "Type", "OccurredAt"
FROM control_plane.agent_events
WHERE "RunId" = :runId
ORDER BY "Sequence";
```

If the table is empty and the run's marker is set, `GET /v1/agent-runs/{id}/events` returns `200` with
`historyExpired: true`. That is an expired history, not a run where nothing happened.

## Stop or retune the sweep

Set the values under `ControlPlane:EventRetention` in configuration and restart the Control Plane
instances. Options are bound and validated at startup, so a bad value fails boot rather than starting a
sweep that never stops or deletes nothing.

```json
{
  "ControlPlane": {
    "EventRetention": {
      "Enabled": true,
      "Window": "30.00:00:00",
      "Interval": "01:00:00",
      "MaxEventsPerPass": 1000,
      "ExemptEventTypes": [ "CredentialRevoked" ]
    }
  }
}
```

- **Stop deleting:** set `Enabled` to `false` and restart every instance. Already-pruned rows stay
  pruned.
- **Keep more history:** raise `Window`. A smaller window takes effect on the next successful pass.
- **Protect another security event:** add its exact `AgentEventNames` value to `ExemptEventTypes`.
  Existing unpruned rows of that type then survive future passes.
- **Slow a large backlog:** lower `MaxEventsPerPass`. The next pass resumes at the oldest remaining
  event id, so the work drains in order rather than being skipped.

## Incident checks

1. **Sweep repeatedly failing.** Look for `Event retention pass failed` and the exception in the
   Control Plane log. The next pass retries the same work; a persistent failure is a database or
   permission problem, not a reason to run manual deletes.
2. **History disappeared sooner than expected.** Read the run's marker and `FinishedAt` above. If the
   marker is set, the row was selected by the window. Check whether `Window` or `Enabled` changed and
   whether the deployed configuration differs from the repository default.
3. **History is not disappearing.** Confirm `Enabled` is true on every instance and that the service is
   registered (it is omitted when `ControlPlane:EventRetention:Enabled=false`). Confirm the candidate
   query above returns rows; `CredentialRevoked` and non-finished runs are intentionally excluded.
4. **`historyExpired` changed without new events.** The marker is written by the sweep, not by a
   transition. Cross-check `EventHistoryPrunedThroughSequence` and the surviving `Sequence` values.

## Recovery and rollback

Deletion is **not reversible** from the event table. `agent_runs` still carries the terminal outcome,
cleanup status, and the pruned high-water mark, so the run's final state is not lost; only its
chronological history is. Restore the rows from a database backup if the evidence is required, and
state the restore point when you do.

Rolling the binary back to a build without retention leaves the nullable column and partial index in
place; they are additive and harmless. Do **not** run the migration's `Down` after any run has a
non-null `EventHistoryPrunedThroughSequence`: dropping the column erases the only record that history
expired, and the next upgrade would have no marker to report. If you must roll the schema back, do it
only before the first sweep.

Archival to cold storage and export are out of scope ([ADR-0042](../adr/0042-event-retention-by-run-age.md)).
