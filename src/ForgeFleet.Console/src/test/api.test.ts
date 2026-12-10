import { describe, expect, it, vi } from 'vitest';
import { ApiError, createHttpApi, login } from '../api';

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

describe('createHttpApi', () => {
  it('uses the documented project, run, event, command, and permission endpoints', async () => {
    const fetchImpl = vi.fn(
      async (_input: RequestInfo | URL, _init?: RequestInit) => jsonResponse({}),
    );
    const api = createHttpApi(7, fetchImpl as typeof fetch);

    await api.listTasks();
    await api.getTask(3);
    await api.listRuns(3);
    await api.listEvents(10);
    await api.listCommands(10);
    await api.getCommandPermissions(10);
    await api.submitCommand(10, { type: 'Kill', expectedRunVersion: 5 });

    expect(fetchImpl.mock.calls.map(([input]) => String(input))).toEqual([
      '/v1/projects/7/tasks?max=50',
      '/v1/tasks/3',
      '/v1/agent-runs?taskId=3&max=50',
      '/v1/agent-runs/10/events?max=200',
      '/v1/agent-runs/10/commands?max=200',
      '/v1/agent-runs/10/command-permissions',
      '/v1/agent-runs/10/commands',
    ]);

    const submitInit = fetchImpl.mock.calls[6]![1]!;
    const headers = new Headers(submitInit.headers);
    // No Authorization header: the credential is the HttpOnly cookie the browser attaches. ADR-0048.
    expect(headers.get('Authorization')).toBeNull();
    expect(submitInit.credentials).toBe('same-origin');
    expect(headers.get('Idempotency-Key')).toBeTruthy();
    expect(submitInit.method).toBe('POST');
  });

  it('adds the returned cursors to the run, event, and command reads', async () => {
    const fetchImpl = vi.fn(
      async (_input: RequestInfo | URL, _init?: RequestInit) => jsonResponse({}),
    );
    const api = createHttpApi(7, fetchImpl as typeof fetch);

    await api.listRuns(3, 10);
    await api.listEvents(10, 5);
    await api.listCommands(10, 7);
    await api.getCommand(10, 99);

    expect(fetchImpl.mock.calls.map(([input]) => String(input))).toEqual([
      '/v1/agent-runs?taskId=3&max=50&after=10',
      '/v1/agent-runs/10/events?max=200&after=5',
      '/v1/agent-runs/10/commands?max=200&after=7',
      '/v1/agent-runs/10/commands/99',
    ]);
  });

  it('keeps a 403 capability refusal as data for the surface', async () => {
    const fetchImpl = vi.fn(async () =>
      jsonResponse(
        {
          title: 'Capability required',
          detail: "This request requires the 'kill' capability.",
          reason: 'CapabilityRequired',
          capability: 'kill',
        },
        403,
      ),
    );
    const api = createHttpApi(7, fetchImpl as typeof fetch);

    await expect(
      api.submitCommand(10, { type: 'Kill', expectedRunVersion: 5 }),
    ).rejects.toEqual(
      expect.objectContaining({
        status: 403,
        problem: expect.objectContaining({ capability: 'kill' }),
      }),
    );
    await expect(
      api.submitCommand(10, { type: 'Kill', expectedRunVersion: 5 }),
    ).rejects.toBeInstanceOf(ApiError);
  });
});

describe('login', () => {
  it('posts the configured credentials and receives only the session expiry', async () => {
    const fetchImpl = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) =>
      jsonResponse({ expiresAt: '2026-12-10T16:00:00Z' }),
    );

    const response = await login('local-operator', 'secret', fetchImpl as typeof fetch);

    // The token is the HttpOnly cookie the browser stored; the body must not carry it. ADR-0048.
    expect(response.expiresAt).toBe('2026-12-10T16:00:00Z');
    expect(response).not.toHaveProperty('token');
    expect(fetchImpl).toHaveBeenCalledWith('/v1/auth/login', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { Accept: 'application/json', 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'local-operator', password: 'secret' }),
    });
  });

  it('keeps a 401 as an ApiError rather than a signed-in session', async () => {
    const fetchImpl = vi.fn(async () =>
      jsonResponse(
        {
          title: 'Authentication failed',
          detail: 'The username or password is not valid.',
          reason: 'InvalidCredentials',
        },
        401,
      ),
    );

    await expect(
      login('local-operator', 'wrong', fetchImpl as typeof fetch),
    ).rejects.toEqual(
      expect.objectContaining({
        status: 401,
        problem: expect.objectContaining({ reason: 'InvalidCredentials' }),
      }),
    );
  });
});
