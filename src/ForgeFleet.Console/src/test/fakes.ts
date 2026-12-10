import { vi } from 'vitest';
import type { ConsoleApi } from '../api';
import type {
  AgentCommandType,
  AgentEvent,
  AgentRunSummary,
  CommandPermission,
  CommandInspection,
  CommandPermissions,
  CommandSummary,
  Task,
} from '../types';

export function makeToken(project = 7, actor = 'operator-42'): string {
  const encode = (value: object) =>
    btoa(JSON.stringify(value)).replaceAll('=', '').replaceAll('+', '-').replaceAll('/', '_');

  return `${encode({ alg: 'HS256', typ: 'JWT' })}.${encode({ sub: actor, project: String(project) })}.signature`;
}

export function makeTask(overrides: Partial<Task> = {}): Task {
  return {
    taskId: 3,
    projectId: 7,
    state: 'Ready',
    requirementsRevision: 1,
    instruction: 'Implement the task detail page.',
    repositoryUrl: 'https://github.com/acme/repo.git',
    branch: 'main',
    createdAt: new Date(Date.now() - 60_000).toISOString(),
    updatedAt: new Date(Date.now() - 60_000).toISOString(),
    ...overrides,
  };
}

export function makeRun(overrides: Partial<AgentRunSummary> = {}): AgentRunSummary {
  return {
    runId: 10,
    taskId: 3,
    requirementsRevision: 1,
    agentId: 'developer',
    attemptId: 'attempt-1',
    state: 'Running',
    outcome: null,
    cleanupStatus: 'Pending',
    version: 5,
    leaseEpoch: 2,
    leaseHeartbeatAt: new Date(Date.now() - 30_000).toISOString(),
    leaseExpiresAt: new Date(Date.now() + 30_000).toISOString(),
    createdAt: new Date(Date.now() - 120_000).toISOString(),
    deadline: new Date(Date.now() + 3_600_000).toISOString(),
    startedAt: new Date(Date.now() - 90_000).toISOString(),
    finishedAt: null,
    ...overrides,
  };
}

export function makeCommand(overrides: Partial<CommandSummary> = {}): CommandSummary {
  return {
    commandId: 1,
    runId: 10,
    sequence: 1,
    type: 'Steer',
    mode: 'Enqueue',
    actorId: 'operator-42',
    createdAt: new Date(Date.now() - 10_000).toISOString(),
    expiresAt: new Date(Date.now() + 900_000).toISOString(),
    deliveryStatus: 'Accepted',
    leaseEpoch: null,
    ...overrides,
  };
}

export function makeInspection(overrides: Partial<CommandInspection> = {}): CommandInspection {
  return {
    commandId: 1,
    runId: 10,
    sequence: 1,
    type: 'Steer',
    mode: 'Enqueue',
    actorId: 'operator-42',
    createdAt: new Date(Date.now() - 10_000).toISOString(),
    expiresAt: new Date(Date.now() + 900_000).toISOString(),
    expectedRunVersion: 5,
    deliveryStatus: 'Accepted',
    leaseEpoch: null,
    deliveryAttempt: 0,
    deliveredAt: null,
    acknowledgedAt: null,
    result: null,
    errorCode: null,
    ...overrides,
  };
}

export function makeEvent(overrides: Partial<AgentEvent> = {}): AgentEvent {
  return {
    eventId: 1,
    runId: 10,
    sequence: 1,
    type: 'RunStarted',
    source: 'Observed',
    occurredAt: new Date(Date.now() - 60_000).toISOString(),
    payload: null,
    ...overrides,
  };
}

const commandTypes: AgentCommandType[] = [
  'Steer',
  'Pause',
  'Resume',
  'Checkpoint',
  'RequestStatus',
  'ExtendBudget',
  'Finalize',
  'Cancel',
  'Kill',
];

export function makePermissions(
  overrides: Partial<Record<AgentCommandType, Partial<CommandPermission>>> = {},
  runId = 10,
): CommandPermissions {
  return {
    runId,
    state: 'Running',
    commands: commandTypes.map((type) => ({
      type,
      allowed: false,
      reason: 'StateMachine',
      capability: null,
      confirmation: type === 'Steer' ? 'NotRequired' : 'Required',
      ...overrides[type],
    })),
    deliveryModes: {
      status: 'unknown',
      reason: 'No adapter has reported.',
      modes: { Immediate: null, Enqueue: null, RestartFromCheckpoint: null },
    },
  };
}

export function fakeApi(overrides: Partial<ConsoleApi> = {}): ConsoleApi {
  const base: ConsoleApi = {
    listTasks: vi.fn(async () => ({ nextTaskId: null, hasMore: false, tasks: [] })),
    getTask: vi.fn(async () => makeTask()),
    listRuns: vi.fn(async () => ({ nextRunId: null, hasMore: false, runs: [makeRun()] })),
    listEvents: vi.fn(async () => ({
      runId: 10,
      nextSequence: 0,
      hasMore: false,
      historyExpired: false,
      events: [],
    })),
    listCommands: vi.fn(async () => ({
      runId: 10,
      nextSequence: 0,
      hasMore: false,
      commands: [],
    })),
    getCommand: vi.fn(async (_runId: number, commandId: number) =>
      makeInspection({ commandId }),
    ),
    getCommandPermissions: vi.fn(async () => makePermissions()),
    submitCommand: vi.fn(async () => ({
      commandId: 99,
      runId: 10,
      status: 'Accepted',
      sequence: 1,
    })),
  };

  return { ...base, ...overrides };
}
