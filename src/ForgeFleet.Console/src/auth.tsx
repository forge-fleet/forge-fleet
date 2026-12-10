import { createContext, useCallback, useContext, useEffect, useMemo, useState } from 'react';
import type { ReactNode } from 'react';
import { currentOperator, logout } from './api';

export interface ConsoleSession {
  projectId: number;
  actorId: string;
}

interface AuthValue {
  session: ConsoleSession | null;
  /** True until the first `GET /v1/auth/me` settles, so a reload does not flash the sign-in form. */
  restoring: boolean;
  signIn(session: ConsoleSession): void;
  signOut(): void;
}

const AuthContext = createContext<AuthValue | null>(null);

/**
 * The session is what the server says the caller is: `GET /v1/auth/me` returns the actor and project it read from the
 * HttpOnly cookie's claims. The console never holds the token, so there is nothing to decode here and nothing script
 * could steal. ADR-0048.
 */
export function AuthProvider({
  children,
  initialSession,
}: Readonly<{
  children: ReactNode;
  /** A session a test already established, so it does not have to stub the restore call. */
  initialSession?: ConsoleSession | null;
}>) {
  const [session, setSession] = useState<ConsoleSession | null>(initialSession ?? null);
  const [restoring, setRestoring] = useState(initialSession === undefined);

  useEffect(() => {
    if (initialSession !== undefined) {
      return;
    }

    let cancelled = false;

    void currentOperator()
      .then((operator) => {
        if (!cancelled && operator !== null) {
          setSession(operator);
        }
      })
      .finally(() => {
        if (!cancelled) {
          setRestoring(false);
        }
      });

    return () => {
      cancelled = true;
    };
  }, [initialSession]);

  const signIn = useCallback((next: ConsoleSession) => setSession(next), []);

  const signOut = useCallback(() => {
    // Clear the cookie before dropping the client session, so a reload cannot restore it. A failed call still signs
    // the console out locally: the cookie may be gone already, which is the state sign-out wants.
    void logout().finally(() => setSession(null));
  }, []);

  const value = useMemo(
    () => ({ session, restoring, signIn, signOut }),
    [session, restoring, signIn, signOut],
  );

  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
}

export function useAuth(): AuthValue {
  const value = useContext(AuthContext);
  if (value === null) {
    throw new Error('useAuth must be used inside AuthProvider.');
  }

  return value;
}
