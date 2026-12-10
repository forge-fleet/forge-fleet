import type { AgentRunSummary } from './types';

export function formatInstant(value: string | null): string {
  if (value === null) {
    return '—';
  }

  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : date.toLocaleString();
}

/**
 * A run with a lapsed live lease is offline: its worker stopped heartbeating, so the platform
 * cannot vouch for it. A past deadline is the same answer for a run that never got a lease.
 * A Pending run with no lease is waiting, not offline.
 */
export function isRunOffline(run: AgentRunSummary, now: number = Date.now()): boolean {
  if (run.state === 'Finished') {
    return false;
  }

  const leaseExpiresAt = run.leaseExpiresAt ? new Date(run.leaseExpiresAt).getTime() : null;
  if (leaseExpiresAt !== null && Number.isFinite(leaseExpiresAt) && leaseExpiresAt <= now) {
    return true;
  }

  const deadline = new Date(run.deadline).getTime();
  return Number.isFinite(deadline) && deadline <= now;
}

export function offlineReason(run: AgentRunSummary, now: number = Date.now()): string {
  const leaseExpiresAt = run.leaseExpiresAt ? new Date(run.leaseExpiresAt).getTime() : null;
  if (leaseExpiresAt !== null && Number.isFinite(leaseExpiresAt) && leaseExpiresAt <= now) {
    return 'heartbeat expired';
  }

  return 'deadline passed';
}
