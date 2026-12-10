// The listener that carries one Supervisor session at a time. It is the only socket this image opens for the
// Supervisor, and it binds literal loopback: nothing outside the Pod can reach it, and a test asserts the address is
// not 0.0.0.0 (ADR-0045).

import net from 'node:net';
import { serveSession } from './bridge.mjs';
import { LOOPBACK, positiveInteger } from './loopback.mjs';

export const DEFAULT_PORT = 43124;
export const DEFAULT_GRACE_MS = 5000;
export const DEFAULT_START_FRAME_MS = 10000;

// The listener is created unbound; the caller's `listen` decides the port. `startBridge` binds the configured one, and a
// test binds 0 to get an ephemeral port, so the port is deliberately not a parameter here.
export function createBridgeServer({ graceMs, startFrameMs = DEFAULT_START_FRAME_MS, log }) {
  let busy = false;
  let busyLogged = false;

  // One line while the bridge is occupied, not one per attempt: the Supervisor retries, and the operator needs to know
  // the slot is held, not how many times it was asked. Reset when a session starts so a later busy period logs again.
  const logOnce = (kind) => {
    if (kind === 'busy' && !busyLogged) {
      busyLogged = true;
      log('refusing a connection: a session is already active');
    }
  };

  const server = net.createServer({ allowHalfOpen: true }, (socket) => {
    // One session at a time, never two writers to the same Pi. A connection that arrives while a session is live is
    // refused, not queued: the Supervisor's transport retries a reset until its start timeout, so a refusal while the
    // bridge is still reaping the previous Pi's process group is an ordinary retry rather than a start failure. A queue
    // would let any loopback client — including the untrusted agent — hold a place the Supervisor needs.
    if (busy) {
      // A record rather than a bare close. The Supervisor retries a connection reset until its start timeout, so a
      // silent close would be indistinguishable from a broken bridge and would be retried for the whole deadline. An
      // explicit refusal is a single retry after a short wait, not a flood of connects. ADR-0045.
      logOnce('busy');
      if (!socket.destroyed) {
        socket.end(`${JSON.stringify({ type: 'event', event: 'busy' })}\n`);
      }
      return;
    }

    busy = true;
    busyLogged = false;
    serveSession(socket, {
      graceMs,
      startFrameMs,
      log,
      listenAddress: `${LOOPBACK}:${server.address().port}`,
      onRelease: () => {
        busy = false;
      },
    });
  });

  server.on('error', (error) => {
    log(`listener failed: ${error.message}`);
    process.exitCode = 1;
  });

  return server;
}

export function startBridge({ environment = process.env, log }) {
  const port = positiveInteger(environment, 'FORGEFLEET_BRIDGE_PORT', DEFAULT_PORT, { max: 65535 });
  const graceMs = positiveInteger(environment, 'FORGEFLEET_BRIDGE_SHUTDOWN_GRACE_MS', DEFAULT_GRACE_MS);
  const startFrameMs = positiveInteger(environment, 'FORGEFLEET_BRIDGE_START_FRAME_MS', DEFAULT_START_FRAME_MS);
  const server = createBridgeServer({ graceMs, startFrameMs, log });

  server.listen(port, LOOPBACK, () => {
    log(`listening on ${LOOPBACK}:${server.address().port}`);
  });

  for (const signal of ['SIGTERM', 'SIGINT']) {
    process.on(signal, () => {
      // The container runtime kills the cgroup, Pi and its descendants included. Closing the listener first makes a
      // Supervisor retry fail fast instead of connecting to a bridge that is about to exit.
      server.close();
      process.exit(0);
    });
  }

  return server;
}
