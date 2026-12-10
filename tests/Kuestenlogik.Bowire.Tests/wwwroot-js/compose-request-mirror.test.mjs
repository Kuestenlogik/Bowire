// Compose mirrors the request of its active tab into the shared
// `freeformRequest` on every render and leaves it there when the operator
// moves to another rail. Discover must not read that mirror as a draft of
// its own tab: its renderer treats a request-builder request as a stray and
// punts back to Compose (flipping railMode), so the next method opened from
// Discover showed the old Compose tab instead of its own form. And a tab
// switch in Discover must not pin the mirror onto the tab it leaves.
//
// switchTab and the mirror guard are snipped out of prologue.js and run
// against stand-ins for the rest of the workbench.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFragment } from './_load-fragment.mjs';

const SRC = readFragment('../../../src/Kuestenlogik.Bowire/wwwroot/js/prologue.js');

// The functions here hold no regex or template literal with braces, so a
// brace count that skips strings and comments finds their ends.
function extractFn(name) {
    const needle = `function ${name}(`;
    const start = SRC.indexOf(needle);
    // A function the workbench lacks stays out, so a test that needs it
    // fails on its own instead of taking every other test down with it.
    if (start < 0) return '';
    let depth = 0;
    let i = SRC.indexOf('{', start);
    for (; i < SRC.length; i++) {
        const c = SRC[i];
        const n = SRC[i + 1];
        if (c === '/' && n === '/') { i = SRC.indexOf('\n', i); continue; }
        if (c === '/' && n === '*') { i = SRC.indexOf('*/', i + 2) + 1; continue; }
        if (c === '"' || c === "'") {
            for (i++; i < SRC.length && SRC[i] !== c; i++) if (SRC[i] === '\\') i++;
            continue;
        }
        if (c === '{') depth++;
        else if (c === '}' && --depth === 0) return SRC.slice(start, i + 1);
    }
    throw new Error(`${name}: no end`);
}

const FUNCTIONS = ['isComposeTabRequest', 'dropComposeRequestMirror', 'switchTab'];

function workbench({ tabs, activeId, composeTabs, freeform }) {
    const host = { tabs, activeId, composeTabs, freeform };
    const body = `
        var requestTabs = host.tabs;
        var activeTabId = host.activeId;
        var composeTabs = host.composeTabs;
        var freeformRequest = host.freeform;
        var expandedServices = new Set();
        var collapsedSources = new Set();
        function paneById() { return { id: 'pane_1' }; }
        function focusedPane() { return { id: 'pane_1' }; }
        function focusPaneTab(pane, id) { activeTabId = id; }
        function persistRequestTabs() {}
        function persistExpandedServices() {}
        function persistCollapsedSources() {}
        function resetTabViewState() {}
        function render() {}
        ${FUNCTIONS.map(extractFn).join('\n')}
        return {
            switchTab,
            dropComposeRequestMirror: typeof dropComposeRequestMirror === 'function'
                ? dropComposeRequestMirror
                : function () { throw new Error('dropComposeRequestMirror is missing'); },
            freeform: function () { return freeformRequest; },
            activeId: function () { return activeTabId; }
        };`;
    // eslint-disable-next-line no-new-func
    return new Function('host', body)(host);
}

function methodTab(id, service, method) {
    return { id, serviceKey: service, methodKey: method, paneId: 'pane_1',
        service: { name: service }, method: { name: method } };
}

function builderRequest(url) {
    return { protocol: 'rest', serverUrl: url, _requestBuilder: { protocol: 'rest' } };
}

test('what Compose left behind is not a Discover draft', () => {
    const composeRequest = builderRequest('https://api.example.com/users');
    const api = workbench({
        tabs: [methodTab('tab_1', 'Pets', 'GET__pets')],
        activeId: 'tab_1',
        composeTabs: [{ id: 'design_1', request: composeRequest }],
        freeform: composeRequest,
    });

    api.dropComposeRequestMirror();

    assert.equal(api.freeform(), null, 'Discover would punt back to the Compose tab');
});

test('a request no Compose tab owns stays for Discover to show or adopt', () => {
    const stray = builderRequest('https://stray.example.com');
    const classic = { protocol: 'grpc', serverUrl: 'http://localhost:5183', service: 'Greeter', method: 'SayHello' };
    for (const freeform of [stray, classic]) {
        const api = workbench({
            tabs: [methodTab('tab_1', 'Pets', 'GET__pets')],
            activeId: 'tab_1',
            composeTabs: [{ id: 'design_1', request: builderRequest('https://api.example.com/users') }],
            freeform,
        });

        api.dropComposeRequestMirror();

        assert.equal(api.freeform(), freeform);
    }
});

test('a tab switch in Discover does not pin the Compose request onto the tab it leaves', () => {
    const composeRequest = builderRequest('https://api.example.com/users');
    const tabs = [methodTab('tab_1', 'Pets', 'GET__pets'), methodTab('tab_2', 'Greeter', 'SayHello')];
    const api = workbench({
        tabs,
        activeId: 'tab_1',
        composeTabs: [{ id: 'design_1', request: composeRequest }],
        freeform: composeRequest,
    });

    api.switchTab('tab_2');
    api.switchTab('tab_1');

    assert.equal(tabs[0].freeform, undefined, 'the Compose request was pinned onto a Discover tab');
    assert.equal(api.freeform(), null, 'returning to the tab brings the Compose request back');
    assert.equal(api.activeId(), 'tab_1');
});

test('a tab switch still keeps a Discover draft with the tab it belongs to', () => {
    const draft = { protocol: 'grpc', serverUrl: 'http://localhost:5183', service: 'Greeter', method: 'SayHello' };
    const tabs = [methodTab('tab_1', 'Greeter', 'SayHello'), methodTab('tab_2', 'Pets', 'GET__pets')];
    const api = workbench({ tabs, activeId: 'tab_1', composeTabs: [], freeform: draft });

    api.switchTab('tab_2');
    assert.equal(api.freeform(), null);
    api.switchTab('tab_1');

    assert.equal(api.freeform(), draft);
});
