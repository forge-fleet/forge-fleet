// The agent app's guards, tested without Docker and without a real Pi. Each assertion is a property the sidecar
// transport depends on and that a .NET test cannot see, because it belongs to the Node process rather than to the
// socket: which environment a start frame may name, and which address the listener binds. ADR-0045.
//
// Run with: node --test tests/agent-pi/
import assert from 'node:assert/strict';
import { test } from 'node:test';
import net from 'node:net';

import { parseStartFrame, MAX_START_FRAME_BYTES } from '../../images/agent-pi/agent/start-frame.mjs';
import { createBridgeServer, DEFAULT_PORT, DEFAULT_GRACE_MS, DEFAULT_START_FRAME_MS } from '../../images/agent-pi/agent/listener.mjs';
import { LOOPBACK, positiveInteger } from '../../images/agent-pi/agent/loopback.mjs';

const frame = (overrides = {}) =>
    JSON.stringify({
        id: 'frame-1',
        type: 'start',
        executable: 'pi',
        arguments: ['--mode', 'rpc'],
        workingDirectory: '/workspace',
        environment: { PI_CODING_AGENT_DIR: '/tmp/agent' },
        ...overrides,
    });

test('a well-formed start frame keeps only the allowlisted environment', () => {
    const parsed = parseStartFrame(frame(), { PATH: '/usr/bin', HOME: '/home/agent', GITHUB_TOKEN: 'must-not-cross' });

    assert.equal(parsed.id, 'frame-1');
    assert.equal(parsed.executable, 'pi');
    assert.equal(parsed.environment.PATH, '/usr/bin');
    assert.equal(parsed.environment.PI_CODING_AGENT_DIR, '/tmp/agent');
    // The variable is inherited from the bridge's own environment only when it is on the base allowlist.
    assert.equal(parsed.environment.GITHUB_TOKEN, undefined);
});

test('a frame that names a credential variable is refused rather than filtered', () => {
    assert.throws(
        () => parseStartFrame(frame({ environment: { PI_API_KEY: 'secret' } }), {}),
        /PI_API_KEY/);

    // The refusal names the variable and never echoes its value.
    try {
        parseStartFrame(frame({ environment: { PI_API_KEY: 'secret-value' } }), {});
    } catch (error) {
        assert.equal(error.message.includes('secret-value'), false);
    }
});

test('a frame with no working directory, no arguments, or the wrong first type is refused', () => {
    assert.throws(() => parseStartFrame(frame({ workingDirectory: undefined }), {}), /working directory/);
    assert.throws(() => parseStartFrame(frame({ arguments: 'pi' }), {}), /arguments/);
    assert.throws(() => parseStartFrame(frame({ type: 'prompt' }), {}), /start frame/);
    assert.throws(() => parseStartFrame('not json', {}), /valid JSON/);
});

test('the start-frame bound is positive and finite', () => {
    assert.ok(Number.isInteger(MAX_START_FRAME_BYTES) && MAX_START_FRAME_BYTES > 0);
});

test('the loopback address is literal, not a wildcard or a name', () => {
    assert.equal(LOOPBACK, '127.0.0.1');
    assert.equal(net.isIP(LOOPBACK), 4);
    assert.notEqual(LOOPBACK, '0.0.0.0');
});

test('a malformed port is a refusal, not a silent default', () => {
    assert.equal(positiveInteger({}, 'PORT', 1234), 1234);
    assert.equal(positiveInteger({ PORT: '4321' }, 'PORT', 1234), 4321);
    assert.throws(() => positiveInteger({ PORT: '0' }, 'PORT', 1234), /positive integer/);
    assert.throws(() => positiveInteger({ PORT: 'not-a-number' }, 'PORT', 1234), /positive integer/);
    assert.throws(() => positiveInteger({ PORT: '70000' }, 'PORT', 1234, { max: 65535 }), /no greater than 65535/);
});

test('the listener binds the loopback address the Supervisor names', async () => {
    const server = createBridgeServer({ graceMs: DEFAULT_GRACE_MS, log: () => {} });
    await new Promise((resolve) => server.listen(0, LOOPBACK, resolve));

    try {
        const address = server.address();
        assert.equal(address.address, LOOPBACK);
        assert.equal(address.family, 'IPv4');
        assert.notEqual(address.address, '0.0.0.0');
        assert.notEqual(address.address, '::');
    } finally {
        await new Promise((resolve) => server.close(resolve));
    }
});

test('the shipped defaults are the port and grace the Supervisor config names', () => {
    assert.equal(DEFAULT_PORT, 43124);
    assert.equal(DEFAULT_GRACE_MS, 5000);
    assert.equal(DEFAULT_START_FRAME_MS, 10000);
});

test('a connection that sends no start frame is dropped and frees the slot for the next one', async () => {
    // A listener is reachable by any process in the Pod, including the untrusted agent. A silent connection must not hold
    // the one session slot forever, so it is closed at the start-frame deadline and the slot is released. The release is
    // proven by the *next* connection receiving a record, which a connection destroyed on accept cannot produce.
    // ADR-0045.
    const server = createBridgeServer({ graceMs: 100, startFrameMs: 150, log: () => {} });
    await new Promise((resolve) => server.listen(0, LOOPBACK, resolve));
    const port = server.address().port;

    try {
        const silent = net.connect(port, LOOPBACK);
        await new Promise((resolve) => silent.on('connect', resolve));
        await new Promise((resolve) => silent.on('close', resolve));

        const next = net.connect(port, LOOPBACK);
        next.setEncoding('utf8');
        let received = '';
        next.on('data', (chunk) => {
            received += chunk;
        });
        await new Promise((resolve) => next.on('connect', resolve));

        // A frame the bridge answers as a refusal: no working directory. A destroyed-on-accept socket yields no line, so a
        // JSON reply here proves the slot was released and this session is being served.
        next.write(`${JSON.stringify({ id: 'slot-check', type: 'start', executable: '/bin/sh', arguments: ['-c', 'exit 0'], environment: {} })}\n`);

        await new Promise((resolve, reject) => {
            const deadline = setTimeout(() => reject(new Error('no reply within the deadline')), 3000);
            next.on('data', () => {
                if (received.includes('\n')) {
                    clearTimeout(deadline);
                    resolve();
                }
            });
        });

        const reply = JSON.parse(received.split('\n')[0]);
        assert.equal(reply.id, 'slot-check');
        assert.equal(reply.success, false);
        next.destroy();
    } finally {
        await new Promise((resolve) => server.close(resolve));
    }
});
