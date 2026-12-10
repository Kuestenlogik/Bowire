// #1188 — instruments: display elements fed by a server-streaming method.
// One watch stream carries every feed while the control rail is shown, armed
// or not, and ends when the rail is left; each message moves the instruments
// it feeds.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { compileFragment } from './_load-fragment.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const js = (name) => readFileSync(resolve(here, '../../../src/Kuestenlogik.Bowire.Control/wwwroot/js', name), 'utf8');

const load = compileFragment(
    '../../../src/Kuestenlogik.Bowire.Control/wwwroot/js/control-rail.js',
    ['el', 'render', 'fetch', 'config', 'bowireOpenDrive', 'workspaceParam', 'document', 'window', 'serverUrls'],
    ['control-deck.js', 'control-config.js', 'control-schema.js', 'control-feeds.js'].map(js).join('\n') + `
    function bowireControlDeadZone(v, z) { return Math.abs(v) <= z ? 0 : (v < 0 ? -1 : 1) * (Math.abs(v) - z) / (1 - z); }
    function bowireControlScale(v, min, max) { return min + (v + 1) / 2 * (max - min); }
    function bowireControlScaleUnit(v, min, max) { return min + v * (max - min); }
    return {
        state: function () { return bowireControl; },
        readPath: bowireControlReadPath,
        parts: bowireControlDisplayParts,
        inputChoices: bowireControlInputChoices,
        renderMain: renderControlMain,
        removeElement: bowireControlRemoveElement,
        renameElement: bowireControlRenameElement,
        addFeed: bowireControlAddFeed,
        save: bowireControlSave,
        renderFeeds: bowireControlRenderFeeds,
        leave: function () { return window.__bowireRailLeave.control(); },
    };
`);


const tick = () => new Promise((resolve) => setImmediate(resolve));

// A response body the test writes line by line, as the server streams the watch.
function streamBody() {
    const waiting = [];
    const queued = [];
    const encoder = new TextEncoder();
    const deliver = (item) => (waiting.length ? waiting.shift()(item) : queued.push(item));
    return {
        reader: {
            read: () => (queued.length ? Promise.resolve(queued.shift()) : new Promise((resolve) => waiting.push(resolve))),
            releaseLock() {},
        },
        push: (event) => deliver({ done: false, value: encoder.encode(JSON.stringify(event) + '\n') }),
        end: () => deliver({ done: true }),
    };
}

function rig() {
    const watches = [];
    const nodes = {};
    const calls = { fetches: [], closedDrive: 0, renders: 0 };
    const window = { __bowireRailRenderers: {}, __bowireRailLeave: {} };
    const api = load({
        el: (tag, attrs, ...children) => ({ tag, attrs: attrs || {}, children }),
        render: () => { calls.renders++; },
        fetch: async (url, init) => {
            calls.fetches.push({ url, init });
            if (String(url).includes('control:watch')) {
                const body = streamBody();
                const watch = { url, request: JSON.parse(init.body), signal: init.signal, push: body.push, end: body.end };
                watches.push(watch);
                init.signal.addEventListener('abort', () => body.end());
                return { ok: true, status: 200, body: { getReader: () => body.reader } };
            }
            return { ok: true, status: 200, json: async () => ({ name: 'Drone', revision: 2 }) };
        },
        config: { prefix: '/bowire' },
        bowireOpenDrive: () => ({ arm() {}, close() { calls.closedDrive++; }, input() {}, release() {} }),
        workspaceParam: () => '?workspaceId=ws-1',
        document: { getElementById: (id) => nodes[id] || (nodes[id] = { id, textContent: '', style: {}, className: '' }) },
        window,
        serverUrls: ['onboardapi://twin'],
    });
    return { api, watches, nodes, calls };
}

const altitude = { id: 'alt-feed', element: 'alt', service: 'CoordinateFrame', method: 'ReportPositions', request: '{}',
    valuePath: 'PositionList[0].Altitude', min: 0, max: 120, unit: 'm' };

function cockpit(api, feeds) {
    const s = api.state();
    s.loaded = true;
    s.serverUrl = 'onboardapi://twin';
    s.elements = [{ id: 'left', kind: 'stick_spring', label: 'left' }, { id: 'alt', kind: 'gauge', label: 'Altitude' },
        { id: 'lamp', kind: 'lamp', label: 'Lamp' }];
    s.feeds = feeds || [Object.assign({}, altitude)];
    return s;
}

