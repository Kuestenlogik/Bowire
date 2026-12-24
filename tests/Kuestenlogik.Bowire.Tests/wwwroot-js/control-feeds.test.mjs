// #1188 — instruments: display elements fed by a server-streaming method.
// One watch stream carries every feed while the control rail is shown, in control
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
    ['el', 'render', 'fetch', 'config', 'bowireOpenOperate', 'workspaceParam', 'document', 'window', 'serverUrls'],
    ['control-deck.js', 'control-reach.js', 'control-config.js', 'control-schema.js', 'control-derive.js', 'control-feeds.js'].map(js).join('\n') + `
    function bowireControlDeadZone(v, z) { return Math.abs(v) <= z ? 0 : (v < 0 ? -1 : 1) * (Math.abs(v) - z) / (1 - z); }
    function bowireControlScale(v, min, max) { return min + (v + 1) / 2 * (max - min); }
    function bowireControlScaleUnit(v, min, max) { return min + v * (max - min); }
    return {
        state: function () { return bowireControl; },
        readPath: bowireControlReadPath,
        takenAt: bowireControlTakenAt,
        parts: bowireControlDisplayParts,
        inputChoices: bowireControlInputChoices,
        renderMain: renderControlMain,
        removeElement: bowireControlRemoveElement,
        renameElement: bowireControlRenameElement,
        addFeed: bowireControlAddFeed,
        save: bowireControlSave,
        renderFeeds: bowireControlRenderFeeds,
        renderBindings: bowireControlRenderBindings,
        renderDeck: bowireControlRenderDeck,
        elementKey: bowireControlElementKey,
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

// extensions: control element kinds a UI extension registered, as BowireExtensions holds them.
function rig(extensions) {
    const watches = [];
    const nodes = {};
    const calls = { fetches: [], closedOperation: 0, renders: 0 };
    const window = { __bowireRailRenderers: {}, __bowireRailLeave: {} };
    if (extensions) {
        window.BowireExtensions = {
            controlElement: (kind) => extensions.find((d) => d.kind === kind) || null,
            controlElements: () => extensions.slice(),
        };
    }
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
        bowireOpenOperate: () => ({ take() {}, close() { calls.closedOperation++; }, input() {}, release() {} }),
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
    assert.equal(watches[0].request.operators, true, 'the watch reports who is in control (#1211)');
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

// #1217: a binding's service edited in the designer asks the watch for other
// services; the instruments keep what they read until a new message comes.
test('a new bound service opens the watch again but keeps the readings', async () => {
    const { api, watches } = rig();
    const s = cockpit(api);
    api.renderMain();
    watches[0].push(message(['alt-feed'], { PositionList: [{ Altitude: 30 }] }));
    await tick();
    s.bindings.push({ id: 'z', input: 'zoom', service: 'Camera', method: 'ConfigZoomLevel', template: '{"Level":0}', valuePath: 'Level',
        min: 0, max: 7, neutral: 0, deadMan: false });
    api.renderMain();
    assert.equal(watches.length, 2);
    assert.ok(watches[1].request.services.includes('Camera'));
    assert.equal(s.readings.alt.value, 30);
});

test('leaving the rail ends the watch and releases control', () => {
    const { api, watches, calls } = rig();
    const s = cockpit(api);
    api.renderMain();
    s.operation = { close() { calls.closedOperation++; } };
    s.inControl = true;
    api.leave();
    assert.ok(watches[0].signal.aborted);
    assert.equal(calls.closedOperation, 1);
    assert.equal(s.inControl, false);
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


// #1193 — element kinds a UI extension adds: an instrument of several values,
// each from its own feed, and feeds that derive what they show.

function attitudeKind() {
    const kind = {
        kind: 'test.attitude', label: 'Attitude', values: ['roll', 'pitch'],
        drawn: [], updated: [],
        render(ctx) { kind.drawn.push(ctx); return { tag: 'svg', ctx }; },
        update(node, ctx) { kind.updated.push({ node, ctx }); },
    };
    return kind;
}

const attitudeFeed = (id, value, path) => ({ id, element: 'att', service: 'CoordinateFrame', method: 'ReportAttitudes',
    request: '{}', valuePath: path, value, min: 0, max: 0, unit: '°' });

function instrumentCockpit(api, kind) {
    const s = api.state();
    s.loaded = true;
    s.serverUrl = 'onboardapi://twin';
    s.elements = [{ id: 'att', kind: kind, label: 'Attitude' }];
    s.feeds = [attitudeFeed('roll-feed', 'roll', 'Roll'), attitudeFeed('pitch-feed', 'pitch', 'Pitch')];
    return s;
}

function findNode(tree, match) {
    if (!tree || typeof tree !== 'object') return null;
    if (match(tree)) return tree;
    for (const child of [].concat(tree.children || []).flat()) {
        const hit = findNode(child, match);
        if (hit) return hit;
    }
    return null;
}

const textOf = (node) => (node == null ? '' : typeof node !== 'object' ? String(node)
    : [].concat(node.children || []).flat().map(textOf).join(''));

test('an instrument of an extension is drawn by it, with every value it shows', () => {
    const kind = attitudeKind();
    const { api } = rig([kind]);
    instrumentCockpit(api, 'test.attitude');
    const deck = api.renderDeck();
    const drawn = findNode(deck, (n) => n.tag === 'svg');
    assert.ok(drawn, 'the extension draws the element');
    assert.equal(drawn.ctx.preview, false, 'an element on the panel is not a preview');
    assert.deepEqual(Object.keys(drawn.ctx.values), ['roll', 'pitch']);
    assert.equal(drawn.ctx.values.roll, undefined, 'no value has come yet');
    assert.equal(drawn.ctx.element.id, 'att');
});

// #1206 — an extension that edits its element (a route's waypoints) learns
// whether the panel is designing, and asks it to draw again after a change.
test('an instrument learns whether the panel is designing, and can ask it to draw again', () => {
    const kind = attitudeKind();
    const { api, calls } = rig([kind]);
    const s = instrumentCockpit(api, 'test.attitude');
    let drawn = findNode(api.renderDeck(), (n) => n.tag === 'svg');
    assert.equal(drawn.ctx.designing, false);
    s.designing = true;
    drawn = findNode(api.renderDeck(), (n) => n.tag === 'svg');
    assert.equal(drawn.ctx.designing, true);
    const before = calls.renders;
    drawn.ctx.changed();
    assert.equal(calls.renders, before + 1);
});

test('each feed fills its own value of the instrument, in place', async () => {
    const kind = attitudeKind();
    const { api, watches, nodes } = rig([kind]);
    const s = instrumentCockpit(api, 'test.attitude');
    api.renderMain();
    const drawn = { drawn: true };
    nodes[api.elementKey(s.elements[0], 'instrument')] = { firstChild: drawn };
    watches[0].push(message(['roll-feed', 'pitch-feed'], { Roll: 12.5, Pitch: -3 }));
    await tick(); await tick();
    const last = kind.updated[kind.updated.length - 1];
    assert.equal(last.node, drawn);
    assert.deepEqual(last.ctx.values, { roll: 12.5, pitch: -3 });
});

test('an element whose extension is not loaded says so, and keeps its feeds', () => {
    const { api } = rig([]);
    const s = instrumentCockpit(api, 'gone.attitude');
    const missing = findNode(api.renderDeck(), (n) => String(n.attrs && n.attrs.className || '').includes('bowire-control-missing'));
    assert.ok(missing, 'the deck shows the element as missing');
    assert.ok(textOf(missing).includes('gone.attitude'));
    assert.equal(s.feeds.length, 2);
});

test('a feed that derives a rate shows it over the host\'s receive times', async () => {
    const { api, watches, nodes } = rig();
    const s = cockpit(api, [Object.assign({}, altitude, { derive: 'rate' })]);
    api.renderMain();
    const at = (ms) => new Date(Date.UTC(2026, 11, 11, 12, 0, 0) + ms).toISOString();
    const climb = (ms, alt) => ({ message: { feedIds: ['alt-feed'], receivedAt: at(ms), data: JSON.stringify({ PositionList: [{ Altitude: alt }] }) } });
    watches[0].push(climb(0, 70));
    watches[0].push(climb(1000, 72.5));
    await tick(); await tick();
    assert.equal(s.readings.alt.value, 2.5);
    assert.equal(nodes[api.elementKey(s.elements[1], 'text')].textContent, '2.5 m');
});

// #1200 — a stream may replay a backlog in a burst: received within
// milliseconds, taken over seconds. A feed that names where the message says
// when it was taken derives over those times, and never goes back in time.
const taken = (ms) => ({ Seconds: Math.floor((Date.UTC(2026, 11, 11, 12, 0, 0) + ms) / 1000), Nanoseconds: ((Date.UTC(2026, 11, 11, 12, 0, 0) + ms) % 1000) * 1e6 });
const burst = (ms, alt, time) => ({ message: { feedIds: ['alt-feed'], receivedAt: new Date(Date.UTC(2026, 11, 11, 12, 0, 5)).toISOString(),
    data: JSON.stringify({ PositionList: [{ Altitude: alt, Timestamp: [time === undefined ? taken(ms) : time] }] }) } });

test('a feed with a time path derives over when the messages were taken, not when they arrived (#1200)', async () => {
    const { api, watches } = rig();
    const s = cockpit(api, [Object.assign({}, altitude, { derive: 'rate', timePath: 'PositionList[0].Timestamp[0]' })]);
    api.renderMain();
    watches[0].push(burst(0, 70));
    watches[0].push(burst(1000, 72.5));
    await tick(); await tick();
    assert.equal(s.readings.alt.value, 2.5);
});

test('a time path reads ISO text as well as seconds and nanoseconds, in any letter case (#1200)', async () => {
    const { api, watches } = rig();
    const s = cockpit(api, [Object.assign({}, altitude, { derive: 'rate', timePath: 'PositionList[0].Timestamp[0]' })]);
    api.renderMain();
    watches[0].push(burst(0, 70, new Date(Date.UTC(2026, 11, 11, 12, 0, 0)).toISOString()));
    watches[0].push(burst(2000, 74, { seconds: Date.UTC(2026, 11, 11, 12, 0, 2) / 1000, nanos: 0 }));
    await tick(); await tick();
    assert.equal(s.readings.alt.value, 2);
});

test('a message older than the last one a feed used is skipped (#1200)', async () => {
    const { api, watches } = rig();
    const s = cockpit(api, [Object.assign({}, altitude, { timePath: 'PositionList[0].Timestamp[0]' })]);
    api.renderMain();
    watches[0].push(burst(5000, 254));
    watches[0].push(burst(0, 147));
    await tick(); await tick();
    assert.equal(s.readings.alt.value, 254);
});

test('without a time path, a message received earlier than the last one is skipped too (#1200)', async () => {
    const { api, watches } = rig();
    const s = cockpit(api);
    api.renderMain();
    const at = (ms) => new Date(Date.UTC(2026, 11, 11, 12, 0, 0) + ms).toISOString();
    const alt = (ms, v) => ({ message: { feedIds: ['alt-feed'], receivedAt: at(ms), data: JSON.stringify({ PositionList: [{ Altitude: v }] }) } });
    watches[0].push(alt(1000, 80));
    watches[0].push(alt(500, 60));
    await tick(); await tick();
    assert.equal(s.readings.alt.value, 80);
});

test('the feeds table edits where a feed reads when a message was taken (#1200)', () => {
    const { api } = rig();
    const s = cockpit(api);
    api.renderMain();
    const field = feedInput(api.renderFeeds(), 0, 'timePath');
    assert.ok(field, 'the table has a time path field');
    field.attrs.onChange({ target: { value: 'PositionList[0].Timestamp[0]' } });
    assert.equal(s.feeds[0].timePath, 'PositionList[0].Timestamp[0]');
    assert.equal(api.state().feeds[api.addFeed() ? 1 : 0].timePath, '');
});

test('a feed that derives a course reads the latitude and the longitude', async () => {
    const { api, watches } = rig();
    const s = cockpit(api, [Object.assign({}, altitude, { element: 'alt', derive: 'course',
        valuePath: 'P.Lat', longitudePath: 'P.Lon' })]);
    api.renderMain();
    const at = (ms) => new Date(Date.UTC(2026, 11, 11, 12, 0, 0) + ms).toISOString();
    const pos = (ms, lat, lon) => ({ message: { feedIds: ['alt-feed'], receivedAt: at(ms), data: JSON.stringify({ P: { Lat: lat, Lon: lon } }) } });
    watches[0].push(pos(0, 0, 0));
    watches[0].push(pos(1000, 0, 0.001));
    await tick(); await tick();
    assert.ok(Math.abs(s.readings.alt.value - 90) < 1e-6);
});

// #1227 — preparing, a feed's first value redraws the checklist once. A
// derived value can stay unknown for a long time (a hovering vehicle has no
// course): every message of such a feed was taken for its first, and redrew the
// whole workbench, which froze the page while designing a large cockpit.
test('preparing, a feed whose value stays unknown does not redraw on every message, and its first value redraws once (#1227)', async () => {
    const { api, watches, calls } = rig();
    cockpit(api, [Object.assign({}, altitude, { element: 'alt', derive: 'course',
        valuePath: 'P.Lat', longitudePath: 'P.Lon' })]);
    api.renderMain();
    const at = (ms) => new Date(Date.UTC(2026, 11, 11, 12, 0, 0) + ms).toISOString();
    const pos = (ms, lat, lon) => ({ message: { feedIds: ['alt-feed'], receivedAt: at(ms), data: JSON.stringify({ P: { Lat: lat, Lon: lon } }) } });
    const before = calls.renders;
    for (let i = 0; i < 5; i++) watches[0].push(pos(i * 1000, 0, 0));
    await tick(); await tick(); await tick();
    assert.equal(calls.renders, before, 'standing still, the course stays unknown and nothing redraws');
    watches[0].push(pos(5000, 0, 0.001));
    watches[0].push(pos(6000, 0, 0.002));
    await tick(); await tick(); await tick();
    assert.equal(calls.renders, before + 1, 'the first known course redraws the checklist once');
});

test('one button adds a control, from a gallery of every kind with a preview', () => {
    const kind = attitudeKind();
    const { api } = rig([kind]);
    const s = cockpit(api, []);
    s.designing = true;
    const before = s.elements.length;
    const add = findNode(api.renderMain(), (n) => n.attrs && n.attrs.id === 'bowire-control-add-element');
    assert.ok(add, 'one add button');
    assert.equal(findNode(api.renderMain(), (n) => n.attrs && n.attrs.id === 'bowire-control-add-lever'), null, 'not a button a kind');
    add.attrs.onClick();
    const tree = api.renderMain();
    const cards = [];
    const walk = (n) => { if (!n || typeof n !== 'object') return; if (String(n.attrs && n.attrs.id || '').startsWith('bowire-control-gallery-')) cards.push(n); [].concat(n.children || []).flat().forEach(walk); };
    walk(tree);
    const ids = cards.map((c) => c.attrs.id);
    assert.ok(ids.includes('bowire-control-gallery-stick_spring'));
    assert.ok(ids.includes('bowire-control-gallery-gauge'));
    assert.ok(ids.includes('bowire-control-gallery-test.attitude'), 'an extension\'s kind is offered with the built-in ones');
    assert.ok(kind.drawn.length > 0, 'the gallery draws a preview of the extension\'s instrument');
    assert.ok(kind.drawn.every((ctx) => ctx.preview === true), 'a gallery card tells the extension it draws a preview');
    cards.find((c) => c.attrs.id === 'bowire-control-gallery-test.attitude').attrs.onClick();
    assert.equal(s.elements.length, before + 1);
    assert.equal(s.elements[s.elements.length - 1].kind, 'test.attitude');
    assert.equal(s.gallery, false, 'picking closes the gallery');
});

test('a feed into an instrument of several values names the value it fills', () => {
    const kind = attitudeKind();
    const { api } = rig([kind]);
    instrumentCockpit(api, 'test.attitude');
    const value = findNode(api.renderFeeds(), (n) => n.tag === 'select' && String(n.attrs.id || '').endsWith('-0-value'));
    assert.ok(value, 'the feed table offers the instrument\'s values');
    const options = [].concat(value.children || []).flat().map((o) => o.attrs && o.attrs.value);
    assert.deepEqual(options, ['roll', 'pitch']);
});

test('an instrument learns when its stream ended, so it can show its off flag', async () => {
    const kind = attitudeKind();
    const { api, watches, nodes } = rig([kind]);
    const s = instrumentCockpit(api, 'test.attitude');
    api.renderMain();
    nodes[api.elementKey(s.elements[0], 'instrument')] = { firstChild: {} };
    watches[0].push({ ended: { feedIds: ['roll-feed', 'pitch-feed'] } });
    await tick(); await tick();
    assert.equal(kind.updated[kind.updated.length - 1].ctx.ended, true);
});

// #1245 — a value path that names another value of its element: a camera's
// address for the channel the target reports as active.

test('a dot inside a pick belongs to the value it picks', () => {
    const { api } = rig();
    const msg = { Info: [{ Name: 'WhepUri.Daylight', StrValue: 'http://cam/day/whep' }, { Name: 'WhepUri.Infrared', StrValue: 'http://cam/ir/whep' }] };
    assert.equal(api.readPath(msg, 'Info[Name=WhepUri.Infrared].StrValue'), 'http://cam/ir/whep');
});

test('a placeholder in a pick takes the element\'s value, and matches any text while that is unknown', () => {
    const { api } = rig();
    const msg = { Info: [{ Name: 'WhepUri.Daylight', StrValue: 'day' }, { Name: 'HlsUri.Infrared', StrValue: 'hls-ir' }, { Name: 'WhepUri.Infrared', StrValue: 'ir' }] };
    assert.equal(api.readPath(msg, 'Info[Name=WhepUri.{channel}].StrValue', { channel: 'Infrared' }), 'ir');
    assert.equal(api.readPath(msg, 'Info[Name=WhepUri.{channel}].StrValue', {}), 'day', 'unknown: the first entry that fits the rest');
    assert.equal(api.readPath(msg, 'Info[Name=WhepUri.{channel}].StrValue', { channel: 'Night' }), undefined);
    assert.equal(api.readPath(msg, 'Info[Name=WhepUri.{channel}].StrValue', { channel: 'In.*' }), undefined, 'a value is text, not a pattern');
});

const camera = (id, value, method, path) => ({ id, element: 'cam', service: 'VideoManager', method, request: '{}',
    valuePath: path, value, min: 0, max: 0 });

test('a feed whose path names a value reads its last message again when that value changes', async () => {
    const kind = { kind: 'test.video', label: 'Video', values: ['whep', 'channel'], updated: [],
        render(ctx) { return { tag: 'video', ctx }; }, update(node, ctx) { kind.updated.push(ctx); } };
    const { api, watches, nodes } = rig([kind]);
    const s = api.state();
    s.loaded = true;
    s.serverUrl = 'onboardapi://twin';
    s.elements = [{ id: 'cam', kind: 'test.video', label: 'Camera' }];
    s.feeds = [camera('addr', 'whep', 'ReportVideoSettings', 'Settings.AdditionalInfo[Name=WhepUri.{channel}].StrValue'),
        camera('chan', 'channel', 'ReportVideoStatus', 'Status.VideoChannel.VideoChannelName')];
    api.renderMain();
    nodes[api.elementKey(s.elements[0], 'instrument')] = { firstChild: { drawn: true } };
    const settings = { Settings: { AdditionalInfo: [{ Name: 'WhepUri.Daylight', StrValue: 'http://cam/day/whep' },
        { Name: 'WhepUri.Infrared', StrValue: 'http://cam/ir/whep' }] } };
    watches[0].push(message(['addr'], settings));
    await tick(); await tick();
    assert.equal(s.readings.cam.values.whep, 'http://cam/day/whep', 'no channel yet: the first address');
    watches[0].push(message(['chan'], { Status: { VideoChannel: { VideoChannelName: 'Infrared' } } }));
    await tick(); await tick();
    assert.equal(s.readings.cam.values.channel, 'Infrared');
    assert.equal(s.readings.cam.values.whep, 'http://cam/ir/whep', 'the active channel\'s address, without a new settings message');
    assert.equal(kind.updated[kind.updated.length - 1].values.whep, 'http://cam/ir/whep');
});

test('out of control the controls are dimmed, but what shows a reading is marked to stay clear (#1245)', () => {
    const kind = attitudeKind();
    const { api } = rig([kind]);
    const s = cockpit(api);
    s.elements.push({ id: 'att', kind: 'test.attitude', label: 'Attitude' });
    const deck = api.renderDeck();
    const classOf = (id) => String(findNode(deck, (n) => n.attrs && n.attrs['data-element'] === id).attrs.className);
    assert.ok(!classOf('left').includes('bowire-control-reading'), 'a stick is a control');
    assert.ok(classOf('alt').includes('bowire-control-reading'), 'a gauge shows a reading');
    assert.ok(classOf('att').includes('bowire-control-reading'), 'so does an extension\'s instrument');
});

// #1246 — an extension's element that takes input: offered to bindings, and
// sending whole steps through the panel's input, only in control.
test('an extension\'s element that takes input is a binding input and sends whole steps in control', () => {
    const kind = { kind: 'test.video', label: 'Video', values: ['channel'], takesInput: true, drawn: [],
        render(ctx) { kind.drawn.push(ctx); return { tag: 'video', ctx }; } };
    const { api } = rig([kind, attitudeKind()]);
    const s = api.state();
    s.loaded = true;
    s.serverUrl = 'onboardapi://twin';
    s.elements = [{ id: 'cam', kind: 'test.video', label: 'Camera' }, { id: 'att', kind: 'test.attitude', label: 'Attitude' }];
    s.feeds = [];
    s.bindings = [{ id: 'channel', input: 'cam', service: 'VideoManager', method: 'ConfigVideoChannel', template: '{"VideoChannelName":""}',
        valuePath: 'VideoChannelName', min: 0, max: 1, neutral: 0, choices: ['Daylight', 'Infrared'] }];
    assert.deepEqual(api.inputChoices(), ['cam'], 'an instrument without input offers none');
    const sent = [];
    api.renderDeck();
    let ctx = kind.drawn[kind.drawn.length - 1];
    assert.deepEqual(ctx.bindings.map((b) => b.id), ['channel']);
    assert.equal(ctx.inControl, false);
    ctx.input(1);
    assert.deepEqual(sent, [], 'nothing without control');
    s.inControl = true;
    s.operation = { input: (id, v) => sent.push([id, v]) };
    api.renderDeck();
    ctx = kind.drawn[kind.drawn.length - 1];
    assert.equal(ctx.inControl, true);
    ctx.input(0.8);
    ctx.input(7);
    assert.deepEqual(sent, [['channel', 1], ['channel', 1]], 'rounded to a whole step, within the binding\'s range');
});

// #1338 — a binding whose choices a feed reports has no fixed top: a third
// channel the camera reports is sent above the max the cockpit was saved with.
test('an extension\'s element sends a choices-feed binding\'s index above its max (#1338)', () => {
    const kind = { kind: 'test.video', label: 'Video', values: ['channel', 'channels'], takesInput: true, drawn: [],
        render(ctx) { kind.drawn.push(ctx); return { tag: 'video', ctx }; } };
    const { api } = rig([kind]);
    const s = api.state();
    s.loaded = true;
    s.serverUrl = 'onboardapi://twin';
    s.elements = [{ id: 'cam', kind: 'test.video', label: 'Camera' }];
    s.feeds = [];
    s.bindings = [{ id: 'channel', input: 'cam', service: 'VideoManager', method: 'ConfigVideoChannel', template: '{"VideoChannelName":""}',
        valuePath: 'VideoChannelName', min: 0, max: 1, neutral: 0, choicesFeed: 'chans' }];
    const sent = [];
    s.inControl = true;
    s.operation = { input: (id, v) => sent.push([id, v]) };
    api.renderDeck();
    const ctx = kind.drawn[kind.drawn.length - 1];
    ctx.input(2);
    ctx.input(-3);
    assert.deepEqual(sent, [['channel', 2], ['channel', 0]], 'whole, not below min, and not held to max');
});

test('the bindings table edits a binding\'s choices as text with commas (#1246)', () => {
    const { api } = rig();
    const s = cockpit(api);
    s.bindings = [{ id: 'b1', input: 'left.x', service: 'S', method: 'M', template: '{}', valuePath: 'V', min: 0, max: 1, neutral: 0 }];
    s.designing = true;
    const table = api.renderBindings();
    const field = findNode(table, (n) => n.tag === 'input' && n.attrs.id && n.attrs.id.includes('choices'));
    assert.equal(field.attrs.value, '');
    field.attrs.onChange({ target: { value: 'Daylight, Infrared ,' } });
    assert.deepEqual(s.bindings[0].choices, ['Daylight', 'Infrared']);
});

// #1228 — the time path cases the server's FeedDerivation.TakenAt is held to as well.
test('a time path reads as the shared cases say (#1228)', () => {
    const cases = JSON.parse(readFileSync(resolve(here, '../Fixtures/control/derive-cases.json'), 'utf8')).takenAt;
    const api = load({ el: () => ({}), render: () => {}, fetch: async () => ({}), config: { prefix: '' }, bowireOpenOperate: () => ({}),
        workspaceParam: () => '', document: { getElementById: () => null, addEventListener() {} }, window: { __bowireRailRenderers: {}, __bowireRailLeave: {} }, serverUrls: [] });
    for (const c of cases) {
        const at = api.takenAt(c.value);
        if (c.expect === null) assert.ok(Number.isNaN(at), `${c.name}: ${at}`);
        else assert.equal(at, c.expect, c.name);
    }
});
