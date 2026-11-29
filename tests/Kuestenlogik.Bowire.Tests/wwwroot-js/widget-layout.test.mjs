// #1084 — an extension declares where its viewer opens by default, and the
// response pane offers every matching viewer, not only split-default ones.
//
// Drives the real extension framework and layout primitive together, with a
// fake /api/semantics/effective that answers per method.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const EXTENSIONS = '../../../src/Kuestenlogik.Bowire/wwwroot/js/extensions.js';
const LAYOUT = '../../../src/Kuestenlogik.Bowire/wwwroot/js/layout.js';

function makeElement(tag) {
    return {
        tagName: String(tag || 'div').toUpperCase(),
        style: {}, dataset: {}, children: [], parentNode: null,
        className: '', textContent: '', innerHTML: '',
        appendChild(c) { this.children.push(c); c.parentNode = this; return c; },
        removeChild(c) { this.children.splice(this.children.indexOf(c), 1); c.parentNode = null; return c; },
        get childElementCount() { return this.children.length; },
        addEventListener() {}, removeEventListener() {},
        querySelectorAll() { return []; }, querySelector() { return null; },
        setAttribute() {}, getAttribute() { return null; },
        classList: { add() {}, remove() {}, toggle() {}, contains() { return false; } },
    };
}

const ANNOTATIONS = {
    'Situation/Subscribe': [
        { semantic: 'coordinate.latitude', jsonPath: '$.position.lat' },
        { semantic: 'coordinate.longitude', jsonPath: '$.position.lon' },
    ],
    'Tree/Children': [{ semantic: 'test.tree', jsonPath: '$.nodes' }],
    'Both/Call': [
        { semantic: 'test.tree', jsonPath: '$.nodes' },
        { semantic: 'coordinate.latitude', jsonPath: '$.position.lat' },
        { semantic: 'coordinate.longitude', jsonPath: '$.position.lon' },
    ],
};

function boot() {
    const store = new Map();
    const localStorage = {
        getItem: (k) => (store.has(k) ? store.get(k) : null),
        setItem: (k, v) => { store.set(k, String(v)); },
    };
    const win = { __BOWIRE_CONFIG__: { prefix: '' } };
    const document = {
        createElement: makeElement,
        addEventListener() {}, removeEventListener() {},
        dispatchEvent() { return true; },
        getElementById() { return null; },
        querySelectorAll() { return []; }, querySelector() { return null; },
        documentElement: { getAttribute() { return 'dark'; } },
        body: makeElement('body'),
        currentScript: null,
    };
    const fetch = (url) => {
        const q = new URL(url, 'http://host').searchParams;
        const annotations = ANNOTATIONS[q.get('service') + '/' + q.get('method')] || [];
        return Promise.resolve({ ok: true, json: async () => ({ annotations }) });
    };
    const host = {
        window: win, document, config: { prefix: '' }, render() {}, state: {}, services: [],
        el: (tag) => makeElement(tag), fetch, localStorage,
        getComputedStyle() { return { fontFamily: 'system-ui' }; },
    };
    compileFragment(EXTENSIONS, Object.keys(host), '')(host);
    compileFragment(LAYOUT, ['window', 'document', 'localStorage'], '')({ window: win, document, localStorage });
    return { fw: win.__bowireExtFramework, api: win.BowireExtensions, layout: win.__bowireLayout, localStorage };
}

const mount = () => () => {};

function map(api) {
    api.register({
        id: 'test.map', bowireApi: '1.x', kind: 'coordinate.wgs84',
        pairing: { required: ['coordinate.latitude', 'coordinate.longitude'], scope: 'same-parent' },
        viewer: { label: 'Map', defaultLayout: 'split-horizontal', mount },
    });
}

function tree(api, viewer) {
    api.register({ id: 'test.tree', bowireApi: '1.x', kind: 'test.tree', viewer: { label: 'Tree', mount, ...viewer } });
}

