import { useCallback, useEffect, useRef, useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { ApiError, UnauthorizedError } from '../api';
import type { ConsoleApi } from '../api';
import { useApi } from '../apiContext';
import { useAuth } from '../auth';
import { formatInstant, isRunOffline, offlineReason } from '../format';
import type {
  AgentEvent,
  AgentRunSummary,
  CommandAccepted,
  CommandPermission,
  CommandPermissions,
  CommandSummary,
  Task,
} from '../types';
import { CommandActions } from '../components/CommandActions';
import type { CommandValues } from '../components/CommandActions';
import { CommandList } from '../components/CommandList';
import { EventHistory } from '../components/EventHistory';
import { OutcomeBadge, StateBadge } from '../components/Badges';
import { RunTimeline } from '../components/RunTimeline';

const POLL_INTERVAL_MS = 5000;

interface Refusal {
  title: string;
  detail: string | null;
  capability: string | null;
}

function refusalFrom(error: ApiError): Refusal {
  return {
    title: error.problem.title ?? 'Refused',
    detail: error.problem.detail ?? null,
    capability: error.problem.capability ?? null,
  };
}

async function readAllRuns(api: ConsoleApi, taskId: number): Promise<AgentRunSummary[]> {
  const runs: AgentRunSummary[] = [];
  let after: number | undefined;

  while (true) {
    const page = await api.listRuns(taskId, after);
    runs.push(...page.runs);
    if (!page.hasMore || page.nextRunId === null || page.nextRunId === after) {
      return runs;
    }

    after = page.nextRunId;
  }
}

async function readAllEvents(
  api: ConsoleApi,
  runId: number,
): Promise<{ events: AgentEvent[]; historyExpired: boolean }> {
  const events: AgentEvent[] = [];
  let historyExpired = false;
  let after: number | undefined;

  while (true) {
    const page = await api.listEvents(runId, after);
    events.push(...page.events);
    historyExpired ||= page.historyExpired;
    if (!page.hasMore || page.nextSequence === after) {
      return { events, historyExpired };
    }

    after = page.nextSequence;
  }
}

async function readAllCommands(api: ConsoleApi, runId: number): Promise<CommandSummary[]> {
  const commands: CommandSummary[] = [];
  let after: number | undefined;

  while (true) {
    const page = await api.listCommands(runId, after);
    commands.push(...page.commands);
    if (!page.hasMore || page.nextSequence === after) {
      return commands;
    }

    after = page.nextSequence;
  }
}

export function TaskDetailPage() {
  const { taskId: taskIdParam } = useParams();
  const taskId = Number(taskIdParam);
  const api = useApi();
  const { session, signOut } = useAuth();
  const [task, setTask] = useState<Task | null>(null);
  const [runs, setRuns] = useState<AgentRunSummary[]>([]);
  const [selectedRunId, setSelectedRunId] = useState<number | null>(null);
  const [events, setEvents] = useState<AgentEvent[]>([]);
  const [historyExpired, setHistoryExpired] = useState(false);
  const [commands, setCommands] = useState<CommandSummary[]>([]);
  const [permissions, setPermissions] = useState<CommandPermissions | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [refusal, setRefusal] = useState<Refusal | null>(null);
  const [accepted, setAccepted] = useState<CommandAccepted | null>(null);
  const [loading, setLoading] = useState(true);
  const selectedRunIdRef = useRef<number | null>(null);

  const selectedRun = runs.find((run) => run.runId === selectedRunId) ?? null;

  const handleError = useCallback(
    (caught: unknown) => {
      if (caught instanceof UnauthorizedError) {
        signOut();
        return;
      }

      if (caught instanceof ApiError) {
        if (caught.status === 403) {
          setRefusal(refusalFrom(caught));
          return;
        }

        setError(caught.problem.detail ?? caught.problem.title ?? caught.message);
        return;
      }

      setError(caught instanceof Error ? caught.message : 'The request failed.');
    },
    [signOut],
  );

  const loadTaskAndRuns = useCallback(async () => {
    if (!Number.isSafeInteger(taskId) || taskId <= 0) {
      setError('The task id in the address is not valid.');
      setLoading(false);
      return;
    }

    try {
      const [loadedTask, allRuns] = await Promise.all([
        api.getTask(taskId),
        readAllRuns(api, taskId),
      ]);

      setTask(loadedTask);
      setRuns(allRuns);
      setSelectedRunId((current) => {
        const next =
          current !== null && allRuns.some((run) => run.runId === current)
            ? current
            : allRuns[0]?.runId ?? null;
        selectedRunIdRef.current = next;
        return next;
      });
      setError(null);
    } catch (loadError) {
      handleError(loadError);
    } finally {
      setLoading(false);
    }
  }, [api, handleError, taskId]);

  const loadRunDetail = useCallback(
    async (runId: number) => {
      try {
        const [eventHistory, allCommands, permissionRead] = await Promise.all([
          readAllEvents(api, runId),
          readAllCommands(api, runId),
          api.getCommandPermissions(runId),
        ]);

        // A selection change while these reads were in flight must not paint the old run's
        // evidence under the new run's heading. SPEC §16.10.
        if (selectedRunIdRef.current !== runId) {
          return;
        }

        setEvents(eventHistory.events);
        setHistoryExpired(eventHistory.historyExpired);
        setCommands(allCommands);
        setPermissions(permissionRead);
        setError(null);
      } catch (loadError) {
        if (selectedRunIdRef.current === runId) {
          handleError(loadError);
        }
      }
    },
    [api, handleError],
  );

  useEffect(() => {
    void loadTaskAndRuns();
  }, [loadTaskAndRuns]);

  const selectRun = useCallback((runId: number) => {
    if (selectedRunIdRef.current === runId) {
      return;
    }

    selectedRunIdRef.current = runId;
    setSelectedRunId(runId);
    setEvents([]);
    setCommands([]);
    setPermissions(null);
    setHistoryExpired(false);
    setAccepted(null);
    setRefusal(null);
  }, []);

  useEffect(() => {
    selectedRunIdRef.current = selectedRunId;
    setEvents([]);
    setCommands([]);
    setPermissions(null);
    setHistoryExpired(false);
    setAccepted(null);
    setRefusal(null);

    if (selectedRunId === null) {
      return;
    }

    void loadRunDetail(selectedRunId);
  }, [loadRunDetail, selectedRunId]);

  useEffect(() => {
    const timer = window.setInterval(() => {
      void loadTaskAndRuns();
      if (selectedRunId !== null) {
        void loadRunDetail(selectedRunId);
      }
    }, POLL_INTERVAL_MS);

    return () => window.clearInterval(timer);
  }, [loadRunDetail, loadTaskAndRuns, selectedRunId]);

  async function submit(permission: CommandPermission, values: CommandValues) {
    if (selectedRun === null) {
      return;
    }

    setRefusal(null);

    try {
      const result = await api.submitCommand(selectedRun.runId, {
        type: permission.type,
        expectedRunVersion: selectedRun.version,
        ...values,
      });

      if (selectedRunIdRef.current === selectedRun.runId) {
        setAccepted(result);
      }

      // Commands apply synchronously to the run row (Kill moves Running to Terminating), so a
      // re-read is what makes the state visible without a page reload. Polling keeps it current.
      await loadTaskAndRuns();
      await loadRunDetail(selectedRun.runId);
    } catch (submitError) {
      if (submitError instanceof UnauthorizedError) {
        signOut();
        return;
      }

      if (submitError instanceof ApiError && submitError.status === 403) {
        setRefusal(refusalFrom(submitError));
        return;
      }

      handleError(submitError);
    }
  }

  if (loading && task === null) {
    return <p>Loading task…</p>;
  }

  if (task === null) {
    return (
      <section>
        <p className="form-error" role="alert">
          {error ?? 'The task could not be read.'}
        </p>
        <Link to="/">Back to tasks</Link>
      </section>
    );
  }

  return (
    <section className="task-detail">
      <p>
        <Link to="/">← All tasks</Link>
      </p>
      <h1>Task {task.taskId}</h1>
      <p>
        <StateBadge state={task.state} /> revision {task.requirementsRevision} ·{' '}
        {task.repositoryUrl} at <code>{task.branch}</code>
      </p>
      <p className="muted">Updated {formatInstant(task.updatedAt)}</p>
      <section className="instruction">
        <h2>Instruction</h2>
        <pre>{task.instruction}</pre>
      </section>

      {refusal ? (
        <div className="refusal" role="alert">
          <strong>
            {refusal.capability
              ? `Refused: missing capability '${refusal.capability}'`
              : 'Refused'}
          </strong>
          {refusal.detail ? <p>{refusal.detail}</p> : null}
        </div>
      ) : null}

      {error ? (
        <p className="form-error" role="alert">
          {error}
        </p>
      ) : null}

      <section>
        <h2>Run timeline</h2>
        <RunTimeline
          runs={runs}
          selectedRunId={selectedRunId}
          onSelect={selectRun}
        />
      </section>

      {selectedRun ? (
        <section className="run-detail">
          <h2>Run {selectedRun.runId}</h2>
          <p>
            <StateBadge state={selectedRun.state} />{' '}
            <OutcomeBadge outcome={selectedRun.outcome} /> lease epoch{' '}
            {selectedRun.leaseEpoch} · version {selectedRun.version}
          </p>
          {isRunOffline(selectedRun) ? (
            <p className="offline-banner" data-testid="offline-badge">
              Offline — {offlineReason(selectedRun)}
            </p>
          ) : null}
          <dl className="run-facts">
            <div>
              <dt>Agent</dt>
              <dd>{selectedRun.agentId}</dd>
            </div>
            <div>
              <dt>Attempt</dt>
              <dd>{selectedRun.attemptId}</dd>
            </div>
            <div>
              <dt>Started</dt>
              <dd>{formatInstant(selectedRun.startedAt)}</dd>
            </div>
            <div>
              <dt>Deadline</dt>
              <dd>{formatInstant(selectedRun.deadline)}</dd>
            </div>
            <div>
              <dt>Last heartbeat</dt>
              <dd>{formatInstant(selectedRun.leaseHeartbeatAt)}</dd>
            </div>
            <div>
              <dt>Lease expires</dt>
              <dd>{formatInstant(selectedRun.leaseExpiresAt)}</dd>
            </div>
          </dl>

          {accepted ? (
            <p className="submission" role="status">
              Command {accepted.commandId} {accepted.status}; delivery status will keep
              updating below.
            </p>
          ) : null}

          {permissions && permissions.runId === selectedRun.runId ? (
            <section>
              <h3>Actions</h3>
              <CommandActions
                runId={selectedRun.runId}
                actorId={session?.actorId ?? ''}
                permissions={permissions}
                onSubmit={(permission, values) => void submit(permission, values)}
              />
            </section>
          ) : (
            <p>Loading actions…</p>
          )}

          <section>
            <h3>Commands</h3>
            <CommandList commands={commands} />
          </section>

          <section>
            <h3>Events</h3>
            <EventHistory events={events} historyExpired={historyExpired} />
          </section>
        </section>
      ) : null}
    </section>
  );
}
