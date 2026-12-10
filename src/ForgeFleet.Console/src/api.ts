import type {
  AgentEventPage,
  AgentRunPage,
  CommandAccepted,
  CommandInspection,
  CommandListPage,
  CommandPermissions,
  LoginResponse,
  OperatorSession,
  ProblemDetails,
  SubmitCommand,
  Task,
  TaskPage,
} from './types';

/** The token was rejected; the console must return to sign-in rather than retry. */
export class UnauthorizedError extends Error {
  constructor() {
    super('The operator token was rejected.');
    this.name = 'UnauthorizedError';
  }
}

/** A non-2xx answer whose ProblemDetails body is the refusal a surface must render. */
export class ApiError extends Error {
  readonly status: number;
  readonly problem: ProblemDetails;

  constructor(status: number, problem: ProblemDetails) {
    super(problem.detail ?? problem.title ?? `The request failed with ${status}.`);
    this.name = 'ApiError';
    this.status = status;
    this.problem = problem;
  }
}

/**
 * The reads and the one write the task detail surface needs. Keeping this behind an interface
 * is what lets the component tests assert exactly which endpoint an action came from.
 */
export interface ConsoleApi {
  listTasks(after?: number): Promise<TaskPage>;
  getTask(taskId: number): Promise<Task>;
  listRuns(taskId: number, after?: number): Promise<AgentRunPage>;
  listEvents(runId: number, after?: number): Promise<AgentEventPage>;
  listCommands(runId: number, after?: number): Promise<CommandListPage>;
  getCommand(runId: number, commandId: number): Promise<CommandInspection>;
  getCommandPermissions(runId: number): Promise<CommandPermissions>;
  submitCommand(runId: number, command: SubmitCommand): Promise<CommandAccepted>;
}

async function readProblem(response: Response): Promise<ProblemDetails> {
  try {
    return (await response.json()) as ProblemDetails;
  } catch {
    return {};
  }
}

function newIdempotencyKey(): string {
  if (typeof globalThis.crypto?.randomUUID === 'function') {
    return globalThis.crypto.randomUUID();
  }

  return `console-${Date.now().toString(36)}-${Math.random().toString(36).slice(2)}`;
}

export function createHttpApi(
  projectId: number,
  fetchImpl: typeof fetch = fetch,
): ConsoleApi {
  async function request<T>(path: string, init?: RequestInit): Promise<T> {
    const headers = new Headers(init?.headers);
    headers.set('Accept', 'application/json');
    if (init?.body && !headers.has('Content-Type')) {
      headers.set('Content-Type', 'application/json');
    }

    // The credential is the HttpOnly session cookie, which the browser attaches to a same-origin request on its own.
    // Sending it explicitly is not possible and is the point: script cannot read it. ADR-0048.
    const response = await fetchImpl(path, { ...init, headers, credentials: 'same-origin' });

    if (response.status === 401) {
      throw new UnauthorizedError();
    }

    if (!response.ok) {
      throw new ApiError(response.status, await readProblem(response));
    }

    return (await response.json()) as T;
  }

  return {
    listTasks: (after) =>
      request<TaskPage>(
        `/v1/projects/${projectId}/tasks?max=50${after ? `&after=${after}` : ''}`,
      ),
    getTask: (taskId) => request<Task>(`/v1/tasks/${taskId}`),
    listRuns: (taskId, after) =>
      request<AgentRunPage>(
        `/v1/agent-runs?taskId=${taskId}&max=50${after ? `&after=${after}` : ''}`,
      ),
    listEvents: (runId, after) =>
      request<AgentEventPage>(
        `/v1/agent-runs/${runId}/events?max=200${after ? `&after=${after}` : ''}`,
      ),
    listCommands: (runId, after) =>
      request<CommandListPage>(
        `/v1/agent-runs/${runId}/commands?max=200${after ? `&after=${after}` : ''}`,
      ),
    getCommand: (runId, commandId) =>
      request<CommandInspection>(`/v1/agent-runs/${runId}/commands/${commandId}`),
    getCommandPermissions: (runId) =>
      request<CommandPermissions>(`/v1/agent-runs/${runId}/command-permissions`),
    submitCommand: (runId, command) =>
      request<CommandAccepted>(`/v1/agent-runs/${runId}/commands`, {
        method: 'POST',
        headers: { 'Idempotency-Key': newIdempotencyKey() },
        body: JSON.stringify(command),
      }),
  };
}

/**
 * Exchanges operator credentials for a session. The request carries no project or capability; the server takes both
 * from the stored user, sets the HttpOnly cookie, and returns only when the session ends. ADR-0048.
 */
export async function login(
  username: string,
  password: string,
  fetchImpl: typeof fetch = fetch,
): Promise<LoginResponse> {
  const response = await fetchImpl('/v1/auth/login', {
    method: 'POST',
    credentials: 'same-origin',
    headers: {
      Accept: 'application/json',
      'Content-Type': 'application/json',
    },
    body: JSON.stringify({ username, password }),
  });

  if (!response.ok) {
    throw new ApiError(response.status, await readProblem(response));
  }

  return (await response.json()) as LoginResponse;
}

/** Reads who the current session is, or null when the cookie is absent or refused. ADR-0048. */
export async function currentOperator(fetchImpl: typeof fetch = fetch): Promise<OperatorSession | null> {
  const response = await fetchImpl('/v1/auth/me', {
    credentials: 'same-origin',
    headers: { Accept: 'application/json' },
  });

  if (response.status === 401) {
    return null;
  }

  if (!response.ok) {
    throw new ApiError(response.status, await readProblem(response));
  }

  return (await response.json()) as OperatorSession;
}

/** Clears the session cookie. Idempotent and safe to call when already signed out. ADR-0048. */
export async function logout(fetchImpl: typeof fetch = fetch): Promise<void> {
  await fetchImpl('/v1/auth/logout', { method: 'POST', credentials: 'same-origin' });
}
