// #1101 — the route-faults card edits the configuration's routeFaults. An
// apply sends every entry back, for a step or a CRUD route, with only the
// fields its kind takes and none of the editor's own.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const appended = `
    var activeWorkspaceId = 'ws1';
    function render() {}
    function el(tag, attrs) {
        var node = { tag: tag, attrs: {}, children: [], appendChild: function (c) { this.children.push(c); return c; } };
        Object.keys(attrs || {}).forEach(function (k) { if (attrs[k] != null) node.attrs[k] = attrs[k]; });
        return node;
    }
    return { normalize: normalizeMockConfig, serialize: serializeMockConfig, state: mockConfigState, select: faultSelect, parseSeed: parseSeed };
`;

const load = compileFragment(
    '../../../src/Kuestenlogik.Bowire.Mock/wwwroot/js/mocks.js',
    ['window', 'config', 'fetch'],
    appended,
);

function api() {
    return load({ window: {}, config: { prefix: '/bowire' }, fetch: () => Promise.reject(new Error('no fetch')) });
}

const routeFaults = [
    { service: 'Shop', method: 'ListOrders', kind: 'error', errorStatusCode: 502, rate: 0.5 },
    { crudRoute: '/users', httpMethod: 'POST', kind: 'partial-response', partialBytes: 5 },
    { service: '*', method: 'Health', latency: { distribution: 'uniform', minMs: 100, maxMs: 300 } },
];

test('an apply sends every route fault back as it was loaded', () => {
    const a = api();
    const st = a.state('m1');
    st.config = a.normalize({ routeFaults: JSON.parse(JSON.stringify(routeFaults)) });

    const sent = JSON.parse(a.serialize(st));

    assert.deepEqual(sent.routeFaults, [
        { service: 'Shop', method: 'ListOrders', kind: 'error', rate: 0.5, errorStatusCode: 502 },
        { crudRoute: '/users', httpMethod: 'POST', kind: 'partial-response', partialBytes: 5 },
        { service: '*', method: 'Health', kind: 'latency-only', latency: { distribution: 'uniform', minMs: 100, maxMs: 300 } },
    ]);
});

test('an entry switched to a CRUD route names the route and no step', () => {
    const a = api();
    const st = a.state('m2');
    st.config = a.normalize({ routeFaults: [{ service: 'Shop', method: 'ListOrders', kind: 'error' }] });
    const entry = st.config.routeFaults[0];

    entry._target = 'crud';
    entry.crudRoute = '/users';
    entry.kind = 'latency-only';

    assert.deepEqual(JSON.parse(a.serialize(st)).routeFaults, [{ crudRoute: '/users', kind: 'latency-only' }]);
});

test('a configuration without route faults sends an empty list', () => {
    const a = api();
    const st = a.state('m3');
    st.config = a.normalize({});

    assert.deepEqual(JSON.parse(a.serialize(st)).routeFaults, []);
});

test('a fault dropdown marks its choice as an attribute, so a re-render keeps it (#1107)', () => {
    const sel = api().select('error', [{ value: 'latency-only', label: 'a' }, { value: 'error', label: 'b' }], () => {});

    assert.deepEqual(sel.children.map((o) => [o.attrs.value, o.attrs.selected]), [['latency-only', undefined], ['error', 'selected']]);
});

test('a seed survives an apply, and none is not sent (#1099)', () => {
    const a = api();
    const st = a.state('m4');
    st.config = a.normalize({ seed: 42 });
    assert.equal(JSON.parse(a.serialize(st)).seed, 42);

    st.config.seed = a.parseSeed('  ');
    assert.equal('seed' in JSON.parse(a.serialize(st)), false);
});

test('only a whole number is a seed (#1099)', () => {
    const a = api();

    assert.equal(a.parseSeed('-7'), -7);
    assert.equal(a.parseSeed(''), null);
    assert.ok(Number.isNaN(a.parseSeed('4.2')));
    assert.ok(Number.isNaN(a.parseSeed('abc')));
});
