import { useMemo } from 'react';
import { Link, Route, Routes } from 'react-router-dom';
import { createHttpApi } from './api';
import { ApiProvider } from './apiContext';
import { useAuth } from './auth';
import { LoginPage } from './pages/LoginPage';
import { TaskDetailPage } from './pages/TaskDetailPage';
import { TaskListPage } from './pages/TaskListPage';

export function App() {
  const { session, restoring, signOut } = useAuth();
  const api = useMemo(
    () => (session === null ? null : createHttpApi(session.projectId)),
    [session],
  );

  // A reload starts with no session until GET /v1/auth/me answers from the cookie. Rendering the form during that
  // window is what made a signed-in reload look signed out; the placeholder is the honest state. ADR-0048.
  if (restoring) {
    return <p className="muted">Restoring your session…</p>;
  }

  if (session === null || api === null) {
    return <LoginPage />;
  }

  return (
    <ApiProvider value={api}>
      <div className="app-shell">
        <header className="app-header">
          <Link to="/" className="brand">
            Forge Fleet
          </Link>
          <span className="muted">
            {session.actorId} · project {session.projectId}
          </span>
          <button type="button" onClick={signOut}>
            Sign out
          </button>
        </header>
        <main className="app-main">
          <Routes>
            <Route path="/" element={<TaskListPage />} />
            <Route path="/tasks/:taskId" element={<TaskDetailPage />} />
            <Route path="*" element={<p>That page does not exist.</p>} />
          </Routes>
        </main>
      </div>
    </ApiProvider>
  );
}
