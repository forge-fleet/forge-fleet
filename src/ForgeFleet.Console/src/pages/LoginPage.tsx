import { useState } from 'react';
import { useAuth } from '../auth';

/**
 * The token is held in React state only, never in localStorage, sessionStorage, or a cookie.
 * The Control Plane stays the authority that validates it. SPEC §16.10, ADR-0003.
 */
export function LoginPage() {
  const { signIn } = useAuth();
  const [token, setToken] = useState('');
  const [error, setError] = useState<string | null>(null);

  return (
    <main className="login-page">
      <h1>Forge Fleet Console</h1>
      <p className="muted">
        Sign in with an operator JWT that carries your <code>project</code> claim. The token is
        kept in memory for this tab and is discarded when the page is reloaded.
      </p>
      <form
        onSubmit={(event) => {
          event.preventDefault();

          try {
            signIn(token.trim());
          } catch (signInError) {
            setError(
              signInError instanceof Error ? signInError.message : 'The token could not be read.',
            );
          }
        }}
      >
        <label htmlFor="operator-token">Operator token</label>
        <textarea
          id="operator-token"
          value={token}
          onChange={(event) => setToken(event.target.value)}
          required
        />
        <button type="submit">Sign in</button>
      </form>
      {error ? (
        <p className="form-error" role="alert">
          {error}
        </p>
      ) : null}
      <p className="muted">
        Mint one locally with <code>dotnet user-jwts create</code> and the <code>project</code>,
        <code>capabilities</code> claims described in the README.
      </p>
    </main>
  );
}
