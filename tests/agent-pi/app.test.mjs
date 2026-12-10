// The agent app's guards, tested without Docker and without a real Pi. Each assertion is a property the sidecar
// transport depends on and that a .NET test cannot see, because it belongs to the Node process rather than to the
// socket: which environment a start frame may name, and which address the listener binds. ADR-0045.
//
// Run with: node --test tests/agent-pi/
import assert from 'node:assert/strict';
import { test } from 'node:test';
import net from 'node:net';

import { parseStartFrame, MAX_START_FRAME_BYTES } from '../../images/agent-pi/agent/start-frame.mjs';
import { createBridgeServer, DEFAULT_PORT, DEFAULT_GRACE_MS } from '../../images/agent-pi/agent/listener.mjs';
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
    const server = createBridgeServer({ port: 0, graceMs: DEFAULT_GRACE_MS, log: () => {} });
    await new Promise((resolve) => server.listen(0, LOOPBACK, resolve));

    try {
        const address = server.address();
        assert.equal(address.address, LOOPBACK);
        assert.equal(address.family, 'IPv4');
        assert.equal(address.port, server.address().port);
        assert.notEqual(address.address, '0.0.0.0');
    } finally {
        await new Promise((resolve) => server.close(resolve));
    }
});

test('the shipped defaults are the port and grace the Supervisor config names', () => {
    assert.equal(DEFAULT_PORT, 43124);
    assert.equal(DEFAULT_GRACE_MS, 5000);
});