const message = (feedIds, obj) => ({ message: { feedIds, data: JSON.stringify(obj) } });

test('a value path reads dotted fields and list entries', () => {
    const { api } = rig();
    const msg = { PositionList: [{ Altitude: 42.5 }, { Altitude: 7 }], IsRemoved: false };
    assert.equal(api.readPath(msg, 'PositionList[0].Altitude'), 42.5);
    assert.equal(api.readPath(msg, 'PositionList[1].Altitude'), 7);
    assert.equal(api.readPath(msg, 'IsRemoved'), false);
    assert.equal(api.readPath(msg, 'PositionList[5].Altitude'), undefined);
    assert.equal(api.readPath(msg, 'Nothing.Here'), undefined);
});

test('a list entry can be picked by a field instead of its position', () => {
    const { api } = rig();
    const msg = { AxisRotations: [{ AxisId: 'Yaw', Angle: [-10] }, { AxisId: 'YawAbsolute', Angle: [243.6] }] };
    assert.equal(api.readPath(msg, 'AxisRotations[AxisId=YawAbsolute].Angle[0]'), 243.6);
    assert.equal(api.readPath(msg, 'AxisRotations[AxisId=Nothing].Angle[0]'), undefined);
});

test('a display element offers nothing to bind', () => {
    const { api } = rig();
    cockpit(api);
    assert.deepEqual(api.inputChoices(), ['left.x', 'left.y']);
});

test('showing the rail opens one watch for every feed: a browser has few connections per host', () => {
    const { api, watches } = rig();
    const s = cockpit(api, [Object.assign({}, altitude), Object.assign({}, altitude, { id: 'lamp-feed', element: 'lamp', valuePath: 'IsRemoved' })]);
    api.renderMain();
    assert.equal(watches.length, 1);
    assert.equal(watches[0].url, '/bowire/api/v1/control:watch');
    assert.equal(watches[0].request.serverUrl, 'onboardapi://twin');
    assert.equal(watches[0].request.protocol, 'onboardapi');
    assert.deepEqual(watches[0].request.feeds.map(f => f.id), ['alt-feed', 'lamp-feed']);
    api.renderMain();
    assert.equal(watches.length, 1, 'a re-render keeps the watch');
    assert.equal(s.feeds.length, 2);
});

test('changing the call of a feed opens the watch again', () => {
    const { api, watches } = rig();
    const s = cockpit(api);
    api.renderMain();
    s.feeds[0].method = 'ReportHeights';
    api.renderMain();
    assert.equal(watches.length, 2);
    assert.ok(watches[0].signal.aborted);
    assert.ok(!watches[1].signal.aborted);
});

// The input in the feed table's tree whose id ends with -<row>-<field>.
function feedInput(tree, row, field) {
    const walk = (node) => {
        if (!node || typeof node !== 'object') return null;
        if (node.tag === 'input' && String(node.attrs.id || '').endsWith('-' + row + '-' + field)) return node;
        for (const child of [].concat(node.children || []).flat()) {
            const hit = walk(child);
            if (hit) return hit;
        }
        return null;
    };
    return walk(tree);
}

test('editing the call of a feed opens the watch again at once', () => {
    const { api, watches, calls } = rig();
    const s = cockpit(api);
    api.renderMain();
    const before = calls.renders;
    feedInput(api.renderFeeds(), 0, 'request').attrs.onChange({ target: { value: '{"Count":1}' } });
    assert.equal(s.feeds[0].request, '{"Count":1}');
    assert.ok(calls.renders > before, 'the panel renders, which reopens the watch');
    api.renderMain();
    assert.equal(watches.length, 2);
    assert.equal(watches[1].request.feeds[0].request, '{"Count":1}');
});

test('what is read from a message changes without a new watch', () => {
    const { api, watches } = rig();
    const s = cockpit(api);
    api.renderMain();
    s.feeds[0].valuePath = 'PositionList[0].Height';
    s.feeds[0].match = 'KeyId=Drone_A';
    s.feeds[0].max = 300;
    s.feeds[0].unit = 'ft';
    api.renderMain();
    assert.equal(watches.length, 1);
});

