import '@testing-library/jest-dom/vitest';
import { cleanup } from '@testing-library/react';
import { afterEach, vi } from 'vitest';

// The console has no API in a component test. Only the module-level auth calls (the session restore and sign-out)
// reach for the network outside a stubbed `fetch`, so a blanket refusal turns them into a signed-out answer instead of
// an unresolved promise. A test that wants a session stubs `fetch` itself, which shadows this.
vi.stubGlobal(
  'fetch',
  vi.fn(async () => new Response(null, { status: 401 })),
);

afterEach(() => {
  cleanup();
  window.localStorage.clear();
  window.sessionStorage.clear();
});
