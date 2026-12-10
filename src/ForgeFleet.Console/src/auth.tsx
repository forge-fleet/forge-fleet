import { createContext, useCallback, useContext, useMemo, useState } from 'react';
import type { ReactNode } from 'react';

export interface ConsoleSession {
  token: string;
  projectId: number;
  actorId: string;
}

interface AuthValue {
  session: ConsoleSession | null;
  signIn(token: string): void;
  signOut(): void;
}

interface JwtClaims {
  sub?: unknown;
  nameid?: unknown;
  name?: unknown;
  project?: unknown;
}

const AuthContext = createContext<AuthValue | null>(null);

function decodePayload(token: string): JwtClaims {
  const parts = token.split('.');
  if (parts.length !== 3) {
    throw new Error('The operator token is not a JWT.');
  }

  const payload = parts[1].replaceAll('-', '+').replaceAll('_', '/');
  const padded = payload.padEnd(Math.ceil(payload.length / 4) * 4, '=');
  return JSON.parse(atob(padded)) as JwtClaims;
}

/**
 * Reads the project and actor from the token the API will validate. Decoding here is not
 * authorization: it only lets the console address the caller's own project. The server proves
 * ownership and answers 403/404 when the claim is wrong. ADR-0030.
 */
export function readSession(token: string): ConsoleSession {
  const claims = decodePayload(token);
  const projectClaim = Array.isArray(claims.project) ? claims.project[0] : claims.project;
  const projectId = Number(projectClaim);

  if (!Number.isSafeInteger(projectId) || projectId <= 0) {
    throw new Error('The operator token must carry exactly one numeric project claim.');
  }

  const actor = claims.sub ?? claims.nameid ?? claims.name;
  if (typeof actor !== 'string' || actor.length === 0) {
    throw new Error('The operator token must carry an actor subject.');
  }

  return { token, projectId, actorId: actor };
}

export function AuthProvider({
  children,
  initialToken,
}: {
  children: ReactNode;
  initialToken?: string | null;
}) {
  const [session, setSession] = useState<ConsoleSession | null>(() =>
    initialToken ? readSession(initialToken) : null,
  );

  const signIn = useCallback((token: string) => setSession(readSession(token)), []);
  const signOut = useCallback(() => setSession(null), []);

  const value = useMemo(
    () => ({ session, signIn, signOut }),
    [session, signIn, signOut],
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
