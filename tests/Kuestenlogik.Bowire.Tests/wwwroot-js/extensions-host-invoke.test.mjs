// A widget calls a method of its plugin through the workbench's invoke
// client (ctx.host.invoke / ctx.host.invokeStream), so it reaches
// bowire.invoke.v1 with the workbench's workspace scope and errors.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const SRC = '../../../src/Kuestenlogik.Bowire/wwwroot/js/extensions.js';

function makeElement(tag) {
    return {
        tagName: String(tag || 'div').toUpperCase(),
        style: {}, dataset: {}, children: [], parentNode: null,
        className: '', textContent: '', innerHTML: '', clientWidth: 0, clientHeight: 0,
        appendChild(c) { this.children.push(c); c.parentNode = this; return c; },
        removeChild(c) { this.children.splice(this.children.indexOf(c), 1); c.parentNode = null; return c; },
        addEventListener() {}, removeEventListener() {},
        querySelectorAll() { return []; }, querySelector() { return null; },
        setAttribute() {}, getAttribute() { return null; },
        classList: { add() {}, remove() {}, toggle() {}, contains() { return false; } },
    };
}

function boot(answer) {
    const requests = [];
    const host = {
        window: { __BOWIRE_CONFIG__: { prefix: '/bowire' } },
        document: {
            createElement: makeElement,
            addEventListener() {}, removeEventListener() {},
            dispatchEvent() { return true; },
            getElementById() { return null; },
            querySelectorAll() { return []; }, querySelector() { return null; },
            documentElement: { getAttribute() { return 'dark'; } },
            body: makeElement('body'),
            currentScript: null,
        },
        config: { prefix: '/bowire' }, render() {}, state: {}, services: [],
        el: (tag) => makeElement(tag),
        fetch: async (url, init) => {
            if (!String(url).includes('/api/v1/')) return new Response('{"annotations":[]}');
            requests.push({ url: String(url), body: JSON.parse(init.body), signal: init.signal });
            return answer(String(url));
        },
        localStorage: { getItem() { return null; }, setItem() {} },
        getComputedStyle() { return { fontFamily: 'system-ui' }; },
        workspaceParam: () => '?workspaceId=ws1',
    };
    compileFragment(SRC, Object.keys(host), '')(host);
    const { ctx, cleanup } = host.window.__bowireExtFramework.makeViewerCtx({
        extensionId: 'kuestenlogik.akka-tree', serviceId: 'Tree', methodId: 'Children', container: makeElement('div'),
    });
    return { ctx, cleanup, requests };
}

const CALL = { protocol: 'akka', service: 'Tree', method: 'Children', messages: ['{"path":"/user"}'] };

describe('ctx.host.invoke / invokeStream', () => {

    it('invoke posts the call to the invoke rpc in the active workspace and resolves its response', async () => {
        const { ctx, cleanup, requests } = boot(() => new Response('{"response":"{\\"nodes\\":[]}","status":"OK","durationMs":"4"}'));
        try {
            const result = await ctx.host.invoke(CALL);
            assert.equal(result.response, '{"nodes":[]}');
            assert.equal(result.durationMs, 4);
            assert.equal(requests[0].url, '/bowire/api/v1/invoke?workspaceId=ws1');
            assert.equal(requests[0].body.service, 'Tree');
        } finally {
            cleanup();
        }
    });

    it('invokeStream yields every frame, then ends', async () => {
        const lines = '{"traceId":"t1"}\n{"frame":{"index":0,"data":"{\\"a\\":1}"}}\n{"frame":{"index":1,"data":"{\\"a\\":2}"}}\n';
        const { ctx, cleanup, requests } = boot(() => new Response(lines));
        try {
            const seen = [];
            for await (const frame of ctx.host.invokeStream(CALL)) seen.push(frame.data);
            assert.deepEqual(seen, ['{"a":1}', '{"a":2}']);
            assert.equal(requests[0].url, '/bowire/api/v1/invoke:stream?workspaceId=ws1');
        } finally {
            cleanup();
        }
    });

    it('invokeStream throws the call error after the frames that came before it', async () => {
        const lines = '{"frame":{"index":0,"data":"{}"}}\n{"code":9,"message":"telemetry is off","details":[{"reason":"UPSTREAM_ERROR"}]}\n';
        const { ctx, cleanup } = boot(() => new Response(lines));
        try {
            const seen = [];
            await assert.rejects(async () => {
                for await (const frame of ctx.host.invokeStream(CALL)) seen.push(frame);
            }, (err) => err.message === 'telemetry is off' && err.code === 9);
            assert.equal(seen.length, 1);
        } finally {
            cleanup();
        }
    });

    it('leaving the loop early stops the stream', async () => {
        const { ctx, cleanup, requests } = boot(() => new Response(new ReadableStream({
            start(c) { c.enqueue(new TextEncoder().encode('{"frame":{"index":0,"data":"{}"}}\n')); },
        })));
        try {
            for await (const frame of ctx.host.invokeStream(CALL)) { void frame; break; }
            assert.equal(requests[0].signal.aborted, true);
        } finally {
            cleanup();
        }
    });
});