describe('widget layout — declared by the extension (#1084)', () => {

    it('opens a viewer that declares a split in a split', async () => {
        const { api, fw, layout } = boot();
        map(api);
        await fw.fetchEffective('Situation', 'Subscribe');

        assert.deepEqual(layout.defaultLayoutForKind('coordinate.wgs84'), { mode: 'split-horizontal', ratio: 0.5 });
        assert.equal(fw.preferredViewerExtensionForMethod('Situation', 'Subscribe').id, 'test.map');
        assert.equal(fw.preferredSplitExtensionForMethod('Situation', 'Subscribe').id, 'test.map');
    });

    it('opens a viewer that declares a tab as a tab beside the answer', async () => {
        const { api, fw, layout } = boot();
        tree(api, { defaultLayout: 'tab' });
        await fw.fetchEffective('Tree', 'Children');

        assert.deepEqual(layout.defaultLayoutForKind('test.tree'), { mode: 'tab' });
        assert.equal(fw.preferredViewerExtensionForMethod('Tree', 'Children').id, 'test.tree');
        assert.equal(fw.preferredSplitExtensionForMethod('Tree', 'Children'), null);
    });

    it('opens a viewer that declares nothing as a tab', async () => {
        const { api, fw, layout } = boot();
        tree(api, {});
        await fw.fetchEffective('Tree', 'Children');

        assert.deepEqual(layout.loadWidgetLayout('Tree', 'Children', 'test.tree', 'test.tree'), { mode: 'tab' });
        assert.equal(fw.preferredViewerExtensionForMethod('Tree', 'Children').id, 'test.tree');
    });

    it('drops an unknown layout with a warning and opens as a tab', () => {
        const { api, layout } = boot();
        const warnings = [];
        const warn = console.warn;
        console.warn = (...a) => warnings.push(a.join(' '));
        try {
            tree(api, { defaultLayout: 'sideways' });
        } finally {
            console.warn = warn;
        }
        assert.ok(warnings.some((w) => w.includes('test.tree') && w.includes('sideways')), warnings.join('\n'));
        assert.deepEqual(layout.defaultLayoutForKind('test.tree'), { mode: 'tab' });
    });

    it('lets the saved layout per method win over the declaration', async () => {
        const { api, fw, layout } = boot();
        tree(api, { defaultLayout: 'tab' });
        await fw.fetchEffective('Tree', 'Children');
        layout.saveWidgetLayout('Tree', 'Children', 'test.tree', { mode: 'split-horizontal', ratio: 0.3 });

        assert.deepEqual(layout.loadWidgetLayout('Tree', 'Children', 'test.tree', 'test.tree'), { mode: 'split-horizontal', ratio: 0.3 });
    });

    it('prefers the split viewer when a method matches both kinds', async () => {
        const { api, fw } = boot();
        tree(api, {});
        map(api);
        await fw.fetchEffective('Both', 'Call');

        assert.equal(fw.preferredViewerExtensionForMethod('Both', 'Call').id, 'test.map');
    });

    it('offers no viewer for a method no registered viewer matches, or before the annotations land', async () => {
        const { api, fw } = boot();
        tree(api, {});
        assert.equal(fw.preferredViewerExtensionForMethod('Tree', 'Children'), null, 'cold cache');
        await fw.fetchEffective('Situation', 'Subscribe');
        assert.equal(fw.preferredViewerExtensionForMethod('Situation', 'Subscribe'), null);
    });

    it('toggles between tab and split whatever the viewer declares', () => {
        const { layout } = boot();
        assert.equal(layout.cycleLayoutMode('tab', 'test.tree'), 'split-horizontal');
        assert.equal(layout.cycleLayoutMode('split-horizontal', 'test.tree'), 'tab');
        assert.equal(layout.cycleLayoutMode('split-vertical', 'coordinate.wgs84'), 'tab');
    });
});
