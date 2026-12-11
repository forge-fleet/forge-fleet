// One Supervisor session over the Pod loopback. The bridge is Pi's parent: it spawns Pi, relays bytes in both
// directions without framing them, and owns the process group so closing the connection reaps Pi and its
// grandchildren (ADR-0045).
//
// Framing stays in the Supervisor's PiRpcJsonLineReader. Copying it here would be a second implementation of the
// record bound and the malformed-record resynchronisation, and the two could disagree about where a record ends.

import { spawn } from 'node:child_process';
import { killProcessGroup } from './loopback.mjs';
import { MAX_START_FRAME_BYTES, parseStartFrame, readStartFrameId } from './start-frame.mjs';

const CONTROL = 'control';
const STARTING = 'starting';
const RELAY = 'relay';
const REFUSED = 'refused';

// onRelease is called exactly once, when this session can no longer accept work: Pi exited, the frame was refused, or
// the Supervisor's connection closed. The listener uses it to admit the next session, rather than waiting for the TCP
// close event, which a half-closed socket can delay past the point where the Supervisor has given up.
export function serveSession(socket, { graceMs, startFrameMs, log, listenAddress, onRelease }) {
  let released = false;
  const release = () => {
    if (released) {
      return;
    }

    released = true;
    onRelease();
  };

  socket.setNoDelay(true);

  let control = Buffer.alloc(0);
  let state = CONTROL;
  let child = null;
  let graceTimer = null;

  // The start frame is the only thing that may occupy the slot before Pi exists. A listener is reachable by any process
  // in the Pod, including the untrusted agent, so a silent connection that never frames must not hold the one session
  // forever. A frame that has not arrived by the deadline closes the connection and frees the slot; the real Supervisor
  // sends it immediately, so this only ever drops a client that is not it. ADR-0045.
  let startDeadline = setTimeout(() => {
    startDeadline = null;
    if (state === CONTROL) {
      log('dropping a connection that sent no start frame before the deadline');
      socket.destroy();
      release();
    }
  }, startFrameMs);
  startDeadline.unref?.();

  const clearStartDeadline = () => {
    if (startDeadline !== null) {
      clearTimeout(startDeadline);
      startDeadline = null;
    }
  };

  const reply = (record) => {
    if (!socket.destroyed) {
      socket.write(`${JSON.stringify(record)}\n`);
    }
  };

  const refuse = (id, detail) => {
    log(`refusing a session: ${detail}`);
    state = REFUSED;
    reply({ type: 'response', id, command: 'start', success: false, error: detail });
    if (!socket.destroyed) {
      socket.end();
    }

    release();
  };

  const stopChild = (reason) => {
    if (child === null || graceTimer !== null) {
      return;
    }

    log(`stopping Pi: ${reason}`);
    try {
      child.stdin.end();
    } catch {
      // The child may already have closed its stdin.
    }

    // Grace first, then the group: a session that finishes its turn on EOF exits on its own, and one that does not
    // is killed with every descendant it started.
    graceTimer = setTimeout(() => {
      graceTimer = null;
      killProcessGroup(child?.pid);
    }, graceMs);
    graceTimer.unref?.();
  };

  socket.on('error', () => {
    // A Supervisor that vanished is handled by 'end'/'close'; a write error on a dead socket is not a new event.
  });

  socket.on('end', () => stopChild('the Supervisor closed the bridge connection'));
  socket.on('close', () => {
    clearStartDeadline();
    stopChild('the bridge connection closed');
    release();
  });

  socket.on('data', (chunk) => {
    if (state === CONTROL) {
      control = Buffer.concat([control, chunk]);
      if (control.length > MAX_START_FRAME_BYTES) {
        refuse('start', `the start frame exceeded the ${MAX_START_FRAME_BYTES}-byte bound`);
        return;
      }

      const newline = control.indexOf(0x0a);
      if (newline < 0) {
        return;
      }

      const line = control.subarray(0, newline).toString('utf8').replace(/\r$/, '');
      const rest = control.subarray(newline + 1);
      control = null;
      state = STARTING;
      clearStartDeadline();
      start(line, rest);
      return;
    }

    if (state === RELAY && child !== null && !child.stdin.destroyed) {
      // Backpressure in one direction propagates to the other: a Supervisor that reads slowly makes Pi block rather
      // than growing a pipe buffer in the bridge.
      if (!child.stdin.write(chunk)) {
        socket.pause();
      }
    }
  });

  function start(line, rest) {
    let request;
    try {
      request = parseStartFrame(line, process.env);
    } catch (error) {
      refuse(readStartFrameId(line) ?? 'start', error.message);
      return;
    }

    let spawned;
    try {
      spawned = spawn(request.executable, request.arguments, {
        cwd: request.workingDirectory,
        env: request.environment,
        // Its own process group, so Pi's grandchildren can be reaped with it. The bridge stays outside that group
        // and keeps listening for the next session.
        detached: true,
        stdio: ['pipe', 'pipe', 'pipe'],
      });
    } catch (error) {
      refuse(request.id, `Pi could not be started: ${error.message}`);
      return;
    }

    child = spawned;

    // The terminal record rides on the same rule as before: stdout ending is the session ending. `exit` normally
    // fires before the pipe flushes, so its code is already known here; if the child closed stdout while still alive,
    // the null code tells the Supervisor there is no successful result rather than inventing one. The record is a
    // transport control line, not an agent event, and the Supervisor consumes it instead of relaying it as something
    // the agent said. SPEC §11.4.
    let stdoutEnded = false;
    let exitSeen = false;
    let exitCode = null;
    let exitSignal = null;
    let finishTimer = null;
    const finish = (settled = false) => {
      if (!stdoutEnded || socket.destroyed) {
        return;
      }

      // Node can emit a child's stdout `end` before its `exit` event. Give the exit a brief turn of the loop so a
      // normal process reports its real code; a child that closed stdout and stayed alive still ends the session after
      // that short wait, with a null code the Supervisor maps to Failed. SPEC §11.4.
      if (!settled && !exitSeen) {
        if (finishTimer === null) {
          finishTimer = setTimeout(() => {
            finishTimer = null;
            finish(true);
          }, 50);
          finishTimer.unref?.();
        }

        return;
      }

      if (finishTimer !== null) {
        clearTimeout(finishTimer);
        finishTimer = null;
      }

      const record = {
        type: 'bridge_exit',
        exitCode: Number.isInteger(exitCode) ? exitCode : null,
        signal: exitSignal ?? null,
      };
      socket.write(`${JSON.stringify(record)}\n`, () => {
        if (!socket.destroyed) {
          socket.end();
        }
      });
    };

    child.once('spawn', () => {
      state = RELAY;
      reply({
        type: 'response',
        id: request.id,
        command: 'start',
        success: true,
        data: { pid: child.pid, address: listenAddress },
      });

      // Bytes that arrived in the same read as the LF of the frame are Pi's first records, not a second frame.
      if (rest.length > 0) {
        child.stdin.write(rest);
      }

      // End the socket only once stdout has drained. `exit` fires before the pipe has flushed, so ending the socket
      // there can drop Pi's last response through ERR_STREAM_WRITE_AFTER_END; the pipe's own `end` is the point at
      // which every record has been handed to the socket. ADR-0045.
      child.stdout.pipe(socket, { end: false });
      child.stdout.on('end', () => {
        stdoutEnded = true;
        finish();
      });

      child.stdin.on('error', () => {
        // Pi closed stdin before the Supervisor closed the socket; the exit handler reaps what is left.
      });
      child.stdin.on('drain', () => socket.resume());

      // Pi's stderr is diagnostic noise. Forwarding it to the bridge's own stderr keeps it out of the record stream
      // without inventing a second protocol for it.
      child.stderr.on('data', (data) => process.stderr.write(data));

      child.once('exit', (code, signal) => {
        log(`Pi exited (code=${code ?? 'none'}, signal=${signal ?? 'none'})`);
        exitSeen = true;
        exitCode = code;
        exitSignal = signal;

        if (graceTimer !== null) {
          clearTimeout(graceTimer);
          graceTimer = null;
        }

        // Pi's own exit does not prove its group is empty: a tool can leave a daemon behind.
        killProcessGroup(child.pid);
        release();

        // Do not end the socket here: stdout may still hold the records Pi wrote before exiting. `finish` sends the
        // terminal record on the pipe's own `end`, so it cannot overtake them. If the pipe already ended, this call
        // carries the code that arrived after it.
        finish();
      });

      child.once('error', (error) => {
        log(`Pi failed: ${error.message}`);
        killProcessGroup(child.pid);
        if (!socket.destroyed) {
          socket.end();
        }
      });
    });

    child.once('error', (error) => {
      // A spawn failure that never reached 'spawn' (ENOENT) answers the start frame rather than leaving the Supervisor
      // waiting for an acknowledgement that will never arrive.
      if (state === STARTING) {
        refuse(request.id, `Pi could not be started: ${error.message}`);
      }
    });
  }
}