test('leaving the rail ends the watch and disarms the panel', () => {
    const { api, watches, calls } = rig();
    const s = cockpit(api);
    api.renderMain();
    s.drive = { close() { calls.closedDrive++; } };
    s.armed = true;
    api.leave();
    assert.ok(watches[0].signal.aborted);
    assert.equal(calls.closedDrive, 1);
    assert.equal(s.armed, false);
    api.renderMain();
    assert.equal(watches.length, 2, 'coming back opens it again');
});

test('a message moves every instrument it feeds', async () => {
    const { api, watches, nodes } = rig();
    const s = cockpit(api, [Object.assign({}, altitude), Object.assign({}, altitude, { id: 'lamp-feed', element: 'lamp', valuePath: 'IsRemoved' })]);
    api.renderMain();
    watches[0].push(message(['alt-feed', 'lamp-feed'], { PositionList: [{ Altitude: 30 }], IsRemoved: true }));
    await tick();
    assert.equal(s.readings.alt.value, 30);
    assert.equal(s.readings.lamp.value, true);
    const key = (element, part) => 'bowire-control-el-' + s.gen + '-' + element + '-' + part;
    assert.equal(nodes[key('alt', 'text')].textContent, '30 m');
    assert.equal(nodes[key('alt', 'fill')].style.width, '25%');
    assert.equal(nodes[key('lamp', 'lamp')].className, 'bowire-control-lamp bowire-control-lamp-on');
});

test('how each display shows a value', () => {
    const { api } = rig();
    const feed = { min: 0, max: 120, unit: 'm' };
    assert.deepEqual(api.parts({ kind: 'gauge' }, feed, { value: 150 }), { text: '150 m', fraction: 1, angle: 0, on: true });
    assert.equal(api.parts({ kind: 'dial' }, { unit: '°' }, { value: 450 }).angle, 90);
    assert.equal(api.parts({ kind: 'lamp' }, {}, { value: false }).on, false);
    assert.equal(api.parts({ kind: 'lamp' }, {}, { value: 2 }).on, true);
    assert.equal(api.parts({ kind: 'readout' }, { unit: '' }, { value: 1.23456 }).text, '1.235');
    assert.equal(api.parts({ kind: 'readout' }, { unit: '' }, {}).text, '–');
});

test('a message without the value, or a stream that failed, says so on the instrument', async () => {
    const { api, watches } = rig();
    const s = cockpit(api);
    api.renderMain();
    watches[0].push(message(['alt-feed'], { Other: 1 }));
    await tick();
    assert.equal(s.readings.alt.missing, true);
    watches[0].push({ ended: { feedIds: ['alt-feed'], message: 'not permitted' } });
    await tick();
    assert.equal(s.readings.alt.error, 'not permitted');
});

test('a watch the server refuses shows why on every instrument', async () => {
    const { api, watches } = rig();
    const s = cockpit(api);
    api.renderMain();
    watches[0].push({ code: 7, message: 'no right to watch' });
    watches[0].end();
    await tick();
    await tick();
    assert.equal(s.readings.alt.error, 'no right to watch');
});

test('a feed with a filter reads only the messages that match it', async () => {
    const { api, watches } = rig();
    const s = cockpit(api, [Object.assign({}, altitude, { match: 'KeyId=Drone_A' })]);
    api.renderMain();
    watches[0].push(message(['alt-feed'], { KeyId: 'Drone_A', PositionList: [{ Altitude: 30 }] }));
    watches[0].push(message(['alt-feed'], { KeyId: 'Drone_B', PositionList: [{ Altitude: 99 }] }));
    await tick();
    assert.equal(s.readings.alt.value, 30);
    assert.equal(s.readings.alt.missing, undefined);
});

test('removing a display element removes its feeds; renaming it moves them', () => {
    const { api } = rig();
    const s = cockpit(api);
    assert.ok(api.renameElement('alt', 'height'));
    assert.equal(s.feeds[0].element, 'height');
    api.removeElement('height');
    assert.deepEqual(s.feeds, []);
});

test('a new feed goes to a display element', () => {
    const { api } = rig();
    const s = cockpit(api, []);
    api.addFeed();
    assert.equal(s.feeds.length, 1);
    assert.equal(s.feeds[0].element, 'alt');
});

test('saving keeps the feeds', async () => {
    const { api, calls } = rig();
    const s = cockpit(api);
    s.name = 'Drone';
    await api.save();
    const body = JSON.parse(calls.fetches.find(f => f.init && f.init.method === 'PUT').init.body);
    assert.equal(body.cockpit.feeds[0].valuePath, 'PositionList[0].Altitude');
});
