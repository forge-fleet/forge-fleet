import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { AuthProvider, useAuth } from '../auth';
import { LoginPage } from '../pages/LoginPage';
import { makeToken } from './fakes';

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

describe('LoginPage', () => {
  it('holds the token in memory instead of localStorage', async () => {
    const user = userEvent.setup();
    render(
      <AuthProvider>
        <LoginPage />
        <SessionProbe />
      </AuthProvider>,
    );

    await user.type(screen.getByLabelText('Operator token'), makeToken(12, 'operator-7'));
    await user.click(screen.getByRole('button', { name: 'Sign in' }));

    expect(screen.getByText('signed-in:operator-7:12')).toBeInTheDocument();
    expect(window.localStorage.length).toBe(0);
    expect(window.sessionStorage.length).toBe(0);
  });

  it('refuses a token that carries no project claim', async () => {
    const user = userEvent.setup();
    const encode = (value: object) => btoa(JSON.stringify(value)).replaceAll('=', '');
    render(
      <AuthProvider>
        <LoginPage />
      </AuthProvider>,
    );

    await user.type(
      screen.getByLabelText('Operator token'),
      `${encode({ alg: 'none' })}.${encode({ sub: 'operator-7' })}.signature`,
    );
    await user.click(screen.getByRole('button', { name: 'Sign in' }));

    expect(screen.getByRole('alert')).toHaveTextContent(/project claim/);
  });
});
