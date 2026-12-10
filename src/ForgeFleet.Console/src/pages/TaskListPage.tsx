import { useCallback, useEffect, useState } from 'react';
import { Link } from 'react-router-dom';
import { UnauthorizedError } from '../api';
import { useApi } from '../apiContext';
import { useAuth } from '../auth';
import { formatInstant } from '../format';
import type { TaskPage, TaskSummary } from '../types';
import { StateBadge } from '../components/Badges';

export function TaskListPage() {
  const api = useApi();
  const { session, signOut } = useAuth();
  const [tasks, setTasks] = useState<TaskSummary[]>([]);
  const [nextTaskId, setNextTaskId] = useState<number | null>(null);
  const [hasMore, setHasMore] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);

  const load = useCallback(
    async (after?: number) => {
      try {
        const page: TaskPage = await api.listTasks(after);
        setTasks((current) => (after ? [...current, ...page.tasks] : page.tasks));
        setNextTaskId(page.nextTaskId);
        setHasMore(page.hasMore);
        setError(null);
      } catch (loadError) {
        if (loadError instanceof UnauthorizedError) {
          signOut();
          return;
        }

        setError(loadError instanceof Error ? loadError.message : 'The task list could not be read.');
      } finally {
        setLoading(false);
      }
    },
    [api, signOut],
  );

  useEffect(() => {
    void load();
  }, [load]);

  return (
    <section>
      <h1>Tasks</h1>
      <p className="muted">Project {session?.projectId}</p>
      {error ? (
        <p className="form-error" role="alert">
          {error}
        </p>
      ) : null}
      {loading ? <p>Loading tasks…</p> : null}
      {!loading && tasks.length === 0 ? <p>No tasks exist in this project.</p> : null}
      <ul className="task-list">
        {tasks.map((task) => (
          <li key={task.taskId}>
            <Link className="task-row" to={`/tasks/${task.taskId}`}>
              <span className="task-title">Task {task.taskId}</span>
              <StateBadge state={task.state} />
              <span className="task-detail">
                revision {task.requirementsRevision} · updated {formatInstant(task.updatedAt)}
              </span>
            </Link>
          </li>
        ))}
      </ul>
      {hasMore && nextTaskId !== null ? (
        <button type="button" onClick={() => void load(nextTaskId)}>
          Load more
        </button>
      ) : null}
    </section>
  );
}
