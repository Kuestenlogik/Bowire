// #1102 — the bowire-mock GitHub Action: its inputs become a `bowire mock`
// command line, and the mock's ready line becomes the URL it hands on.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const lib = require('../../../.github/actions/bowire-mock/lib.js');

const env = (inputs) => Object.fromEntries(Object.entries(inputs).map(([k, v]) => ['INPUT_' + k.toUpperCase(), v]));

test('the inputs become a mock command line', () => {
    assert.deepEqual(lib.buildArgs(env({
        schema: 'api/orders.yaml', 'mock-config': 'orders.mock.json', port: '5300', seed: '42',
        host: '127.0.0.1', 'control-token': 's3cret', args: `--chaos latency:50-150 --faults "my faults.json"`,
    })), [
        'mock', '--schema', 'api/orders.yaml', '--mock-config', 'orders.mock.json',
        '--host', '127.0.0.1', '--port', '5300', '--seed', '42', '--control-token', 's3cret',
        '--chaos', 'latency:50-150', '--faults', 'my faults.json',
    ]);
});

test("a configuration alone is a source; host and port are bowire mock's own unless given", () => {
    assert.deepEqual(lib.buildArgs(env({ 'mock-config': 'backend.json' })), ['mock', '--mock-config', 'backend.json']);
});

test('inputs that cannot start a mock are refused before anything runs', () => {
    assert.throws(() => lib.buildArgs(env({})), /Give recording, schema/);
    assert.throws(() => lib.buildArgs(env({ recording: 'r.bwr', port: 'http' })), /port/);
    assert.throws(() => lib.buildArgs(env({ recording: 'r.bwr', port: '0' })), /port/);
    assert.throws(() => lib.buildArgs(env({ recording: 'r.bwr', seed: '4.2' })), /seed/);
    assert.throws(() => lib.buildArgs(env({ recording: 'r.bwr', args: '--label "open' })), /not closed/);
    assert.throws(() => lib.timeoutSeconds(env({ 'timeout-seconds': '0' })), /timeout-seconds/);
});

test('the ready line gives the URL the mock got', () => {
    assert.equal(lib.readyUrl('info: Kuestenlogik.Bowire.Mock.MockServer[0]\n      Bowire mock listening on http://127.0.0.1:57643 (source=schema:x, steps=4, watch=False)'),
        'http://127.0.0.1:57643');
    assert.equal(lib.readyUrl('info: starting'), null);
});

test('an empty quoted argument is kept', () => {
    assert.deepEqual(lib.splitArgs(`--control-token '' --x`), ['--control-token', '', '--x']);
});
