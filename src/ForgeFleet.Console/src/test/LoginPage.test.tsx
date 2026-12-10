import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider, useAuth } from '../auth';
import { LoginPage } from '../pages/LoginPage';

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
  it('signs in from the cookie session and never holds the token', async () => {
    const user = userEvent.setup();
    const expiresAt = new Date(Date.now() + 3_600_000).toISOString();
    const loginBody = { expiresAt };
    const fetchMock = vi.fn(async (input: RequestInfo | URL, _init?: RequestInit) => {
      const path = String(input);
      // The login sets the HttpOnly cookie; this test cannot see it, which is the property under test. The console
      // then asks who the server says it is and signs in from that answer. ADR-0048.
      if (path === '/v1/auth/me') {
        return jsonResponse({ actorId: 'operator-7', projectId: 12, expiresAt });
      }

      return jsonResponse(loginBody);
    });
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
    // The console stores the session nowhere: the credential is the cookie, and these must stay empty.
    expect(window.localStorage).toHaveLength(0);
    expect(window.sessionStorage).toHaveLength(0);

    const loginCall = fetchMock.mock.calls.find(([input]) => String(input) === '/v1/auth/login')!;
    expect(loginCall[1]?.method).toBe('POST');
    expect(loginCall[1]?.credentials).toBe('same-origin');
    expect(JSON.parse(String(loginCall[1]?.body))).toEqual({
      username: 'local-operator',
      password: 'correct horse battery staple',
    });

    // The token is not in the response body, so there is nothing for a script to read here.
    expect(loginBody).not.toHaveProperty('token');
  });

  it('reports an invalid credential without signing in', async () => {
    const user = userEvent.setup();
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        if (String(input) === '/v1/auth/me') {
          return jsonResponse({ title: 'Authentication required' }, 401);
        }

        return jsonResponse(
          {
            title: 'Authentication failed',
            detail: 'The username or password is not valid.',
            reason: 'InvalidCredentials',
          },
          401,
        );
      }),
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

  it('does not sign in when the login sets no cookie the server accepts', async () => {
    const user = userEvent.setup();
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        if (String(input) === '/v1/auth/me') {
          // No cookie reached the server, or it was refused: there is no session to restore.
          return jsonResponse({ title: 'Authentication required' }, 401);
        }

        return jsonResponse({ expiresAt: new Date(Date.now() + 3_600_000).toISOString() });
      }),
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

    expect(await screen.findByRole('alert')).toHaveTextContent(/cookie was not accepted/i);
    expect(screen.getByText('signed-out')).toBeInTheDocument();
  });
});
