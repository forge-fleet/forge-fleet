export type TaskState = 'Proposed' | 'Ready' | 'Running' | 'Completed' | 'Cancelled' | 'Failed';

export type AgentRunState =
  | 'Pending'
  | 'Starting'
  | 'Running'
  | 'Pausing'
  | 'Paused'
  | 'Finalizing'
  | 'Terminating'
  | 'Checkpointing'
  | 'Finished';

export type AgentRunOutcome =
  | 'Completed'
  | 'BudgetExceeded'
  | 'Cancelled'
  | 'Killed'
  | 'Failed'
  | 'Lost';

export type CleanupStatus = 'Pending' | 'InProgress' | 'Succeeded' | 'Failed';

export type AgentEventSource = 'Observed' | 'SelfReported';

export type AgentCommandType =
  | 'Steer'
  | 'Pause'
  | 'Resume'
  | 'Checkpoint'
  | 'RequestStatus'
  | 'ExtendBudget'
  | 'Finalize'
  | 'Cancel'
  | 'Kill';

export type DeliveryMode = 'Immediate' | 'Enqueue' | 'RestartFromCheckpoint';

export type CommandDeliveryStatus =
  | 'Accepted'
  | 'Delivered'
  | 'Acknowledged'
  | 'Applied'
  | 'Rejected'
  | 'Expired'
  | 'Failed'
  | 'Superseded';

export type CommandConfirmation =
  | 'NotRequired'
  | 'Required'
  | 'RequiredExceptIncidentAutomation';

export interface TaskSummary {
  taskId: number;
  projectId: number;
  state: TaskState;
  requirementsRevision: number;
  createdAt: string;
  updatedAt: string;
}

export interface TaskPage {
  nextTaskId: number | null;
  hasMore: boolean;
  tasks: TaskSummary[];
}

/**
 * The body of POST /v1/auth/login. There is no token: it is set as an HttpOnly cookie the page cannot read, so this
 * carries only when the session ends. ADR-0048.
 */
export interface LoginResponse {
  expiresAt: string;
}

/**
 * The body of GET /v1/auth/me: who the server says the cookie's caller is. There is no expiry field; an expired
 * session is a 401, which is the only signal the console acts on. ADR-0048.
 */
export interface OperatorSession {
  actorId: string;
  projectId: number;
}

export interface Task {
  taskId: number;
  projectId: number;
  state: TaskState;
  requirementsRevision: number;
  instruction: string;
  repositoryUrl: string;
  branch: string;
  createdAt: string;
  updatedAt: string;
}

/**
 * A run row from GET /v1/agent-runs. The live-lease fields are what let the console tell a
 * heartbeat-expired run from one that is merely waiting: no lease is not the same as a lapsed one.
 */
export interface AgentRunSummary {
  runId: number;
  taskId: number;
  requirementsRevision: number;
  agentId: string;
  attemptId: string;
  state: AgentRunState;
  outcome: AgentRunOutcome | null;
  cleanupStatus: CleanupStatus;
  version: number;
  leaseEpoch: number;
  leaseHeartbeatAt: string | null;
  leaseExpiresAt: string | null;
  createdAt: string;
  deadline: string;
  startedAt: string | null;
  finishedAt: string | null;
}

export interface AgentRunPage {
  nextRunId: number | null;
  hasMore: boolean;
  runs: AgentRunSummary[];
}

export interface AgentEvent {
  eventId: number;
  runId: number;
  sequence: number;
  type: string;
  source: AgentEventSource;
  occurredAt: string;
  payload: string | null;
}

export interface AgentEventPage {
  runId: number;
  nextSequence: number;
  hasMore: boolean;
  historyExpired: boolean;
  events: AgentEvent[];
}

export interface CommandSummary {
  commandId: number;
  runId: number;
  sequence: number;
  type: AgentCommandType;
  mode: DeliveryMode;
  actorId: string;
  createdAt: string;
  expiresAt: string;
  deliveryStatus: CommandDeliveryStatus;
  /** Omitted until a worker is handed the command; absence means not delivered. */
  leaseEpoch?: number | null;
}

export interface CommandListPage {
  runId: number;
  nextSequence: number;
  hasMore: boolean;
  commands: CommandSummary[];
}

export interface CommandInspection {
  commandId: number;
  runId: number;
  sequence: number;
  type: AgentCommandType;
  mode: DeliveryMode;
  actorId: string;
  createdAt: string;
  expiresAt: string;
  expectedRunVersion: number;
  deliveryStatus: CommandDeliveryStatus;
  leaseEpoch: number | null;
  deliveryAttempt: number;
  deliveredAt: string | null;
  acknowledgedAt: string | null;
  result: string | null;
  errorCode: string | null;
}

export interface CommandPermission {
  type: AgentCommandType;
  allowed: boolean;
  reason: string | null;
  capability: string | null;
  confirmation: CommandConfirmation;
}

export interface CommandPermissions {
  runId: number;
  state: AgentRunState;
  commands: CommandPermission[];
  deliveryModes: {
    status: string;
    reason: string | null;
    modes: Record<DeliveryMode, boolean | null>;
  };
}

export interface CommandAccepted {
  commandId: number;
  runId: number;
  status: string;
  sequence: number;
}

export interface SubmitCommand {
  type: AgentCommandType;
  expectedRunVersion: number;
  mode?: DeliveryMode;
  message?: string;
  inputTokenLimit?: number;
  outputTokenLimit?: number;
  requestLimit?: number;
  maxConcurrentRequests?: number;
}

export interface ProblemDetails {
  title?: string;
  detail?: string;
  status?: number;
  reason?: string;
  capability?: string;
}
