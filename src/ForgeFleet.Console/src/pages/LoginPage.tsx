import { useState } from 'react';
import { currentOperator, login } from '../api';
import { useAuth } from '../auth';

/**
 * The credentials are exchanged at POST /v1/auth/login for an HttpOnly session cookie. The page never holds the token,
 * a reload restores the session from the cookie, and a 401 on any later read returns the operator here. SPEC §16.10,
 * ADR-0003, ADR-0048.
 */
export function LoginPage() {
  const { signIn } = useAuth();
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);

  return (
    <main className="login-page">
      <h1>Forge Fleet Console</h1>
      <p className="muted">
        Sign in with the operator account configured on the Control Plane. The session is kept in an HttpOnly cookie,
        so a reload stays signed in and script cannot read the token.
      </p>
      <form
        onSubmit={(event) => {
          event.preventDefault();
          setSubmitting(true);
          setError(null);

          void login(username.trim(), password)
            .then(() => currentOperator())
            .then((operator) => {
              if (operator === null) {
                throw new Error('The session cookie was not accepted.');
              }

              signIn({ actorId: operator.actorId, projectId: operator.projectId });
            })
            .catch((signInError: unknown) => {
              setError(
                signInError instanceof Error
                  ? signInError.message
                  : 'The Control Plane could not be reached.',
              );
            })
            .finally(() => setSubmitting(false));
        }}
      >
        <label htmlFor="operator-username">Username</label>
        <input
          id="operator-username"
          autoComplete="username"
          value={username}
          onChange={(event) => setUsername(event.target.value)}
          required
        />
        <label htmlFor="operator-password">Password</label>
        <input
          id="operator-password"
          type="password"
          autoComplete="current-password"
          value={password}
          onChange={(event) => setPassword(event.target.value)}
          required
        />
        <button type="submit" disabled={submitting}>
          {submitting ? 'Signing in…' : 'Sign in'}
        </button>
      </form>
      {error ? (
        <p className="form-error" role="alert">
          {error}
        </p>
      ) : null}
      <p className="muted">
        The token carries only the project and capabilities the Control Plane assigns. This page derives no
        authorization.
      </p>
    </main>
  );
}
