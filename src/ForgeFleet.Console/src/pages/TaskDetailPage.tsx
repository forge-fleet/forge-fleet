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
  CommandInspection,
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

// A command in one of these states can still move. Applied, Rejected, Expired, and Superseded are
// terminal answers; polling those would add requests without changing the row. SPEC §16.4.
const ACTIVE_DELIVERY_STATUSES: ReadonlySet<CommandSummary['deliveryStatus']> = new Set([
  'Accepted',
  'Delivered',
  'Acknowledged',
  'Failed',
]);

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

function mergeRuns(
  current: AgentRunSummary[],
  incoming: AgentRunSummary[],
): AgentRunSummary[] {
  const byId = new Map(current.map((run) => [run.runId, run]));
  for (const run of incoming) {
    byId.set(run.runId, run);
  }

  return [...byId.values()].sort((left, right) => right.runId - left.runId);
}

function mergeEvents(current: AgentEvent[], incoming: AgentEvent[]): AgentEvent[] {
  const byId = new Map(current.map((event) => [event.eventId, event]));
  for (const event of incoming) {
    byId.set(event.eventId, event);
  }

  return [...byId.values()].sort((left, right) => left.sequence - right.sequence);
}

function mergeCommands(
  current: CommandSummary[],
  incoming: CommandSummary[],
): CommandSummary[] {
  const byId = new Map(current.map((command) => [command.commandId, command]));
  for (const command of incoming) {
    byId.set(command.commandId, command);
  }

  return [...byId.values()].sort((left, right) => left.sequence - right.sequence);
}

function applyInspections(
  commands: CommandSummary[],
  inspections: CommandInspection[],
): CommandSummary[] {
  const byId = new Map(
    inspections.map((inspection) => [inspection.commandId, inspection]),
  );

  return commands.map((command) => {
    const inspection = byId.get(command.commandId);
    return inspection
      ? {
          ...command,
          deliveryStatus: inspection.deliveryStatus,
          leaseEpoch: inspection.leaseEpoch,
        }
      : command;
  });
}

async function inspectActiveCommands(
  api: ConsoleApi,
  runId: number,
  commands: CommandSummary[],
): Promise<CommandInspection[]> {
  const active = commands.filter((command) =>
    ACTIVE_DELIVERY_STATUSES.has(command.deliveryStatus),
  );
  if (active.length === 0) {
    return [];
  }

  const inspections = await Promise.all(
    active.map(async (command) => {
      try {
        return await api.getCommand(runId, command.commandId);
      } catch (error) {
        if (error instanceof UnauthorizedError) {
          throw error;
        }

        // A command that vanished or is momentarily unreadable must not break the run detail;
        // the next poll retries it.
        return null;
      }
    }),
  );

  return inspections.filter(
    (inspection): inspection is CommandInspection => inspection !== null,
  );
}

