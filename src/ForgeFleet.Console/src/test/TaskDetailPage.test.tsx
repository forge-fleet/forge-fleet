import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { describe, expect, it, vi } from 'vitest';
import { ApiError } from '../api';
import type { AgentEventPage } from '../types';
import { ApiProvider } from '../apiContext';
import { AuthProvider } from '../auth';
import { TaskDetailPage } from '../pages/TaskDetailPage';
import {
  fakeApi,
  makeCommand,
  makeEvent,
  makePermissions,
  makeRun,
  makeTask,
  makeToken,
} from './fakes';

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((resolvePromise) => {
    resolve = resolvePromise;
  });

  return { promise, resolve };
}

function renderPage(api: ReturnType<typeof fakeApi>) {
  return render(
    <MemoryRouter initialEntries={['/tasks/3']}>
      <AuthProvider initialToken={makeToken()}>
        <ApiProvider value={api}>
          <Routes>
            <Route path="/tasks/:taskId" element={<TaskDetailPage />} />
          </Routes>
        </ApiProvider>
      </AuthProvider>
    </MemoryRouter>,
  );
}

describe('TaskDetailPage', () => {
  it('renders the run timeline, events, commands, and marks self-reporting and offline state', async () => {
    const lapsedHeartbeat = new Date(Date.now() - 60_000).toISOString();
    const run = makeRun({ leaseHeartbeatAt: lapsedHeartbeat, leaseExpiresAt: lapsedHeartbeat });
    const api = fakeApi({
      getTask: vi.fn(async () => makeTask()),
      listRuns: vi.fn(async () => ({ nextRunId: null, hasMore: false, runs: [run] })),
      listEvents: vi.fn(async () => ({
        runId: run.runId,
        nextSequence: 2,
        hasMore: false,
        historyExpired: false,
        events: [
          makeEvent({ eventId: 1, sequence: 1, type: 'RunStarted', source: 'Observed' }),
          makeEvent({
            eventId: 2,
            sequence: 2,
            type: 'CheckpointSaved',
            source: 'SelfReported',
          }),
        ],
      })),
      listCommands: vi.fn(async () => ({
        runId: run.runId,
        nextSequence: 2,
        hasMore: false,
        commands: [
          makeCommand({ commandId: 1, type: 'Steer', deliveryStatus: 'Accepted' }),
          makeCommand({ commandId: 2, type: 'Pause', deliveryStatus: 'Applied' }),
        ],
      })),
    });

    renderPage(api);

    expect(await screen.findByRole('button', { name: /Run 10/ })).toBeInTheDocument();
    const accepted = await screen.findByText('Accepted');
    const applied = await screen.findByText('Applied');

    // Accepted is persistence; Applied is the adapter's answer. The surface must not merge them.
    expect(accepted).toHaveAttribute('data-status', 'Accepted');
    expect(applied).toHaveAttribute('data-status', 'Applied');
    expect(accepted.className).not.toEqual(applied.className);
    expect(screen.getByText('Observed')).toBeInTheDocument();
    expect(screen.getByText('Self-reported (SelfReported)')).toBeInTheDocument();
    expect(screen.getByTestId('offline-badge')).toHaveTextContent(/heartbeat expired/i);
  });

  it('offers only commands the permission read allows', async () => {
    const api = fakeApi({
      getCommandPermissions: vi.fn(async () =>
        makePermissions({
          Steer: { allowed: true, reason: null, confirmation: 'NotRequired' },
          Kill: {
            allowed: false,
            reason: 'StateMachine',
            capability: null,
            confirmation: 'Required',
          },
        }),
      ),
    });

    renderPage(api);

    expect(await screen.findByText('Actions')).toBeInTheDocument();
    expect(await screen.findByRole('button', { name: 'Send Steer' })).toBeInTheDocument();
    // The read refused Kill, so the page must not offer it.
    expect(screen.queryByRole('button', { name: 'Kill' })).not.toBeInTheDocument();
  });

  it('binds a required confirmation to the command and the authenticated actor, and declines without submitting', async () => {
    const user = userEvent.setup();
    const submitCommand = vi.fn(async () => ({
      commandId: 99,
      runId: 10,
      status: 'Accepted',
      sequence: 1,
    }));
    const api = fakeApi({
      getCommandPermissions: vi.fn(async () =>
        makePermissions({
          Kill: { allowed: true, reason: null, confirmation: 'Required' },
        }),
      ),
      submitCommand,
    });

    renderPage(api);

    await user.click(await screen.findByRole('button', { name: 'Kill' }));
    const dialog = await screen.findByRole('dialog');
    expect(
      within(dialog).getByRole('heading', { name: 'Confirm Kill' }),
    ).toBeInTheDocument();
    expect(within(dialog).getByText('operator-42')).toBeInTheDocument();
    expect(within(dialog).getByText('10')).toBeInTheDocument();

    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(submitCommand).not.toHaveBeenCalled();

    await user.click(screen.getByRole('button', { name: 'Kill' }));
    await user.click(screen.getByRole('button', { name: 'Confirm Kill' }));

    await waitFor(() =>
      expect(submitCommand).toHaveBeenCalledWith(
        10,
        expect.objectContaining({ type: 'Kill', expectedRunVersion: 5 }),
      ),
    );
  });

  it('renders a 403 as a refusal that names the missing capability', async () => {
    const user = userEvent.setup();
    const submitCommand = vi.fn(async () => {
      throw new ApiError(403, {
        title: 'Forbidden',
        detail: 'The kill capability is required.',
        capability: 'kill',
      });
    });
    const api = fakeApi({
      getCommandPermissions: vi.fn(async () =>
        makePermissions({
          Kill: { allowed: true, reason: null, confirmation: 'Required' },
        }),
      ),
      submitCommand,
    });

    renderPage(api);

    await user.click(await screen.findByRole('button', { name: 'Kill' }));
    await user.click(await screen.findByRole('button', { name: 'Confirm Kill' }));

    expect(
      await screen.findByText("Refused: missing capability 'kill'"),
    ).toBeInTheDocument();
    expect(screen.queryByText(/The request failed with 403/)).not.toBeInTheDocument();
  });

  it('reflects Terminating after Kill without a page reload', async () => {
    const user = userEvent.setup();
    let killed = false;
    const listRuns = vi.fn(async () => ({
      nextRunId: null,
      hasMore: false,
      runs: [makeRun({ state: killed ? 'Terminating' : 'Running' })],
    }));
    const submitCommand = vi.fn(async () => {
      killed = true;
      return { commandId: 99, runId: 10, status: 'Accepted', sequence: 1 };
    });
    const api = fakeApi({
      listRuns,
      getCommandPermissions: vi.fn(async () =>
        makePermissions({
          Kill: { allowed: true, reason: null, confirmation: 'Required' },
        }),
      ),
      submitCommand,
    });

    renderPage(api);

    expect((await screen.findAllByText('Running')).length).toBeGreaterThan(0);
    await user.click(await screen.findByRole('button', { name: 'Kill' }));
    await user.click(await screen.findByRole('button', { name: 'Confirm Kill' }));

    expect((await screen.findAllByText('Terminating')).length).toBeGreaterThan(0);
    expect(submitCommand).toHaveBeenCalledTimes(1);
  });


  it('treats an omitted lease epoch as not delivered', async () => {
    const command = makeCommand({ commandId: 1, type: 'Steer', deliveryStatus: 'Accepted' });
    delete command.leaseEpoch;

    const api = fakeApi({
      listCommands: vi.fn(async () => ({
        runId: 10,
        nextSequence: 1,
        hasMore: false,
        commands: [command],
      })),
    });

    renderPage(api);

    expect(await screen.findByText('Not delivered yet')).toBeInTheDocument();
    expect(screen.queryByText(/undefined/)).not.toBeInTheDocument();
  });

  it('pages through runs, events, and commands instead of stopping at the first page', async () => {
    const api = fakeApi({
      listRuns: vi.fn(async (_taskId: number, after?: number) =>
        after === undefined
          ? {
              nextRunId: 11,
              hasMore: true,
              runs: [makeRun({ runId: 11 })],
            }
          : {
              nextRunId: null,
              hasMore: false,
              runs: [makeRun({ runId: 10 })],
            },
      ),
      listEvents: vi.fn(async (_runId: number, after?: number) => ({
        runId: 11,
        nextSequence: after === undefined ? 1 : 2,
        hasMore: after === undefined,
        historyExpired: false,
        events: [
          makeEvent({
            eventId: after === undefined ? 1 : 2,
            sequence: after === undefined ? 1 : 2,
            type: after === undefined ? 'RunStarted' : 'CheckpointSaved',
          }),
        ],
      })),
      listCommands: vi.fn(async (_runId: number, after?: number) => ({
        runId: 11,
        nextSequence: after === undefined ? 1 : 2,
        hasMore: after === undefined,
        commands: [
          makeCommand({
            commandId: after === undefined ? 1 : 2,
            sequence: after === undefined ? 1 : 2,
            type: after === undefined ? 'Steer' : 'Pause',
          }),
        ],
      })),
    });

    renderPage(api);

    expect(await screen.findByRole('button', { name: /Run 11/ })).toBeInTheDocument();
    expect(await screen.findByText('CheckpointSaved')).toBeInTheDocument();
    expect(await screen.findByText('Pause')).toBeInTheDocument();
    expect(await screen.findByRole('button', { name: /Run 10/ })).toBeInTheDocument();
  });

  it('renders an expired event history instead of claiming nothing happened', async () => {
    const api = fakeApi({
      listEvents: vi.fn(async () => ({
        runId: 10,
        nextSequence: 0,
        hasMore: false,
        historyExpired: true,
        events: [],
      })),
    });

    renderPage(api);

    expect(
      await screen.findByText(/Event history has expired/),
    ).toBeInTheDocument();
    expect(screen.queryByText('No events have been recorded for this run.')).not.toBeInTheDocument();
  });

  it('ignores a late detail read from the previously selected run', async () => {
    const user = userEvent.setup();
    const staleRun10 = deferred<AgentEventPage>();
    const run11 = makeRun({ runId: 11 });
    const run10 = makeRun({ runId: 10 });

    const api = fakeApi({
      listRuns: vi.fn(async () => ({
        nextRunId: null,
        hasMore: false,
        runs: [run11, run10],
      })),
      listEvents: vi.fn(async (runId: number) => {
        if (runId === 10) {
          return staleRun10.promise;
        }

        return {
          runId: 11,
          nextSequence: 1,
          hasMore: false,
          historyExpired: false,
          events: [makeEvent({ eventId: 11, sequence: 1, type: 'Run11Event' })],
        };
      }),
      listCommands: vi.fn(async () => ({
        runId: 11,
        nextSequence: 0,
        hasMore: false,
        commands: [],
      })),
      getCommandPermissions: vi.fn(async (runId: number) => makePermissions({}, runId)),
    });

    renderPage(api);

    expect(await screen.findByText('Run11Event')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: /Run 10/ }));
    await waitFor(() => expect(api.listEvents).toHaveBeenCalledWith(10, undefined));
    await user.click(screen.getByRole('button', { name: /Run 11/ }));
    expect(await screen.findByText('Run11Event')).toBeInTheDocument();

    staleRun10.resolve({
      runId: 10,
      nextSequence: 1,
      hasMore: false,
      historyExpired: false,
      events: [makeEvent({ eventId: 10, sequence: 1, type: 'Run10StaleEvent' })],
    });

    await waitFor(() => expect(screen.queryByText('Run10StaleEvent')).not.toBeInTheDocument());
    expect(screen.getByText('Run11Event')).toBeInTheDocument();
  });

  it('clears a command result when the selected run changes', async () => {
    const user = userEvent.setup();
    const api = fakeApi({
      listRuns: vi.fn(async () => ({
        nextRunId: null,
        hasMore: false,
        runs: [makeRun({ runId: 11 }), makeRun({ runId: 10 })],
      })),
      getCommandPermissions: vi.fn(async (runId: number) =>
        makePermissions(
          {
            Kill: { allowed: true, reason: null, confirmation: 'Required' },
          },
          runId,
        ),
      ),
      submitCommand: vi.fn(async () => ({
        commandId: 99,
        runId: 11,
        status: 'Accepted',
        sequence: 1,
      })),
    });

    renderPage(api);

    await user.click(await screen.findByRole('button', { name: 'Kill' }));
    await user.click(await screen.findByRole('button', { name: 'Confirm Kill' }));
    expect(await screen.findByText(/Command 99 Accepted/)).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /Run 10/ }));

    await waitFor(() =>
      expect(screen.queryByText(/Command 99 Accepted/)).not.toBeInTheDocument(),
    );
  });

  it('re-reads the command list so a delivery status can advance after submission', async () => {
    const user = userEvent.setup();
    let applied = false;
    const api = fakeApi({
      getCommandPermissions: vi.fn(async () =>
        makePermissions({
          Steer: { allowed: true, reason: null, confirmation: 'NotRequired' },
        }),
      ),
      listCommands: vi.fn(async () => ({
        runId: 10,
        nextSequence: 1,
        hasMore: false,
        commands: [
          makeCommand({
            commandId: 99,
            type: 'Steer',
            deliveryStatus: applied ? 'Applied' : 'Accepted',
          }),
        ],
      })),
      submitCommand: vi.fn(async () => {
        applied = true;
        return { commandId: 99, runId: 10, status: 'Accepted', sequence: 1 };
      }),
    });

    renderPage(api);

    expect(await screen.findByText('Accepted')).toBeInTheDocument();
    await user.type(screen.getByLabelText('Steer message'), 'Use PostgreSQL.');
    await user.click(screen.getByRole('button', { name: 'Send Steer' }));

    expect(await screen.findByText('Applied')).toBeInTheDocument();
  });
});
