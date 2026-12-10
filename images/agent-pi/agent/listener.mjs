// The listener that carries one Supervisor session at a time. It is the only socket this image opens for the
// Supervisor, and it binds literal loopback: nothing outside the Pod can reach it, and a test asserts the address is
// not 0.0.0.0 (ADR-0045).

import net from 'node:net';
import { serveSession } from './bridge.mjs';
import { LOOPBACK, positiveInteger } from './loopback.mjs';

export const DEFAULT_PORT = 43124;
export const DEFAULT_GRACE_MS = 5000;

// A Pod has one Supervisor, so more than one waiting connection is a client that is not the Supervisor. The bound keeps
// a stray loopback client from growing a queue, without ever refusing the Supervisor's next session.
const MAX_WAITING = 4;

export function createBridgeServer({ port, graceMs, log }) {
  const waiting = [];
  let busy = false;

  const serveNext = () => {
    if (busy) {
      return;
    }

    const next = waiting.shift();
    if (next === undefined) {
      return;
    }

    busy = true;
    serveSession(next, {
      graceMs,
      log,
      listenAddress: `${LOOPBACK}:${server.address().port}`,
      onRelease: () => {
        busy = false;
        serveNext();
      },
    });
  };

  const server = net.createServer({ allowHalfOpen: true }, (socket) => {
    // One session at a time, never two writers to the same Pi. A connection that arrives while a session is live waits
    // for it to finish rather than being reset: the Supervisor that just stopped a session reconnects while the bridge
    // is still reaping Pi's process group, and a reset there would be a start refusal caused by the previous run.
    if (busy || waiting.length > 0) {
      if (waiting.length >= MAX_WAITING) {
        log('refusing a connection: too many sessions are already waiting');
        socket.destroy();
        return;
      }

      waiting.push(socket);
      return;
    }

    busy = true;
    serveSession(socket, {
      graceMs,
      log,
      listenAddress: `${LOOPBACK}:${server.address().port}`,
      onRelease: () => {
        busy = false;
        serveNext();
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
  const server = createBridgeServer({ port, graceMs, log });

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