export function TaskDetailPage() {
  const { taskId: taskIdParam } = useParams();
  const taskId = Number(taskIdParam);
  const api = useApi();
  const { session, signOut } = useAuth();
  const [task, setTask] = useState<Task | null>(null);
  const [runs, setRuns] = useState<AgentRunSummary[]>([]);
  const [runsHasMore, setRunsHasMore] = useState(false);
  const [selectedRunId, setSelectedRunId] = useState<number | null>(null);
  const [events, setEvents] = useState<AgentEvent[]>([]);
  const [historyExpired, setHistoryExpired] = useState(false);
  const [eventsHasMore, setEventsHasMore] = useState(false);
  const [commands, setCommands] = useState<CommandSummary[]>([]);
  const [commandsHasMore, setCommandsHasMore] = useState(false);
  const [permissions, setPermissions] = useState<CommandPermissions | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [refusal, setRefusal] = useState<Refusal | null>(null);
  const [accepted, setAccepted] = useState<CommandAccepted | null>(null);
  const [loading, setLoading] = useState(true);

  const selectedRunIdRef = useRef<number | null>(null);
  const runsRef = useRef<AgentRunSummary[]>([]);
  const runsCursorRef = useRef<number | null>(null);
  const eventsRef = useRef<AgentEvent[]>([]);
  const eventsCursorRef = useRef<number | null>(null);
  const commandsRef = useRef<CommandSummary[]>([]);
  const commandsCursorRef = useRef<number | null>(null);
  const runsRequestRef = useRef(0);
  const detailRequestRef = useRef(0);
  const initializedRef = useRef(false);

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

    const requestId = ++runsRequestRef.current;

    try {
      const [loadedTask, runPage] = await Promise.all([
        api.getTask(taskId),
        api.listRuns(taskId),
      ]);

      // A poll started before the submission must not overwrite the post-submit read with the
      // older run page. The newest request is the one allowed to write. SPEC §16.10.
      if (requestId !== runsRequestRef.current) {
        return;
      }

      setTask(loadedTask);
      const merged = mergeRuns(runsRef.current, runPage.runs);
      runsRef.current = merged;
      setRuns(merged);

      // The first page is newest-first, so polling re-reads it without walking older pages. The
      // cursor is only advanced by an explicit "load more", never by a poll. ADR-0032.
      if (!initializedRef.current) {
        runsCursorRef.current = runPage.nextRunId;
        setRunsHasMore(runPage.hasMore);
        initializedRef.current = true;
      }

      setSelectedRunId((current) => {
        const next =
          current !== null && merged.some((run) => run.runId === current)
            ? current
            : runPage.runs[0]?.runId ?? null;
        selectedRunIdRef.current = next;
        return next;
      });
      setError(null);
    } catch (loadError) {
      if (requestId === runsRequestRef.current) {
        handleError(loadError);
      }
    } finally {
      if (requestId === runsRequestRef.current) {
        setLoading(false);
      }
    }
  }, [api, handleError, taskId]);

  const loadMoreRuns = useCallback(async () => {
    const cursor = runsCursorRef.current;
    if (cursor === null) {
      return;
    }

    try {
      const page = await api.listRuns(taskId, cursor);
      const merged = mergeRuns(runsRef.current, page.runs);
      runsRef.current = merged;
      setRuns(merged);
      runsCursorRef.current = page.nextRunId;
      setRunsHasMore(page.hasMore);
    } catch (loadError) {
      handleError(loadError);
    }
  }, [api, handleError, taskId]);

  const resetRunDetail = useCallback(() => {
    detailRequestRef.current += 1;
    eventsRef.current = [];
    commandsRef.current = [];
    eventsCursorRef.current = null;
    commandsCursorRef.current = null;
    setEvents([]);
    setCommands([]);
    setPermissions(null);
    setHistoryExpired(false);
    setEventsHasMore(false);
    setCommandsHasMore(false);
    setAccepted(null);
    setRefusal(null);
  }, []);

  const loadRunDetail = useCallback(
    async (runId: number) => {
      const requestId = ++detailRequestRef.current;
      const isCurrent = () =>
        requestId === detailRequestRef.current && selectedRunIdRef.current === runId;

      try {
        // This is either the first page for a newly selected run or the next page after the
        // per-stream cursor. It never walks the full history on a poll. ADR-0032, ADR-0042.
        const [eventPage, commandPage, permissionRead] = await Promise.all([
          api.listEvents(runId, eventsCursorRef.current ?? undefined),
          api.listCommands(runId, commandsCursorRef.current ?? undefined),
          api.getCommandPermissions(runId),
        ]);

        if (!isCurrent()) {
          return;
        }

        // Delivery status is not part of the command's sequence cursor, so inspect live commands
        // to let Accepted advance to Applied without re-reading the whole list. SPEC §16.4.
        let mergedCommands = mergeCommands(commandsRef.current, commandPage.commands);
        const inspections = await inspectActiveCommands(api, runId, mergedCommands);

        if (!isCurrent()) {
          return;
        }

        mergedCommands = applyInspections(mergedCommands, inspections);
        const mergedEvents = mergeEvents(eventsRef.current, eventPage.events);

        eventsRef.current = mergedEvents;
        commandsRef.current = mergedCommands;
        eventsCursorRef.current = eventPage.nextSequence;
        commandsCursorRef.current = commandPage.nextSequence;

        setEvents(mergedEvents);
        setHistoryExpired((current) => current || eventPage.historyExpired);
        setEventsHasMore(eventPage.hasMore);
        setCommands(mergedCommands);
        setCommandsHasMore(commandPage.hasMore);
        setPermissions(permissionRead);
        setError(null);
      } catch (loadError) {
        if (isCurrent()) {
          handleError(loadError);
        }
      }
    },
    [api, handleError],
  );

  useEffect(() => {
    void loadTaskAndRuns();
  }, [loadTaskAndRuns]);

  const selectRun = useCallback(
    (runId: number) => {
      if (selectedRunIdRef.current === runId) {
        return;
      }

      selectedRunIdRef.current = runId;
      setSelectedRunId(runId);
      resetRunDetail();
    },
    [resetRunDetail],
  );

  useEffect(() => {
    selectedRunIdRef.current = selectedRunId;
    resetRunDetail();

    if (selectedRunId === null) {
      return;
    }

    void loadRunDetail(selectedRunId);
  }, [loadRunDetail, resetRunDetail, selectedRunId]);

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

    const submittedRunId = selectedRun.runId;
    setRefusal(null);

    try {
      const result = await api.submitCommand(submittedRunId, {
        type: permission.type,
        expectedRunVersion: selectedRun.version,
        ...values,
      });

      if (selectedRunIdRef.current !== submittedRunId) {
        return;
      }

      setAccepted(result);

      // Commands apply synchronously to the run row (Kill moves Running to Terminating), so a
      // re-read is what makes the state visible without a page reload. Polling keeps it current.
      await loadTaskAndRuns();
      if (selectedRunIdRef.current === submittedRunId) {
        await loadRunDetail(submittedRunId);
      }
    } catch (submitError) {
      if (submitError instanceof UnauthorizedError) {
        signOut();
        return;
      }

      // A refusal belongs to the run the command was submitted against. If the operator moved
      // to another run while the POST was in flight, it must not appear under the new heading.
      if (selectedRunIdRef.current !== submittedRunId) {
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
        {runsHasMore ? (
          <button type="button" onClick={() => void loadMoreRuns()}>
            Load more runs
          </button>
        ) : null}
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

          {eventsHasMore || commandsHasMore ? (
            <button
              type="button"
              onClick={() => void loadRunDetail(selectedRun.runId)}
            >
              Load more history
            </button>
          ) : null}
        </section>
      ) : null}
    </section>
  );
}
