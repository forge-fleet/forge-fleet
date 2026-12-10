// The Supervisor's side of the loopback, without the .NET host. It sends the same start frame
// `PiBridgeTransport` sends, then speaks the same JSONL records over the same socket. This is what makes the
// recipe in this directory a check of the deployment shape: if Pi's answer arrives here, it arrived through the
// bridge in the agent container.
//
// It is deliberately not a re-implementation of the adapter. It does one handshake and one command, because proving
// the transport needs those and nothing more; the adapter's protocol is proven by PiRpcAgentRuntimeBridgeTests.
//
// Usage (inside the Pod, from `start.sh`):
//   node probe.mjs http://127.0.0.1:43124

import net from 'node:net';
import { randomUUID } from 'node:crypto';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const endpoint = new URL(process.argv[2] ?? 'http://127.0.0.1:43124');
const requestId = randomUUID();
const deadline = Date.now() + 20_000;

const socket = net.connect(Number(endpoint.port), endpoint.hostname);
socket.setEncoding('utf8');

let buffer = '';
let startAcknowledged = false;
let handshakeSent = false;
let handshakeAnswered = false;

// A private 0700 directory, created by this process, rather than a fixed name under /tmp that another user could
// pre-create or symlink. Pi needs a configuration directory to exist; the probe supplies an empty one because it asserts
// the transport, not the model call. A caller that wants a real configuration names PROBE_AGENT_DIR and that directory
// is used as given.
const AgentDirectory = () => {
    const configured = process.env.PROBE_AGENT_DIR;
    if (configured) {
        return configured;
    }

    const directory = mkdtempSync(join(tmpdir(), 'forge-fleet-probe-'));
    process.on('exit', () => {
        try {
            rmSync(directory, { recursive: true, force: true });
        } catch {
            // Best effort: the container is removed by start.sh.
        }
    });
    return directory;
};

const fail = (message) => {
    console.error(`probe: FAIL ${message}`);
    socket.destroy();
    process.exit(1);
};

const send = (record) => socket.write(`${JSON.stringify(record)}\n`);

const record = (line) => {
    let parsed;
    try {
        parsed = JSON.parse(line);
    } catch {
        // A malformed record is the adapter's to drop, not the probe's to crash on.
        console.log(`probe: non-JSON record (${line.length} bytes)`);
        return;
    }

    if (parsed.type === 'response' && parsed.id === requestId) {
        if (parsed.success !== true) {
            fail(`the bridge refused the session: ${parsed.error ?? 'no reason'}`);
            return;
        }

        startAcknowledged = true;
        const address = parsed.data?.address;
        console.log(`probe: start acknowledged, bridge reports address=${address} pid=${parsed.data?.pid}`);

        if (address !== `127.0.0.1:${endpoint.port}`) {
            fail(`the bridge reports '${address}', not loopback on the configured port`);
            return;
        }

        send({ id: randomUUID(), type: 'get_state' });
        handshakeSent = true;
        return;
    }

    if (parsed.type === 'response' && parsed.command === 'get_state') {
        handshakeAnswered = true;
        const session = parsed.data?.sessionId ?? '<none>';
        console.log(`probe: get_state answered success=${parsed.success} sessionId=${session} isStreaming=${parsed.data?.isStreaming}`);

        // Pi reports the model it resolved from the config directory the frame named. When the probe supplies one across
        // the shared volume, this proves Pi read *that* file from the other container rather than an empty default.
        const provider = parsed.data?.model?.provider ?? '<none>';
        const model = parsed.data?.model?.id ?? '<none>';
        console.log(`probe: Pi resolved provider=${provider} model=${model}`);
        if (process.env.PROBE_AGENT_DIR && (provider !== 'probe' || model !== 'probe')) {
            fail(`Pi did not read the config at ${process.env.PROBE_AGENT_DIR}; it resolved ${provider}/${model}`);
            return;
        }

        console.log('probe: PASS the bridge carried a JSONL exchange with Pi over the Pod loopback');
        socket.end();
        // The close handler below treats an early close as a failure; this path has already passed, so exit before it
        // runs. The bridge sees the close and reaps Pi's process group, which is the next property start.sh checks.
        process.exit(0);
        return;
    }

    console.log(`probe: Pi event type=${parsed.type ?? '<none>'}`);
};

socket.on('connect', () => {
    console.log(`probe: connected to ${endpoint.origin}`);

    // The frame mirrors PiBridgeTransport: the allowlisted variables only, and no credential. Pi reads its provider
    // configuration from the agent directory the frame names.
    send({
        id: requestId,
        type: 'start',
        executable: 'pi',
        arguments: ['--mode', 'rpc', '--no-session', '-na', '--no-approve'],
        workingDirectory: process.env.PROBE_WORKSPACE ?? '/workspace',
        environment: { PI_CODING_AGENT_DIR: AgentDirectory() },
    });
});

socket.on('data', (chunk) => {
    buffer += chunk;
    let newline;
    while ((newline = buffer.indexOf('\n')) >= 0) {
        const line = buffer.slice(0, newline).replace(/\r$/, '');
        buffer = buffer.slice(newline + 1);
        if (line.length > 0) {
            record(line);
        }
    }
});

socket.on('error', (error) => fail(error.message));

socket.on('close', () => {
    if (!startAcknowledged) {
        fail('the connection closed before the start frame was acknowledged');
        return;
    }

    if (!handshakeSent) {
        return;
    }

    // The adapter treats a closed stream as the end of the session, so a close after the handshake is a failure of the
    // probe, not of the bridge. The successful path exits before reaching here.
    fail('the connection closed before Pi answered get_state');
});

setInterval(() => {
    if (Date.now() > deadline) {
        fail('timed out waiting for the bridge and Pi');
    }
}, 250).unref();
