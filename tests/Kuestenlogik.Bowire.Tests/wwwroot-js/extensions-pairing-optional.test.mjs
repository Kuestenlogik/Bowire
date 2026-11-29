// #1048 — two additive framework pieces the sequence view stands on:
// `pairing.optional` (kinds a viewer uses when they are there but does not
// need to mount) and `ctx.method` (the method a viewer was mounted for).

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

function boot() {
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
        config: { prefix: '' }, render() {}, state: {}, services: [],
        el: (tag) => makeElement(tag),
        fetch: () => Promise.resolve({ ok: true, json: async () => ({ annotations: [] }) }),
        localStorage: { getItem() { return null; }, setItem() {} },
        getComputedStyle() { return { fontFamily: 'system-ui' }; },
        openTab() {}, toast() {},
    };
    compileFragment(SRC, Object.keys(host), '')(host);
    return host.window.__bowireExtFramework;
}

const SEQUENCE = {
    id: 'seq', kind: 'message.exchange',
    pairing: {
        required: ['message.sender', 'message.recipient'],
        optional: ['message.correlation', 'timeseries.timestamp'],
        scope: 'same-parent',
    },
};

const a = (jsonPath, semantic) => ({ jsonPath, semantic });

describe('pairing.optional (#1048)', () => {
    it('adds the optional kinds the matched group carries', () => {
        const fw = boot();
        const matches = fw.findPairingMatches(SEQUENCE, [
            a('$.Sender', 'message.sender'),
            a('$.Recipient', 'message.recipient'),
            a('$.CorrelationId', 'message.correlation'),
            a('$.Timestamp', 'timeseries.timestamp'),
        ]);
        assert.deepEqual(matches, [{
            parentPath: '$',
            kinds: {
                'message.sender': '$.Sender',
                'message.recipient': '$.Recipient',
                'message.correlation': '$.CorrelationId',
                'timeseries.timestamp': '$.Timestamp',
            },
        }]);
    });

    it('takes no optional kind from another object, and needs none to match', () => {
        const fw = boot();
        const matches = fw.findPairingMatches(SEQUENCE, [
            a('$.envelope.from', 'message.sender'),
            a('$.envelope.to', 'message.recipient'),
            a('$.meta.at', 'timeseries.timestamp'),
        ]);
        assert.deepEqual(matches.map(m => m.kinds), [{
            'message.sender': '$.envelope.from',
            'message.recipient': '$.envelope.to',
        }]);
    });

    it('does not mount on optional kinds alone', () => {
        const fw = boot();
        assert.deepEqual(fw.findPairingMatches(SEQUENCE, [
            a('$.Sender', 'message.sender'),
            a('$.CorrelationId', 'message.correlation'),
        ]), []);
    });
});

describe('ctx.method (#1048)', () => {
    it('names the service and method the viewer was mounted for', () => {
        const fw = boot();
        const { ctx, cleanup } = fw.makeViewerCtx({
            extensionId: 'seq', serviceId: 'Tap', methodId: 'MonitorMessages', container: makeElement('div'),
        });
        try {
            assert.deepEqual(ctx.method, { service: 'Tap', method: 'MonitorMessages' });
        } finally {
            cleanup();
        }
    });
});
