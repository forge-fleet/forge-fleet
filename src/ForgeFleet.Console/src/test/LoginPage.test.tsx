import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider, useAuth } from '../auth';
import { LoginPage } from '../pages/LoginPage';
import { makeToken } from './fakes';

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

function SessionProbe() {
  const { session } = useAuth();
  return (
    <p>
      {session === null
        ? 'signed-out'
        : `signed-in:${session.actorId}:${session.projectId}`}
    </p>
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('LoginPage', () => {
  it('exchanges credentials for a token and holds it in memory instead of localStorage', async () => {
    const user = userEvent.setup();
    const fetchMock = vi.fn(async (_input: RequestInfo | URL, _init?: RequestInit) =>
      jsonResponse({
        token: makeToken(12, 'operator-7'),
        expiresAt: new Date(Date.now() + 3_600_000).toISOString(),
      }),
    );
    vi.stubGlobal('fetch', fetchMock);

    render(
      <AuthProvider>
        <LoginPage />
        <SessionProbe />
      </AuthProvider>,
    );

    await user.type(screen.getByLabelText('Username'), 'local-operator');
    await user.type(screen.getByLabelText('Password'), 'correct horse battery staple');
    await user.click(screen.getByRole('button', { name: 'Sign in' }));

    expect(await screen.findByText('signed-in:operator-7:12')).toBeInTheDocument();
    expect(window.localStorage.length).toBe(0);
    expect(window.sessionStorage.length).toBe(0);

    const [path, init] = fetchMock.mock.calls[0]!;
    expect(path).toBe('/v1/auth/login');
    expect(init?.method).toBe('POST');
    expect(JSON.parse(String(init?.body))).toEqual({
      username: 'local-operator',
      password: 'correct horse battery staple',
    });
  });

  it('reports an invalid credential without signing in', async () => {
    const user = userEvent.setup();
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        jsonResponse(
          {
            title: 'Authentication failed',
            detail: 'The username or password is not valid.',
            reason: 'InvalidCredentials',
          },
          401,
        ),
      ),
    );

    render(
      <AuthProvider>
        <LoginPage />
        <SessionProbe />
      </AuthProvider>,
    );

    await user.type(screen.getByLabelText('Username'), 'local-operator');
    await user.type(screen.getByLabelText('Password'), 'wrong');
    await user.click(screen.getByRole('button', { name: 'Sign in' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(
      /username or password is not valid/i,
    );
    expect(screen.getByText('signed-out')).toBeInTheDocument();
  });

  it('refuses a token that carries no project claim', async () => {
    const user = userEvent.setup();
    const encode = (value: object) => btoa(JSON.stringify(value)).replaceAll('=', '');
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        jsonResponse({
          token: `${encode({ alg: 'none' })}.${encode({ sub: 'operator-7' })}.signature`,
          expiresAt: new Date(Date.now() + 3_600_000).toISOString(),
        }),
      ),
    );

    render(
      <AuthProvider>
        <LoginPage />
        <SessionProbe />
      </AuthProvider>,
    );

    await user.type(screen.getByLabelText('Username'), 'local-operator');
    await user.type(screen.getByLabelText('Password'), 'secret');
    await user.click(screen.getByRole('button', { name: 'Sign in' }));

    expect(await screen.findByRole('alert')).toHaveTextContent(/project claim/);
    expect(screen.getByText('signed-out')).toBeInTheDocument();
  });
});
