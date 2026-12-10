// The one address this image's processes may listen on. Containers in a Pod share a network namespace, so the
// sidecar Supervisor reaches this listener at 127.0.0.1 and nothing outside the Pod can. A wildcard address would
// be reachable from any Pod that can route to this node, which is the difference the loopback makes (ADR-0045).
export const LOOPBACK = '127.0.0.1';

// Reads a positive integer from the environment. A malformed value is a startup refusal, not a fallback: a bridge
// listening somewhere else than the Supervisor expects is a session that never starts.
export function positiveInteger(environment, name, fallback, { max } = {}) {
  const raw = environment[name];
  if (raw === undefined || raw === '') {
    return fallback;
  }

  const value = Number(raw);
  if (!Number.isInteger(value) || value <= 0 || (max !== undefined && value > max)) {
    const bound = max === undefined ? '' : ` no greater than ${max}`;
    throw new Error(`${name} must be a positive integer${bound}, got '${raw}'`);
  }

  return value;
}

// Kills the process group a detached child leads, so a tool's grandchild is reaped with its parent rather than
// left sleeping in the Pod. A negative pid is the group; pid 1 and a non-integer are refused because they would
// address something this process does not own.
export function killProcessGroup(pid, signal = 'SIGKILL') {
  if (!Number.isInteger(pid) || pid <= 1) {
    return;
  }

  try {
    process.kill(-pid, signal);
  } catch {
    // ESRCH: the whole group is already gone, which is the outcome this call wanted.
  }
}
