// #1097 — the Mocks rail edits and starts a mock's data buckets and CRUD
// routes. The configuration goes through the editors' round trip (load →
// rows → apply) without losing what the rows do not show, and a mock can be
// started from a configuration alone.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const appended = `
    var activeWorkspaceId = 'ws1';
    var railMode = 'mocks';
    var mockSelectedId = null;
    function render() {}
    function el() { return {}; }
    function toast(message, kind) { toasts.push({ message: message, kind: kind }); }
    function problemTitle(err, fallback) { return (err && (err.title || err.error)) || fallback; }
    return {
        normalize: normalizeMockConfig,
        serialize: serializeMockConfig,
        apply: applyMockConfig,
        loadLive: loadLiveData,
        dataAdmin: dataAdmin,
        state: mockConfigState,
        shim: window.__bowireMocks,
        selected: function () { return mockSelectedId; }
    };
`;

const load = compileFragment(
    '../../../src/Kuestenlogik.Bowire.Mock/wwwroot/js/mocks.js',
    ['window', 'config', 'fetch', 'toasts'],
    appended,
);

function fresh(fetchImpl) {
    const toasts = [];
    const window = {};
    const api = load({
        window,
        config: { prefix: '/bowire' },
        fetch: fetchImpl || (() => Promise.reject(new Error('no fetch in this test'))),
        toasts,
    });
    return { api, toasts };
}

const configuration = {
    configFormatVersion: 1,
    fieldOverrides: [],
    conditionalRules: [],
    buckets: [
        { name: 'users', data: [{ id: 1, name: 'Ada' }] },
        { name: 'settings', data: { theme: 'dark' }, idProperty: 'key' },
    ],
    crudRoutes: [
        { path: '/users', bucket: 'users' },
        { path: '/v2/users', bucket: 'users' },
        { path: '/settings', bucket: 'settings' },
    ],
};

test('loading a configuration gives one row per bucket with its first route', () => {
    const { api } = fresh();
    const cfg = api.normalize(JSON.parse(JSON.stringify(configuration)));

    assert.deepEqual(cfg.dataRows.map((r) => [r.name, r.path, r.idProperty]),
        [['users', '/users', ''], ['settings', '/settings', 'key']]);
    assert.deepEqual(JSON.parse(cfg.dataRows[0]._dataText), [{ id: 1, name: 'Ada' }]);
    assert.deepEqual(cfg.extraRoutes, [{ path: '/v2/users', bucket: 'users' }]);
});

test('applying writes the buckets and every route back, the ones the rows do not show included', () => {
    const { api } = fresh();
    const st = api.state('m1');
    st.config = api.normalize(JSON.parse(JSON.stringify(configuration)));

    const sent = JSON.parse(api.serialize(st));

    assert.deepEqual(sent.buckets, [
        { name: 'users', data: [{ id: 1, name: 'Ada' }] },
        { name: 'settings', data: { theme: 'dark' }, idProperty: 'key' },
    ]);
    assert.deepEqual(sent.crudRoutes, [
        { path: '/users', bucket: 'users' },
        { path: '/settings', bucket: 'settings' },
        { path: '/v2/users', bucket: 'users' },
    ]);
});

test('an edited row reaches the configuration; a row without a path is a bucket without a route', () => {
    const { api } = fresh();
    const st = api.state('m2');
    st.config = api.normalize({});
    st.config.dataRows.push({ name: 'orders', path: '', idProperty: '', _dataText: '[{"id":"a"}]' });

    const sent = JSON.parse(api.serialize(st));

    assert.deepEqual(sent.buckets, [{ name: 'orders', data: [{ id: 'a' }] }]);
    assert.deepEqual(sent.crudRoutes, []);
});

test('a seed that is not JSON stops the apply and names the bucket', () => {
    const { api } = fresh();
    const st = api.state('m3');
    st.config = api.normalize({});
    st.config.dataRows.push({ name: 'orders', path: '/orders', idProperty: '', _dataText: '[{ id: ' });

    assert.throws(() => api.serialize(st), /bucket orders/);
});

test('starting from a configuration posts it, keeps it as the mock\'s own and opens its data', async () => {
    const calls = [];
    const { api } = fresh((url, init) => {
        calls.push({ url, method: init && init.method, body: init && init.body ? JSON.parse(init.body) : null });
        if (init && init.method === 'POST') {
            return Promise.resolve({ ok: true, status: 201, json: () => Promise.resolve({ mockId: 'abc', port: 5181 }) });
        }
        return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({}) });
    });

    const summary = await api.shim.startFromConfig(JSON.stringify(configuration));

    assert.equal(summary.mockId, 'abc');
    assert.equal(calls[0].url, '/bowire/api/mocks');
    assert.deepEqual(calls[0].body, { config: configuration, port: 0 });
    assert.equal(calls[1].url, '/bowire/api/mocks/abc/config?workspaceId=ws1');
    assert.equal(calls[1].method, 'PUT');
    assert.deepEqual(calls[1].body, configuration);
    assert.equal(api.selected(), 'abc');
    const st = api.state('abc');
    assert.equal(st.dataOpen, true);
    assert.deepEqual(st.config.dataRows.map((r) => r.name), ['users', 'settings']);
});

test('a configuration that is not JSON is not sent', async () => {
    let fetched = false;
    const { api, toasts } = fresh(() => { fetched = true; return Promise.reject(new Error('unexpected')); });

    await assert.rejects(api.shim.startFromConfig('{ buckets: '));

    assert.equal(fetched, false);
    assert.match(toasts[0].message, /not JSON/);
});

test('a configuration the mock refuses is not saved as its own', async () => {
    const calls = [];
    const { api } = fresh((url, init) => {
        calls.push({ url, method: init.method });
        return Promise.resolve({ ok: false, status: 400, json: () => Promise.resolve({ error: "Two buckets are named 'users'." }) });
    });
    const st = api.state('m4');
    st.config = api.normalize(JSON.parse(JSON.stringify(configuration)));

    await api.apply('m4');

    assert.deepEqual(calls, [{ url: '/bowire/api/mocks/m4/config/apply?workspaceId=ws1', method: 'POST' }]);
    assert.equal(st.error, "Two buckets are named 'users'.");
});

test('a configuration the mock took is saved after it', async () => {
    const calls = [];
    const { api } = fresh((url, init) => {
        calls.push(init.method);
        return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({}) });
    });
    const st = api.state('m5');
    st.config = api.normalize(JSON.parse(JSON.stringify(configuration)));
    st.dirty = true;

    await api.apply('m5');

    assert.deepEqual(calls, ['POST', 'PUT']);
    assert.equal(st.dirty, false);
});

test('the data card reads what the running mock holds now, through the workbench', async () => {
    const calls = [];
    const { api } = fresh((url, init) => {
        calls.push(init.method + ' ' + url);
        const body = url.endsWith('/buckets')
            ? { buckets: [{ name: 'users', idProperty: 'id', kind: 'array', count: 2 }] }
            : { routes: [{ path: '/users', bucket: 'users', enabled: false }] };
        return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve(body) });
    });

    const st = await api.loadLive('m6');

    assert.deepEqual(calls, ['GET /bowire/api/mocks/m6/data/buckets', 'GET /bowire/api/mocks/m6/data/routes']);
    assert.equal(st.live.buckets[0].count, 2);
    assert.equal(st.live.routes[0].enabled, false);
});

test("a refused data request carries the mock's reason", async () => {
    const { api } = fresh(() => Promise.resolve({ ok: false, status: 400,
        json: () => Promise.resolve({ error: "The bucket 'users' holds records; send a JSON array." }) }));

    await assert.rejects(api.dataAdmin('m7', 'PUT', 'buckets/users', {}), /send a JSON array/);
});

test('a schema mock started with derived buckets keeps the configuration it runs with', async () => {
    const calls = [];
    const derived = { buckets: [{ name: 'pets', data: [{ id: 1 }] }], crudRoutes: [{ path: '/pets', bucket: 'pets' }] };
    const { api } = fresh((url, init) => {
        calls.push({ url, method: init && init.method, body: init && init.body ? JSON.parse(init.body) : null });
        if (url === '/bowire/api/mocks') {
            return Promise.resolve({ ok: true, status: 201, json: () => Promise.resolve(
                { mockId: 'd1', port: 5182, config: derived, derivedRoutes: ['/pets'] }) });
        }
        return Promise.resolve({ ok: true, status: 200, json: () => Promise.resolve({}) });
    });

    await api.shim.startFromSchema('openapi', 'openapi: 3.0.3', 0, true);

    assert.equal(calls[0].body.deriveBuckets, true);
    const saved = calls.find((c) => c.method === 'PUT');
    assert.equal(saved.url, '/bowire/api/mocks/d1/config?workspaceId=ws1');
    assert.deepEqual(saved.body.source, { kind: 'openapi' });
    assert.deepEqual(saved.body.crudRoutes, [{ path: '/pets', bucket: 'pets' }]);
    const st = api.state('d1');
    assert.equal(st.dataOpen, true);
    assert.deepEqual(st.config.dataRows.map((r) => [r.name, r.path]), [['pets', '/pets']]);
});

test('only an OpenAPI schema asks for derived buckets', async () => {
    const bodies = [];
    const { api } = fresh((url, init) => {
        bodies.push(JSON.parse(init.body));
        return Promise.resolve({ ok: true, status: 201, json: () => Promise.resolve({ mockId: 'g1', port: 5183 }) });
    });

    await api.shim.startFromSchema('graphql', 'type Query { a: Int }', 0, true);

    assert.equal(bodies[0].deriveBuckets, false);
});
