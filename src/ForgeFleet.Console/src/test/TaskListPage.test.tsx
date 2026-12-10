import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { describe, expect, it, vi } from 'vitest';
import { UnauthorizedError } from '../api';
import { ApiProvider } from '../apiContext';
import { AuthProvider, useAuth } from '../auth';
import { TaskListPage } from '../pages/TaskListPage';
import { fakeApi, makeTask } from './fakes';

function SessionProbe() {
  const { session } = useAuth();
  return <p>{session === null ? 'signed-out' : `signed-in:${session.projectId}`}</p>;
}

function renderList(api: ReturnType<typeof fakeApi>) {
  return render(
    <MemoryRouter>
      <AuthProvider initialSession={{ actorId: 'operator-42', projectId: 7 }}>
        <ApiProvider value={api}>
          <TaskListPage />
          <SessionProbe />
        </ApiProvider>
      </AuthProvider>
    </MemoryRouter>,
  );
}

describe('TaskListPage', () => {
  it('renders tasks from the API and continues with the returned cursor', async () => {
    const user = userEvent.setup();
    const api = fakeApi({
      listTasks: vi.fn(async (after?: number) =>
        after === undefined
          ? {
              nextTaskId: 3,
              hasMore: true,
              tasks: [makeTask({ taskId: 3, state: 'Ready' })],
            }
          : {
              nextTaskId: null,
              hasMore: false,
              tasks: [makeTask({ taskId: 2, state: 'Completed' })],
            },
      ),
    });

    renderList(api);

    expect(await screen.findByRole('link', { name: /Task 3/ })).toBeInTheDocument();
    expect(screen.getByText('Ready')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Load more' }));

    expect(await screen.findByRole('link', { name: /Task 2/ })).toBeInTheDocument();
    expect(screen.getByText('Completed')).toBeInTheDocument();
    expect(api.listTasks).toHaveBeenLastCalledWith(3);
  });

  it('returns to sign-in when the task read is unauthorized', async () => {
    const api = fakeApi({
      listTasks: vi.fn(async () => {
        throw new UnauthorizedError();
      }),
    });

    renderList(api);

    expect(await screen.findByText('signed-out')).toBeInTheDocument();
    expect(screen.queryByText(/The request failed/)).not.toBeInTheDocument();
  });
});
