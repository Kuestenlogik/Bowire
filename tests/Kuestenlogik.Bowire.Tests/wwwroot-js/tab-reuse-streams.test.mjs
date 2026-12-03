// #1131 — reusing or letting go of a tab never ends a stream another tab
// runs. The subscription registry has one entry per service and method, so
// a tab that is released under a method's name lets go of whatever stream
// that method has — including one another tab started.
//
// openTab, releaseTabState and the registry are snipped out of prologue.js
// and run against stand-ins for the rest of the workbench.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFragment } from './_load-fragment.mjs';

const SRC = readFragment('../../../src/Kuestenlogik.Bowire/wwwroot/js/prologue.js');

// The functions here hold no regex or template literal with braces, so a
// brace count that skips strings and comments finds their ends.
function extractFn(name) {
    const needle = `function ${name}(`;
    const start = SRC.indexOf(needle);
    assert.ok(start >= 0, `${needle} not found`);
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

const FUNCTIONS = ['channelStoreKey', 'notifySubscriptionsChanged', 'registerSubscription', 'unregisterSubscription',
    'findSubscription', 'tabHasLiveWork', 'releaseTabState', 'otherTabRuns', 'openTab'];

function workbench(tabs, activeId) {
    const host = {
        requestTabs: tabs,
        activeTabId: activeId,
        activeTab: () => tabs.find((t) => t.id === host.activeTabId) || null,
        jobsDone: [],
    };
    const body = `
        var subscriptionRegistry = {};
        var subscriptionListeners = [];
        var activeTabId = host.activeTabId;
        var requestTabs = host.requestTabs;
        var freeformRequest = null;
        var serviceCompareOpen = false;
        var sidebarCollapsed = false;
        var expandedServices = new Set();
        var config = { prefix: '/bowire' };
        function activeTab() { return host.activeTab(); }
        function markJobDone(s, m) { host.jobsDone.push(s + '/' + m); }
        function newTabState() { return { isExecuting: false, sseSource: null, duplexConnected: false, duplexSseSource: null }; }
        function focusedPane() { return { id: 'pane_1' }; }
        function focusPaneTab(pane, id) { activeTabId = id; host.activeTabId = id; }
        function nextTabId() { return 'tab_' + (requestTabs.length + 1); }
        function switchTab() {}
        function persistRequestTabs() {}
        function resetTabViewState() {}
        function addRecentMethod() {}
        function persistExpandedServices() {}
        function isMobile() { return false; }
        function render() {}
        ${FUNCTIONS.map(extractFn).join('\n')}
        return { openTab, releaseTabState, registerSubscription, findSubscription };`;
    // eslint-disable-next-line no-new-func
    return { api: new Function('host', body)(host), host };
}

function source() {
    return { closed: false, close() { this.closed = true; } };
}

function streaming(id, method, es) {
    return { id, serviceKey: 'Cluster', methodKey: method, paneId: 'pane_1',
        state: { isExecuting: true, sseSource: es, duplexConnected: false, duplexSseSource: null } };
}

function idle(id, method) {
    return { id, serviceKey: 'Cluster', methodKey: method, paneId: 'pane_1',
        state: { isExecuting: false, sseSource: null, duplexConnected: false, duplexSseSource: null } };
}

const Svc = { name: 'Cluster' };
const Events = { name: 'Events', serverStreaming: true };

test('opening a method in an idle tab leaves the stream of that method in another tab running', () => {
    const es = source();
    const tabs = [streaming('tab_1', 'Events', es), idle('tab_2', 'Down')];
    const { api } = workbench(tabs, 'tab_2');
    api.registerSubscription('Cluster', 'Events', 'server', es);

    api.openTab(Svc, Events);

    assert.equal(es.closed, false, 'the running stream was closed');
    assert.ok(api.findSubscription('Cluster', 'Events'), 'the running stream was unregistered');
    assert.equal(tabs[1].methodKey, 'Events', 'the idle tab took the method');
    assert.equal(tabs.length, 2, 'the idle tab was reused, not a new one opened');
});

test('letting go of an idle tab leaves the stream of its method in another tab running', () => {
    const es = source();
    const tabs = [streaming('tab_1', 'Events', es), idle('tab_2', 'Events')];
    const { api, host } = workbench(tabs, 'tab_2');
    api.registerSubscription('Cluster', 'Events', 'server', es);

    api.releaseTabState(tabs[1]);

    assert.equal(es.closed, false);
    assert.ok(api.findSubscription('Cluster', 'Events'));
    assert.deepEqual(host.jobsDone, []);
});

test('letting go of the tab that runs a stream ends it and unregisters it', () => {
    const es = source();
    const tabs = [streaming('tab_1', 'Events', es), idle('tab_2', 'Down')];
    const { api, host } = workbench(tabs, 'tab_1');
    api.registerSubscription('Cluster', 'Events', 'server', es);

    api.releaseTabState(tabs[0]);

    assert.equal(es.closed, true);
    assert.equal(api.findSubscription('Cluster', 'Events'), null);
    assert.deepEqual(host.jobsDone, ['Cluster/Events']);
});

test('reusing an idle tab lets go of the method it held', () => {
    const tabs = [idle('tab_1', 'Down')];
    const { api, host } = workbench(tabs, 'tab_1');
    api.registerSubscription('Cluster', 'Down', 'server', null);

    api.openTab(Svc, Events);

    assert.equal(api.findSubscription('Cluster', 'Down'), null);
    assert.deepEqual(host.jobsDone, ['Cluster/Down']);
});
