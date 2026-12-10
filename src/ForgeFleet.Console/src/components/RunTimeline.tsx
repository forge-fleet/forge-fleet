import type { AgentRunSummary } from '../types';
import { formatInstant, isRunOffline } from '../format';
import { OutcomeBadge, StateBadge } from './Badges';

export function RunTimeline({
  runs,
  selectedRunId,
  onSelect,
}: {
  runs: AgentRunSummary[];
  selectedRunId: number | null;
  onSelect(runId: number): void;
}) {
  if (runs.length === 0) {
    return <p>No runs have been started for this task.</p>;
  }

  return (
    <ol className="run-timeline">
      {runs.map((run) => {
        const offline = isRunOffline(run);
        return (
          <li key={run.runId}>
            <button
              type="button"
              className={run.runId === selectedRunId ? 'run-card selected' : 'run-card'}
              aria-pressed={run.runId === selectedRunId}
              onClick={() => onSelect(run.runId)}
            >
              <span className="run-card-title">Run {run.runId}</span>
              <span className="run-card-meta">
                <StateBadge state={run.state} />
                <OutcomeBadge outcome={run.outcome} />
                {offline ? <span className="badge badge-offline">Offline</span> : null}
              </span>
              <span className="run-card-detail">
                {run.agentId} · revision {run.requirementsRevision} · started{' '}
                {formatInstant(run.startedAt)}
              </span>
              <span className="run-card-detail">deadline {formatInstant(run.deadline)}</span>
            </button>
          </li>
        );
      })}
    </ol>
  );
}
