// #1083 — a widget opens another method of the workbench with its request
// filled in (ctx.workbench.open), so it can offer actions on what it shows.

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

const SERVICES = [
    { name: 'Tap', source: 'akka', methods: [{ name: 'MonitorMessages' }, { name: 'Mailboxes' }] },
    { name: 'Tap', source: 'other', methods: [{ name: 'Only' }] },
];

function boot() {
    const opened = [];
    const toasts = [];
    const host = {
        window: { __BOWIRE_CONFIG__: { prefix: '' } },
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
        config: { prefix: '' }, render() {}, state: {}, services: SERVICES,
        el: (tag) => makeElement(tag),
        fetch: () => Promise.resolve({ ok: true, json: async () => ({ annotations: [] }) }),
        localStorage: { getItem() { return null; }, setItem() {} },
        getComputedStyle() { return { fontFamily: 'system-ui' }; },
        openTab: (svc, method, opts) => opened.push({ svc, method, opts }),
        toast: (message, type) => toasts.push({ message, type }),
    };
    compileFragment(SRC, Object.keys(host), '')(host);
    const fw = host.window.__bowireExtFramework;
    const { ctx, cleanup } = fw.makeViewerCtx({
        extensionId: 'kuestenlogik.akka-tree', serviceId: 'Tree', methodId: 'Children', container: makeElement('div'),
    });
    return { ctx, cleanup, opened, toasts };
}

describe('ctx.workbench.open (#1083)', () => {

    it('opens the method in a new tab with the body as JSON', () => {
        const { ctx, cleanup, opened, toasts } = boot();
        try {
            const ok = ctx.workbench.open({
                protocol: 'akka', service: 'Tap', method: 'MonitorMessages',
                body: { paths: ['/user/dock-1'] },
            });
            assert.equal(ok, true);
            assert.equal(toasts.length, 0);
            const [call] = opened;
            assert.equal(call.svc.source, 'akka');
            assert.equal(call.method.name, 'MonitorMessages');
            assert.equal(call.opts.inNewTab, true);
            assert.deepEqual(JSON.parse(call.opts.requestMessages[0]), { paths: ['/user/dock-1'] });
        } finally {
            cleanup();
        }
    });

    it('passes a string body as it is and leaves the request alone without one', () => {
        const { ctx, cleanup, opened } = boot();
        try {
            ctx.workbench.open({ service: 'Tap', method: 'Mailboxes', body: 'raw text' });
            ctx.workbench.open({ service: 'Tap', method: 'Mailboxes' });
            assert.deepEqual(opened[0].opts.requestMessages, ['raw text']);
            assert.equal(opened[1].opts.requestMessages, undefined);
        } finally {
            cleanup();
        }
    });

    it('picks the service of the named protocol when two plugins share its name', () => {
        const { ctx, cleanup, opened } = boot();
        try {
            assert.equal(ctx.workbench.open({ protocol: 'other', service: 'Tap', method: 'Only' }), true);
            assert.equal(opened[0].svc.source, 'other');
        } finally {
            cleanup();
        }
    });

    it('refuses a method the workbench does not list, with a toast naming the extension', () => {
        const { ctx, cleanup, opened, toasts } = boot();
        try {
            assert.equal(ctx.workbench.open({ service: 'Tap', method: 'Nope' }), false);
            assert.equal(ctx.workbench.open({ protocol: 'other', service: 'Tap', method: 'Mailboxes' }), false);
            assert.equal(opened.length, 0);
            assert.equal(toasts.length, 2);
            assert.equal(toasts[0].type, 'error');
            assert.match(toasts[0].message, /kuestenlogik\.akka-tree/);
            assert.match(toasts[0].message, /Tap\/Nope/);
        } finally {
            cleanup();
        }
    });
});
