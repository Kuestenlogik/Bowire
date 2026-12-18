// #1185 — the control rail: named elements on the deck, what each binding
// sends, letting go, the configuration tables, and saving with the revision
// the bindings were loaded at. el() is a stub that returns a plain tree, so
// handlers can be called as the browser would.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { compileFragment, t } from './_load-fragment.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const js = (name) => readFileSync(resolve(here, '../../../src/Kuestenlogik.Bowire.Control/wwwroot/js', name), 'utf8');

const load = compileFragment(
    '../../../src/Kuestenlogik.Bowire.Control/wwwroot/js/control-rail.js',
    ['el', 'render', 'fetch', 'config', 'bowireOpenOperate', 'workspaceParam', 'document', 'window', 'serverUrls', 'sessionStorage', 'navigator', 'bowireCanAdminister'],
    js('control-deck.js') + '\n' + js('control-reach.js') + '\n' + js('control-arrange.js') + '\n' + js('control-route.js') + '\n' + js('control-config.js') + '\n' + js('control-schema.js') + '\n' + js('control-feeds.js') + '\n' + js('control-derive.js') + '\n' + js('control-check.js') + `
    function bowireControlDeadZone(v, z) { return Math.abs(v) <= z ? 0 : (v < 0 ? -1 : 1) * (Math.abs(v) - z) / (1 - z); }
    function bowireControlScale(v, min, max) { return min + (v + 1) / 2 * (max - min); }
    function bowireControlScaleUnit(v, min, max) { return min + v * (max - min); }
    return {
        state: function () { return bowireControl; },
        padValue: bowireControlPadValue,
        valueFor: bowireControlValueFor,
        input: bowireControlInput,
        renderElement: bowireControlRenderElement,
        renderMain: renderControlMain,
        save: bowireControlSave,
        load: bowireControlLoad,
        rename: bowireControlRename,
        remove: bowireControlDelete,
        setDefault: bowireControlSetDefault,
        usePreset: bowireControlUsePreset,
        pick: bowireControlPick,
        choices: bowireControlChoices,
        addElement: bowireControlAddElement,
        removeElement: bowireControlRemoveElement,
        renameElement: bowireControlRenameElement,
        addBinding: bowireControlAddBinding,
        moveElement: bowireControlMoveElement,
        step: bowireControlStep,
        moveLever: bowireControlMoveLever,
        letGo: bowireControlLetGo,
        take: bowireControlTake,
        release: bowireControlRelease,
        fly: bowireControlFly,
        routeProblem: bowireControlRouteProblem,
        instrumentContext: bowireControlInstrumentContext,
        reading: bowireControlReading,
        reachReported: bowireControlReachReported,
        operatorsReported: bowireControlOperatorsReported,
        operatorsLine: bowireControlOperatorsLine,
        routeContext: bowireControlRouteContext,
        routeSummary: bowireControlRouteSummary,
        check: bowireControlCheck,
        reachCheck: bowireControlReachCheck,
        holdsEscape: bowireControlHoldsEscape,
    };
`);

// routes: (method, path) => body or undefined (then a 200 with a cockpit at revision 8).
function rig(routes, extra) {
    const calls = { inputs: [], releases: 0, fetches: [] };
    const operation = {
        input: (id, v) => calls.inputs.push([id, v]),
        release: () => { calls.releases++; },
        take: () => {}, close: () => {},
    };
    const api = load({
        el: (tag, attrs, ...children) => ({ tag, attrs: attrs || {}, children }),
        render: () => { calls.renders = (calls.renders || 0) + 1; },
        fetch: async (url, init) => {
            calls.fetches.push({ url, init });
            const method = (init && init.method) || 'GET';
            const routed = routes ? await routes(method, url.split('?')[0].replace('/bowire/api/v1/control', '')) : undefined;
            const body = routed !== undefined ? routed : { revision: 8, bindings: [], elements: [] };
            return { ok: true, status: 200, json: async () => body };
        },
        config: { prefix: '/bowire' },
        bowireOpenOperate: () => operation,
        workspaceParam: (prefixed) => (prefixed ? '&' : '?') + 'workspaceId=ws-1',
        document: { getElementById: () => null },
        window: { __bowireRailRenderers: {} },
        serverUrls: ['http://twin'],
        sessionStorage: (extra && extra.sessionStorage) || undefined,
        navigator: (extra && extra.navigator) || undefined,
    });
    return { api, calls, operation };
}

const bind = (id, input, extra) => Object.assign({ id, input, service: 'HidJoystick', method: 'ReportAxis',
    template: '{"KeyAxisIndex":0,"Value":0}', valuePath: 'Value', min: -1, max: 1, neutral: 0, deadMan: true, deadZone: 0 }, extra || {});
const element = (id, kind, extra) => Object.assign({ id, kind, label: id }, extra || {});

function controlled(api, operation, elements, bindings) {
    const s = api.state();
    s.elements = elements;
    s.bindings = bindings;
    s.operation = operation;
    s.inControl = true;
    return s;
}

function find(node, pred) {
    if (!node || typeof node !== 'object') return null;
    if (pred(node)) return node;
    for (const c of (node.children || []).flat(Infinity)) {
        const hit = find(c, pred);
        if (hit) return hit;
    }
    return null;
}

const pad = (tree) => find(tree, n => n.attrs && n.attrs.className === 'bowire-control-pad');

test('a pad maps a pointer to -1..1, up is positive', () => {
    const { api } = rig();
    const rect = { left: 100, top: 50, width: 200, height: 200 };
    assert.deepEqual(api.padValue(rect, 200, 150), { x: 0, y: 0 });
    assert.deepEqual(api.padValue(rect, 300, 50), { x: 1, y: 1 });
    assert.deepEqual(api.padValue(rect, 100, 250), { x: -1, y: -1 });
    assert.deepEqual(api.padValue(rect, 900, -400), { x: 1, y: 1 });
});

test('each kind of element turns its raw value into the binding range its own way', () => {
    const { api } = rig();
    assert.equal(api.valueFor(bind('a', 'left.x', { deadZone: 0.1 }), 0.05, 'stick_spring'), 0);
    assert.equal(api.valueFor(bind('a', 'left.x', { invert: true }), 0.5, 'stick_hold'), -0.5);
    assert.equal(api.valueFor(bind('z', 'thrust', { min: 0, max: 10 }), 0.5, 'lever'), 5);
    assert.equal(api.valueFor(bind('z', 'thrust', { min: 0, max: 10, invert: true }), 0.2, 'lever'), 8);
    const centered = element('lift', 'lever', { centered: true });
    assert.equal(api.valueFor(bind('l', 'lift', { min: -2, max: 2 }), -0.5, 'lever', centered), -1);
    assert.equal(api.valueFor(bind('l', 'lift', { min: -2, max: 2, deadZone: 0.1 }), 0.05, 'lever', centered), 0);
    assert.equal(api.valueFor(bind('s', 'zoom', { min: 0, max: 7 }), 3.4, 'stepper'), 3);
    assert.equal(api.valueFor(bind('s', 'zoom', { min: 0, max: 7 }), 12, 'stepper'), 7);
    assert.equal(api.valueFor(bind('b', 'fire', { min: 0, max: 1 }), true, 'button'), 1);
    assert.equal(api.valueFor(bind('b', 'light', { min: 0, max: 1 }), false, 'toggle'), 0);
});

test('without control, input sends nothing; in control, every binding of the input sends', () => {
    const { api, calls, operation } = rig();
    const s = controlled(api, operation, [element('right', 'stick_spring')],
        [bind('roll', 'right.x'), bind('yaw', 'right.x', { invert: true }), bind('pitch', 'right.y')]);
    s.inControl = false;
    api.input('right.x', 0.5);
    assert.deepEqual(calls.inputs, []);
    s.inControl = true;
    api.input('right.x', 0.5);
    assert.deepEqual(calls.inputs, [['roll', 0.5], ['yaw', -0.5]]);
});

test('letting go of one stick while the other is held sends its neutrals; letting go of the last releases', () => {
    const { api, calls, operation } = rig();
    const left = element('left', 'stick_spring');
    const right = element('right', 'stick_spring');
    controlled(api, operation, [left, right], [bind('lift', 'left.y', { neutral: 0 }), bind('roll', 'right.x', { neutral: 0.1, min: 0, max: 1 })]);
    const leftPad = pad(api.renderElement(left));
    const rightPad = pad(api.renderElement(right));
    const at = { currentTarget: { getBoundingClientRect: () => ({ left: 0, top: 0, width: 100, height: 100 }), setPointerCapture() {} } };
    leftPad.attrs.onPointerdown({ ...at, pointerId: 1, clientX: 50, clientY: 0 });
    rightPad.attrs.onPointerdown({ ...at, pointerId: 2, clientX: 100, clientY: 50 });
    calls.inputs.length = 0;

    rightPad.attrs.onPointerup({ pointerId: 2 });
    assert.deepEqual(calls.inputs, [['roll', 0.1]]);
    assert.equal(calls.releases, 0, 'the left stick is still held');

    leftPad.attrs.onPointercancel({ pointerId: 1 });
    assert.equal(calls.releases, 1);
});

test('a springing pad lets go on a cancelled or lost pointer and on Space', () => {
    const { api, calls, operation } = rig();
    const right = element('right', 'stick_spring');
    controlled(api, operation, [right], [bind('roll', 'right.x')]);
    const p = pad(api.renderElement(right));
    p.attrs.onPointercancel({ pointerId: 1 });
    p.attrs.onLostpointercapture({ pointerId: 1 });
    p.attrs.onKeydown({ key: ' ', preventDefault() {} });
    assert.equal(calls.releases, 3);
});

test('a holding stick stays where it is left', () => {
    const { api, calls, operation } = rig();
    const gimbal = element('gimbal', 'stick_hold');
    const s = controlled(api, operation, [gimbal], [bind('pan', 'gimbal.x', { deadMan: false })]);
    const p = pad(api.renderElement(gimbal));
    const at = { currentTarget: { getBoundingClientRect: () => ({ left: 0, top: 0, width: 100, height: 100 }), setPointerCapture() {} } };
    p.attrs.onPointerdown({ ...at, pointerId: 1, clientX: 100, clientY: 50 });
    p.attrs.onPointerup({ pointerId: 1 });
    assert.equal(calls.releases, 0);
    assert.deepEqual(calls.inputs, [['pan', 1]]);
    assert.deepEqual(s.values.gimbal, { x: 1, y: 0 });
});

test('a button sends its maximum while held and its minimum when let go', () => {
    const { api, calls, operation } = rig();
    const fire = element('fire', 'button');
    controlled(api, operation, [fire], [bind('trigger', 'fire', { min: 0, max: 1 })]);
    const button = find(api.renderElement(fire), n => n.tag === 'button');
    button.attrs.onPointerdown({});
    button.attrs.onPointerleave({});
    button.attrs.onPointerup({});
    assert.deepEqual(calls.inputs, [['trigger', 1], ['trigger', 0]]);
    assert.equal(calls.releases, 0);
});

test('a stepper starts at its binding neutral and steps within the range', () => {
    const { api, calls, operation } = rig();
    const zoom = element('zoom', 'stepper');
    controlled(api, operation, [zoom], [bind('level', 'zoom', { min: 0, max: 2, neutral: 1, deadMan: false })]);
    assert.equal(api.step(zoom, 1), 2);
    assert.equal(api.step(zoom, 1), 2);
    assert.equal(api.step(zoom, -1), 1);
    assert.deepEqual(calls.inputs, [['level', 2], ['level', 2], ['level', 1]]);
});

test('a toggle switches on and off', () => {
    const { api, calls, operation } = rig();
    const light = element('light', 'toggle');
    controlled(api, operation, [light], [bind('lamp', 'light', { min: 0, max: 1, deadMan: false })]);
    find(api.renderElement(light), n => n.tag === 'button').attrs.onClick();
    find(api.renderElement(light), n => n.tag === 'button').attrs.onClick();
    assert.deepEqual(calls.inputs, [['lamp', 1], ['lamp', 0]]);
});

test('take and release are different elements, so a re-render never keeps the other click handler', () => {
    // morphdom keeps a node it can match and drops the new node's listeners;
    // a button that only changes its label would go on taking control after the first release.
    const { api } = rig();
    const s = api.state();
    s.loaded = true;
    s.elements = [element('right', 'stick_spring')];
    s.bindings = [bind('roll', 'right.x')];
    s.inControl = false;
    const take = find(api.renderMain(), n => n.attrs && /bowire-control-take/.test(n.attrs.className || ''));
    s.inControl = true;
    const release = find(api.renderMain(), n => n.attrs && /bowire-control-take/.test(n.attrs.className || ''));
    assert.ok(take.attrs.id && release.attrs.id && take.attrs.id !== release.attrs.id);
});

test('fields are keyed by the bindings they belong to', () => {
    // Loading other bindings must replace the fields, not keep handlers that edit the old objects.
    const { api } = rig();
    const s = api.state();
    s.loaded = true;
    s.designing = true;
    s.designTab = 'bindings';
    api.usePreset({ pluginId: 'p', id: 'a', elements: [element('right', 'stick_spring')], bindings: [bind('roll', 'right.x')] });
    const before = find(api.renderMain(), n => n.tag === 'input' && n.attrs['aria-label'] === 'roll min');
    api.usePreset({ pluginId: 'p', id: 'b', elements: [element('right', 'stick_spring')], bindings: [bind('roll', 'right.x')] });
    const after = find(api.renderMain(), n => n.tag === 'input' && n.attrs['aria-label'] === 'roll min');
    assert.ok(before.attrs.id && after.attrs.id && before.attrs.id !== after.attrs.id);
});

test('a vertical lever is a vertical slider, a horizontal one is not', () => {
    const { api } = rig();
    const up = find(api.renderElement(element('lift', 'lever', { orientation: 'vertical' })), n => n.tag === 'input');
    const side = find(api.renderElement(element('trim', 'lever', { orientation: 'horizontal' })), n => n.tag === 'input');
    assert.match(up.attrs.className, /bowire-control-vertical/);
    assert.doesNotMatch(side.attrs.className, /bowire-control-vertical/);
});

test('new sticks are left and right first; other elements are numbered by kind', () => {
    const { api } = rig();
    assert.equal(api.addElement('stick_spring'), 'left');
    assert.equal(api.addElement('stick_hold'), 'right');
    assert.equal(api.addElement('stick_spring'), 'stick1');
    assert.equal(api.addElement('lever'), 'lever1');
    assert.equal(api.state().elements[3].orientation, 'vertical');
});

test('removing an element removes the bindings that read it', () => {
    const { api } = rig();
    const s = api.state();
    s.elements = [element('left', 'stick_spring'), element('zoom', 'stepper')];
    s.bindings = [bind('lift', 'left.y'), bind('yaw', 'left.x'), bind('level', 'zoom')];
    api.removeElement('left');
    assert.deepEqual(s.elements.map(e => e.id), ['zoom']);
    assert.deepEqual(s.bindings.map(b => b.id), ['level']);
});

test('renaming an element carries its bindings along; a taken or invalid name is refused', () => {
    const { api } = rig();
    const s = api.state();
    s.elements = [element('left', 'stick_spring'), element('zoom', 'stepper')];
    s.bindings = [bind('lift', 'left.y'), bind('level', 'zoom')];
    assert.equal(api.renameElement('left', 'flight'), true);
    assert.equal(s.bindings[0].input, 'flight.y');
    assert.equal(s.elements[0].label, 'flight', 'a label that was the name follows it');
    assert.equal(api.renameElement('flight', 'zoom'), false);
    assert.equal(api.renameElement('flight', 'two words'), false);
    assert.equal(api.renameElement('flight', 'a.b'), false);
});

test('a new binding takes the defaults of the element it reads', () => {
    const { api } = rig();
    const s = api.state();
    s.elements = [element('left', 'stick_spring'), element('zoom', 'stepper'), element('fire', 'button')];
    api.addBinding('left.y');
    api.addBinding('zoom');
    api.addBinding('fire');
    const [stick, step, button] = s.bindings;
    assert.deepEqual([stick.input, stick.min, stick.max, stick.deadMan], ['left.y', -1, 1, true]);
    assert.ok(stick.deadZone > 0);
    assert.deepEqual([step.min, step.max, step.deadMan], [0, 10, false]);
    assert.deepEqual([button.min, button.max, button.deadMan], [0, 1, true]);
    s.elements.push(element('lift', 'lever', { centered: true, springs: true }));
    api.addBinding('lift');
    const lift = s.bindings[3];
    assert.deepEqual([lift.min, lift.max, lift.deadMan], [-1, 1, true]);
    assert.equal(new Set(s.bindings.map(b => b.id)).size, 4);
});

test('a preset brings its elements and its plugin is the protocol', () => {
    const { api } = rig();
    api.usePreset({ pluginId: 'onboardapi', id: 'drone', elements: [element('left', 'stick_spring')], bindings: [bind('lift', 'left.y')] });
    const s = api.state();
    assert.equal(s.protocol, 'onboardapi');
    assert.equal(s.presetId, 'onboardapi/drone');
    assert.deepEqual(s.elements.map(e => e.id), ['left']);
    assert.equal(s.bindings[0].id, 'lift');
});

const drone = { pluginId: 'onboardapi', id: 'drone', displayName: 'Drone', elements: [element('left', 'stick_spring')], bindings: [bind('lift', 'left.y')] };
const mode2 = { name: 'Mode 2', revision: 4, presetId: '', elements: [element('left', 'stick_spring'), element('right', 'stick_spring')], bindings: [bind('roll', 'right.x')] };

function workspace(def) {
    return (method, path) => {
        if (path === '/presets') return { presets: [drone] };
        if (path === '/cockpits' && method === 'GET') return { cockpits: [{ name: 'Gimbal', revision: 1 }, mode2] };
        if (path === '/default' && method === 'GET') return def;
        if (path === '/cockpits/Mode%202' && method === 'GET') return mode2;
        return undefined;
    };
}

// #1197 — an answer the test hands out when it chooses: `asked` settles once
// the request was made, `answer()` lets the response through.
function gate(body) {
    let open, asked;
    const askedP = new Promise((r) => { asked = r; });
    const answered = new Promise((r) => { open = r; });
    return { asked: askedP, answer: () => open(body), respond: () => { asked(); return answered; } };
}

function slow(def, path, held) {
    const routes = workspace(def);
    return (method, p) => (p === path && method === 'GET' ? held.respond() : routes(method, p));
}

test('a preset picked while the default cockpit loads stays open (#1197)', async () => {
    const held = gate(mode2);
    const { api } = rig(slow({ cockpit: 'Mode 2' }, '/cockpits/Mode%202', held));
    const loading = api.load();
    await held.asked;
    await api.pick('onboardapi/drone');
    held.answer();
    await loading;
    assert.equal(api.state().source, 'onboardapi/drone');
});

test('a pick made while the default is still being read stays open (#1197)', async () => {
    const held = gate({ cockpit: 'Mode 2' });
    const { api } = rig(slow({}, '/default', held));
    const loading = api.load();
    await held.asked;
    await api.pick('onboardapi/drone');
    held.answer();
    await loading;
    assert.equal(api.state().source, 'onboardapi/drone');
});

test('the later of two picks wins, even when the earlier answer arrives last (#1197)', async () => {
    const held = gate(mode2);
    const { api } = rig(slow({}, '/cockpits/Mode%202', held));
    await api.load();
    const first = api.pick('cockpit:Mode 2');
    await held.asked;
    await api.pick('onboardapi/drone');
    held.answer();
    await first;
    assert.equal(api.state().source, 'onboardapi/drone');
});

test('another panel stops the feeds of the one before and starts its derivations over (#1197)', async () => {
    const { api } = rig(workspace({}));
    await api.load();
    const s = api.state();
    let aborted = false;
    s.watch = { abort() { aborted = true; } };
    s.feedsKey = 'old';
    s.derived = { alt: { at: 1, value: 2 } };
    api.usePreset(drone);
    assert.ok(aborted, 'the old watch is stopped');
    assert.equal(s.watch, null);
    assert.deepEqual(s.derived, {});
});

const writes = (calls) => calls.fetches.filter(f => f.init && f.init.method)
    .map(f => f.init.method + ' ' + f.url.split('?')[0].replace('/bowire/api/v1/control', ''));

test('the choices are the saved cockpits, the plugin presets, and empty', async () => {
    const { api } = rig(workspace({}));
    await api.load();
    assert.deepEqual(api.choices().map(c => c.value), ['', 'cockpit:Gimbal', 'cockpit:Mode 2', 'onboardapi/drone', '__empty']);
});

test('opening the rail opens the default cockpit', async () => {
    const { api } = rig(workspace({ cockpit: 'Mode 2' }));
    await api.load();
    const s = api.state();
    assert.deepEqual([s.source, s.cockpit, s.name, s.revision], ['cockpit:Mode 2', 'Mode 2', 'Mode 2', 4]);
    assert.deepEqual(s.elements.map(e => e.id), ['left', 'right']);
});

test('opening the rail opens the default preset', async () => {
    const { api } = rig(workspace({ preset: 'onboardapi/drone' }));
    await api.load();
    const s = api.state();
    assert.deepEqual([s.source, s.cockpit], ['onboardapi/drone', '']);
    assert.equal(s.elements[0].id, 'left');
});

test('with no default, the rail opens with nothing picked', async () => {
    const { api } = rig(workspace({}));
    await api.load();
    const s = api.state();
    assert.deepEqual([s.source, s.bindings, s.elements], ['', [], []]);
});

test('picking a cockpit reads it; picking a preset or empty forgets which cockpit was open', async () => {
    const { api, calls } = rig(workspace({}));
    await api.load();
    const s = api.state();
    await api.pick('cockpit:Mode 2');
    assert.ok(calls.fetches.some(f => f.url.startsWith('/bowire/api/v1/control/cockpits/Mode%202')));
    assert.deepEqual([s.cockpit, s.revision], ['Mode 2', 4]);
    await api.pick('onboardapi/drone');
    assert.deepEqual([s.source, s.cockpit, s.revision], ['onboardapi/drone', '', 0]);
    await api.pick('__empty');
    assert.deepEqual([s.source, s.bindings, s.elements], ['__empty', [], []]);
});

test('saving under the open name sends the revision it was loaded at', async () => {
    const { api, calls } = rig(workspace({ cockpit: 'Mode 2' }));
    await api.load();
    await api.save();
    const put = calls.fetches.find(f => f.init && f.init.method === 'PUT');
    assert.equal(put.url, '/bowire/api/v1/control/cockpits/Mode%202');
    const body = JSON.parse(put.init.body);
    assert.equal(body.workspaceId, 'ws-1');
    assert.equal(body.expectedRevision, 4);
    assert.equal(body.cockpit.name, 'Mode 2');
    assert.equal(body.cockpit.elements[1].id, 'right');
    assert.equal(body.cockpit.bindings[0].id, 'roll');
    assert.equal(api.state().revision, 8);
});

test('saving under another name is a copy: a new cockpit, the old one stays', async () => {
    const { api, calls } = rig(workspace({ cockpit: 'Mode 2' }));
    await api.load();
    const s = api.state();
    s.name = 'Mode 2 slow';
    await api.save();
    assert.deepEqual(writes(calls), ['PUT /cockpits/Mode%202%20slow']);
    assert.equal(JSON.parse(calls.fetches.at(-1).init.body).expectedRevision, 0);
    assert.deepEqual([s.cockpit, s.source], ['Mode 2 slow', 'cockpit:Mode 2 slow']);
    assert.deepEqual(s.cockpits.map(c => c.name), ['Gimbal', 'Mode 2', 'Mode 2 slow']);
});

test('renaming the default saves the new name, deletes the old and keeps it the default', async () => {
    const { api, calls } = rig(workspace({ cockpit: 'Mode 2' }));
    await api.load();
    const s = api.state();
    s.name = 'Drone';
    await api.rename();
    assert.deepEqual(writes(calls), ['PUT /cockpits/Drone', 'DELETE /cockpits/Mode%202', 'PUT /default']);
    assert.ok(calls.fetches.find(f => f.init && f.init.method === 'DELETE').url.includes('expectedRevision=4'));
    assert.deepEqual(JSON.parse(calls.fetches.at(-1).init.body).default, { cockpit: 'Drone' });
    assert.deepEqual(s.cockpits.map(c => c.name), ['Drone', 'Gimbal']);
    assert.deepEqual(s.defaultChoice, { cockpit: 'Drone' });
});

test('deleting the open cockpit leaves an empty panel and no default when it was one', async () => {
    const { api, calls } = rig(workspace({ cockpit: 'Mode 2' }));
    await api.load();
    const s = api.state();
    await api.remove();
    const del = calls.fetches.find(f => f.init && f.init.method === 'DELETE');
    assert.equal(del.url, '/bowire/api/v1/control/cockpits/Mode%202?workspaceId=ws-1&expectedRevision=4');
    assert.deepEqual([s.source, s.cockpit, s.elements, s.defaultChoice], ['__empty', '', [], {}]);
    assert.deepEqual(s.cockpits.map(c => c.name), ['Gimbal']);
});

test('setting the default names what is open; unsetting clears it', async () => {
    const { api, calls } = rig(workspace({}));
    await api.load();
    const put = () => JSON.parse(calls.fetches.filter(f => f.init && f.init.method === 'PUT').at(-1).init.body);
    await api.pick('onboardapi/drone');
    await api.setDefault(true);
    assert.deepEqual(put().default, { preset: 'onboardapi/drone' });
    assert.deepEqual(api.state().defaultChoice, { preset: 'onboardapi/drone' });
    await api.pick('cockpit:Mode 2');
    await api.setDefault(true);
    assert.deepEqual(put().default, { cockpit: 'Mode 2' });
    await api.setDefault(false);
    assert.deepEqual(put().default, {});
    assert.deepEqual(api.state().defaultChoice, {});
});

test('a springing lever goes back to rest when let go; a holding one stays', () => {
    const { api, calls, operation } = rig();
    const lift = element('lift', 'lever', { centered: true, springs: true, orientation: 'vertical' });
    const trim = element('trim', 'lever');
    const s = controlled(api, operation, [lift, trim], [bind('up', 'lift'), bind('t', 'trim', { min: 0, max: 1, deadMan: false })]);
    api.moveLever(lift, 0.5);
    api.moveLever(trim, 0.4);
    api.letGo(trim);
    assert.equal(calls.releases, 0, 'a holding lever is not let go');
    assert.equal(s.values.trim, 0.4);
    api.letGo(lift);
    assert.equal(calls.releases, 1);
    assert.equal(s.values.lift, 0);
    const slider = find(api.renderElement(lift), n => n.tag === 'input');
    assert.equal(slider.attrs.min, '-1', 'a centred lever runs from -1');
    assert.equal(find(api.renderElement(trim), n => n.tag === 'input').attrs.min, '0');
});

test('the add-binding button drawn before any element existed still adds one later', () => {
    // morphdom keeps the first button and the click handler it was drawn with.
    const { api } = rig();
    const s = api.state();
    s.loaded = true;
    s.designing = true;
    s.designTab = 'bindings';
    const first = find(api.renderMain(), n => n.attrs && n.attrs.id === 'bowire-control-add-binding');
    s.elements = [element('left', 'stick_spring')];
    first.attrs.onClick();
    assert.deepEqual(s.bindings.map(b => b.input), ['left.x']);
});

// #1202 — someone who flies a cockpit does not care how it is built:
// operating shows the deck and taking control; designing puts the configuration in
// a side panel with one tab at a time.
const byId = (id) => (n) => n.attrs && n.attrs.id === id;

function opened(api) {
    const s = api.state();
    s.loaded = true;
    s.cockpit = 'Mine';
    s.name = 'Mine';
    s.elements = [element('left', 'stick_spring')];
    s.bindings = [bind('roll', 'left.x')];
    return s;
}

test('outside designing, taking control is offered and no configuration (#1202, #1209)', () => {
    const { api } = rig();
    const s = opened(api);

    let main = api.renderMain();
    assert.ok(find(main, byId('bowire-control-take')));
    assert.ok(find(main, byId('bowire-control-design')));
    s.mode = 'watch';
    main = api.renderMain();
    assert.ok(find(main, n => n.attrs && /bowire-control-deck/.test(n.attrs.className || '')));
    for (const id of ['bowire-control-add-element', 'bowire-control-add-binding', 'bowire-control-save', 'bowire-control-delete', 'bowire-control-default'])
        assert.equal(find(main, byId(id)), null, id + ' is not shown while operating');
});

test('designing shows the configuration beside the deck, one tab at a time (#1202)', () => {
    const { api } = rig();
    const s = opened(api);

    find(api.renderMain(), byId('bowire-control-design')).attrs.onClick();
    let main = api.renderMain();

    assert.equal(s.designing, true);
    const panel = find(main, n => n.attrs && /bowire-control-design-panel/.test(n.attrs.className || ''));
    assert.ok(panel, 'a side panel');
    const tabs = [];
    find(panel, n => { if (n.attrs && n.attrs.role === 'tab') tabs.push(n); return false; });
    assert.deepEqual(tabs.map(t => t.attrs.id), ['bowire-control-tab-elements', 'bowire-control-tab-bindings', 'bowire-control-tab-feeds', 'bowire-control-tab-gamepad', 'bowire-control-tab-route', 'bowire-control-tab-check']);
    assert.equal(tabs[0].attrs['aria-selected'], 'true');
    assert.ok(find(panel, byId('bowire-control-add-element')));
    assert.equal(find(panel, byId('bowire-control-add-binding')), null);
    assert.ok(find(panel, byId('bowire-control-save')), 'saving lives in the panel');
    assert.ok(find(main, n => n.attrs && /bowire-control-deck/.test(n.attrs.className || '')), 'the deck stays');

    tabs[1].attrs.onClick();
    main = api.renderMain();
    assert.ok(find(main, byId('bowire-control-add-binding')));
    assert.equal(find(main, byId('bowire-control-add-element')), null);

    find(main, byId('bowire-control-design')).attrs.onClick();
    assert.equal(s.designing, false);
    assert.equal(find(api.renderMain(), byId('bowire-control-add-binding')), null);
});

test('taking control is not offered while designing, and designing not while in control (#1202)', () => {
    const { api } = rig();
    const s = opened(api);

    s.designing = true;
    assert.equal(find(api.renderMain(), byId('bowire-control-take')).attrs.disabled, 'disabled');

    s.designing = false;
    s.inControl = true;
    s.operation = {};
    assert.equal(find(api.renderMain(), byId('bowire-control-design')), null, 'in control, designing is not even shown (#1209)');
});

// #1203 — controls that belong together sit together: a group is a framed
// section titled by its name; inside, placed rows come first, then the rest.
const deckOf = (api) => {
    api.state().mode = 'watch'; // #1209: the deck is drawn from watch on
    return find(api.renderMain(), n => n.attrs && /bowire-control-deck/.test(n.attrs.className || ''));
};
const children = (n) => (n.children || []).flat(Infinity).filter(c => c && typeof c === 'object');
const idsIn = (node) => {
    const out = [];
    find(node, n => { if (n.attrs && n.attrs['data-element']) out.push(n.attrs['data-element']); return false; });
    return out;
};

test('a group is a framed section titled by its name, in the order groups first appear (#1203)', () => {
    const { api } = rig();
    const s = api.state();
    s.loaded = true;
    s.elements = [element('a', 'button', { group: 'Flight' }), element('b', 'button'), element('c', 'button', { group: 'Gimbal' }), element('d', 'button', { group: 'Flight' })];

    const sections = children(deckOf(api));

    assert.deepEqual(sections.map(idsIn), [['a', 'd'], ['b'], ['c']]);
    assert.deepEqual(sections.map(n => n.tag), ['fieldset', 'div', 'fieldset']);
    const legend = (n) => children(n).find(c => c.tag === 'legend');
    assert.equal(legend(sections[0]).children.flat().join(''), 'Flight');
    assert.equal(legend(sections[1]), undefined, 'elements without a group are not framed');
});

test('in a group, placed rows come first by row and column, then the rest in list order (#1203)', () => {
    const { api } = rig();
    const s = api.state();
    s.loaded = true;
    s.elements = [element('e1', 'button', { row: 2, column: 1 }), element('e2', 'button', { row: 1, column: 2 }), element('e3', 'button', { row: 1, column: 1 }),
        element('e4', 'button'), element('e5', 'button', { row: 1 }), element('e6', 'button')];

    const rows = children(children(deckOf(api))[0]).filter(n => /bowire-control-row/.test(n.attrs.className || ''));

    assert.deepEqual(rows.map(idsIn), [['e3', 'e2', 'e5'], ['e1'], ['e4', 'e6']]);
});

test('the elements table edits the group, the row and the column (#1203)', () => {
    const { api } = rig();
    const s = api.state();
    s.loaded = true;
    s.designing = true;
    s.elements = [element('x', 'button')];
    const field = (label) => find(api.renderMain(), n => n.tag === 'input' && n.attrs['aria-label'] === label);

    field('x group').attrs.onChange({ target: { value: ' Gimbal ' } });
    field('x row').attrs.onChange({ target: { value: '2' } });
    field('x column').attrs.onChange({ target: { value: '3' } });
    assert.deepEqual([s.elements[0].group, s.elements[0].row, s.elements[0].column], ['Gimbal', 2, 3]);

    field('x row').attrs.onChange({ target: { value: '' } });
    field('x column').attrs.onChange({ target: { value: '-4' } });
    assert.deepEqual([s.elements[0].row, s.elements[0].column], [0, 0], 'empty or below 1 is list order');
});

// #1204 — in design mode an element is moved by dragging it onto another
// one, the end of a row, or a group, or with the arrow keys; where it lands
// is written to its group, row and column, as if edited in the table.
const placeOf = (s) => Object.fromEntries(s.elements.map(e => [e.id, [e.group || '', e.row, e.column]]));

function arranged(api) {
    const s = api.state();
    s.loaded = true;
    s.designing = true;
    s.elements = [element('a', 'button', { group: 'Flight', row: 1, column: 1 }), element('b', 'button', { group: 'Flight', row: 1, column: 2 }),
        element('c', 'button', { group: 'Gimbal', row: 1, column: 1 }), element('d', 'button', { group: 'Gimbal' })];
    return s;
}

test('dropped onto another element, an element takes its group and row and sits before it (#1204)', () => {
    const { api } = rig();
    const s = arranged(api);

    api.moveElement('a', { group: 'Gimbal', row: 1, before: 'c' });

    assert.deepEqual(placeOf(s), { a: ['Gimbal', 1, 1], b: ['Flight', 1, 1], c: ['Gimbal', 1, 2], d: ['Gimbal', 2, 1] });
});

test('dropped at the end of a row it joins that row; dropped on a group it starts a row of its own (#1204)', () => {
    const { api } = rig();
    const s = arranged(api);

    api.moveElement('d', { group: 'Flight', row: 1 });
    assert.deepEqual(placeOf(s).d, ['Flight', 1, 3]);

    api.moveElement('b', { group: 'Gimbal' });
    assert.deepEqual(placeOf(s), { a: ['Flight', 1, 1], b: ['Gimbal', 2, 1], c: ['Gimbal', 1, 1], d: ['Flight', 1, 2] });
});

test('designing, each element has a handle that drags it and moves it with the arrow keys; operating, none (#1204)', () => {
    const { api } = rig();
    const s = arranged(api);
    const handle = (id) => find(api.renderMain(), n => n.attrs && /bowire-control-design-handle/.test(n.attrs.className || '') && n.attrs['data-element'] === id);
    const key = (id, k) => handle(id).attrs.onKeyDown({ key: k, preventDefault() {}, currentTarget: { getAttribute: (a) => handle(id).attrs[a] } });

    const set = {};
    handle('b').attrs.onDragStart({ currentTarget: { getAttribute: (a) => handle('b').attrs[a] }, dataTransfer: { setData: (t, v) => { set[t] = v; } } });
    assert.equal(set['text/plain'], 'b');
    assert.equal(handle('b').attrs.draggable, 'true');

    key('b', 'ArrowLeft');
    assert.deepEqual([placeOf(s).a, placeOf(s).b], [['Flight', 1, 2], ['Flight', 1, 1]]);
    key('b', 'ArrowDown');
    assert.deepEqual(placeOf(s).b, ['Flight', 2, 1], 'below the last row is a new row');
    key('c', 'ArrowDown');
    assert.deepEqual(placeOf(s).c, ['Gimbal', 1, 2], 'onto the end of the next row; the row it leaves empty is gone');

    s.designing = false;
    assert.equal(handle('a'), null);
});

// #1206 — the grip sits in a corner, so an element stays usable while
// designing (a map takes waypoints); the whole element takes a drop.
test('designing, the whole element takes a drop, not only its grip (#1206)', () => {
    const { api } = rig();
    const s = arranged(api);
    const place = find(api.renderMain(), n => n.attrs && /bowire-control-place/.test(n.attrs.className || '') && n.attrs['data-element'] === 'c');
    const grip = find(place, n => n.attrs && /bowire-control-design-handle/.test(n.attrs.className || ''));

    assert.equal(grip.attrs.onDrop, undefined, 'the grip only drags');
    place.attrs.onDrop({ preventDefault() {}, stopPropagation() {}, dataTransfer: { getData: () => 'a' }, currentTarget: { getAttribute: (k) => place.attrs[k] } });

    assert.deepEqual(placeOf(s).a, ['Gimbal', 1, 1]);
    assert.deepEqual(placeOf(s).c, ['Gimbal', 1, 2]);
});

// A rig whose operations are separate objects that keep their handlers, as the real client does.
function operations(doc, extra) {
    const opened = [];
    const api = load({
        el: (tag, attrs, ...children) => ({ tag, attrs: attrs || {}, children }),
        render: () => {},
        fetch: (extra && extra.fetch) || (async () => ({ ok: true, status: 200, json: async () => ({}) })),
        config: { prefix: '/bowire' },
        bowireOpenOperate: (url, bindings, handlers) => {
            // The server answers take at once unless a test answers it itself (#1215).
            const d = { handlers, closed: false, inputs: [], commands: [], takes: 0, takeOptions: [],
                take(o) { d.takes++; d.takeOptions.push(o || {}); if (!(extra && extra.answerTake === false) && d.handlers.onTaken) d.handlers.onTaken(); }, close() { d.closed = true; }, input(id, v) { d.inputs.push([id, v]); }, release() {},
                fly(m) { d.commands.push(['fly', m]); }, pause() { d.commands.push(['pause']); }, resume() { d.commands.push(['resume']); }, abort(m) { d.commands.push(m ? ['abort', m] : ['abort']); } };
            opened.push(d);
            return d;
        },
        workspaceParam: () => '?workspaceId=ws-1',
        document: Object.assign({ getElementById: () => null }, doc || {}),
        window: { __bowireRailRenderers: {} },
        serverUrls: ['http://twin'],
        sessionStorage: (extra && extra.sessionStorage) || undefined,
        navigator: (extra && extra.navigator) || undefined,
        bowireCanAdminister: extra && extra.admin !== undefined ? () => extra.admin : undefined,
    });
    const s = api.state();
    s.serverUrl = 'http://twin';
    s.elements = [element('left', 'stick_spring'), element('thr', 'lever'), element('hold', 'stick_hold')];
    s.bindings = [bind('roll', 'left.x'), bind('thr', 'thr', { min: 0, max: 1, neutral: 0 }), bind('pan', 'hold.x', { neutral: 0.5 })];
    return { api, s, opened };
}

// #1214: the deck shows its controls at neutral, but no value goes out until
// one moves: a device could read neutral as the operator taking over its mission.
test('taking control sends no input until a control moves (#1214)', () => {
    const { api, opened } = operations();
    api.take();
    opened[0].handlers.onOpened({});
    api.renderMain();

    assert.deepEqual(opened[0].inputs, []);
});

test('an operation that was let go cannot touch the one opened after it', () => {
    const { api, s, opened } = operations();
    api.take();
    opened[0].handlers.onOpened({});
    api.release();
    assert.equal(opened[0].closed, true);
    assert.equal(s.operation, null, 'releasing control forgets the operation at once');
    api.take();
    opened[1].handlers.onOpened({});
    assert.equal(s.inControl, true);
    opened[0].handlers.onNeutralised('close');
    opened[0].handlers.onDone();
    assert.equal(s.operation, opened[1]);
    assert.equal(s.inControl, true);
});

test('after a neutral the panel shows what the target got: dead-man elements at their neutral', () => {
    const { api, s, opened } = operations();
    api.take();
    opened[0].handlers.onOpened({});
    s.values.thr = 0.7;
    s.values.hold = { x: -0.4, y: 0 };
    opened[0].handlers.onNeutralised('dead_man');
    assert.equal(s.inControl, false);
    assert.equal(s.values.thr, 0);
    assert.deepEqual(s.values.hold, { x: 0.5, y: 0 }, 'a stick shows the neutral of its bindings');
});


// #1207 — flying a route: the operation gets the element's route, its guidance
// and where the position comes from; its progress is kept per element.
const routeMap = (extra) => element('map', 'kuestenlogik.map', Object.assign({
    waypoints: [{ latitude: 47.05, longitude: 8.31 }, { latitude: 47.06, longitude: 8.32, altitude: 150 }],
    guidance: { forward: { input: 'left.y' }, yaw: { input: 'right.x' }, fullSpeedMps: 32, fullYawDegPerS: 90,
        speedLimitMps: 12, arrivalToleranceM: 4, slowdownM: 25, yawFullAtDeg: 45 },
}, extra || {}));
const positionFeed = (id, on, value, path, extra) => Object.assign({ id, element: on, value, service: 'Frame', method: 'Positions',
    request: '{}', valuePath: path, derive: '' }, extra || {});
const flyable = (s) => {
    s.feeds = [positionFeed('lat', 'map', 'latitude', 'Lat'), positionFeed('lon', 'map', 'longitude', 'Lon'),
        positionFeed('course', 'map', 'heading', 'Lat', { derive: 'course' }), positionFeed('alt', 'altimeter', 'altitude', 'Alt')];
    return s;
};

test('flying sends the route, its guidance and the position feeds, the altitude from the altimeter on the same call (#1207)', () => {
    const { api } = rig();
    const flown = [];
    const s = flyable(controlled(api, { fly: (m) => flown.push(m) },
        [element('left', 'stick_spring'), element('right', 'stick_spring'), routeMap(), element('altimeter', 'kuestenlogik.altitude')],
        [bind('fwd', 'left.y'), bind('yaw', 'right.x')]));

    assert.equal(api.routeProblem(s.elements[2]), '');
    api.fly('map');

    const fly = flown[0];
    assert.equal(fly.element, 'map');
    assert.deepEqual(fly.waypoints, [{ latitude: 47.05, longitude: 8.31 }, { latitude: 47.06, longitude: 8.32, altitude: 150 }]);
    assert.equal(fly.guidance.forward.input, 'left.y');
    assert.deepEqual([fly.latitude.valuePath, fly.longitude.valuePath, fly.altitude.valuePath], ['Lat', 'Lon', 'Alt']);
});

test('a route that cannot be flown says why (#1207)', () => {
    const { api } = rig();
    const s = flyable(controlled(api, { fly() {} }, [element('left', 'stick_spring'), routeMap()], [bind('fwd', 'left.y')]));
    const map = s.elements[1];

    s.inControl = false;
    assert.equal(api.routeProblem(map), t('control.route.takeFirst'));
    s.inControl = true;
    s.feeds = [];
    assert.equal(api.routeProblem(map), t('control.route.noPosition'));
    delete map.guidance;
    assert.equal(api.routeProblem(map), t('control.route.noGuidance'));
    map.waypoints = [];
    assert.equal(api.routeProblem(map), t('control.route.noWaypoints'));
});

test("an instrument learns its route's progress from the operation, and pauses, resumes and aborts through it (#1207)", () => {
    const { api, s, opened } = operations();
    s.elements.push(routeMap());
    flyable(s);
    api.take();
    opened[0].handlers.onOpened({});

    opened[0].handlers.onRoute({ element: 'map', state: 'flying', active: 1, distanceM: 35.4 });
    const route = api.instrumentContext(s.elements[3], { values: [] }).route;
    assert.deepEqual([route.state, route.active, route.distanceM], ['flying', 1, 35.4]);

    route.pause();
    route.resume();
    route.abort();
    route.fly();
    assert.deepEqual(opened[0].commands.map((c) => c[0]), ['pause', 'resume', 'abort', 'fly']);
});

test("designing, the route tab sets an element's guidance field by field (#1207)", () => {
    const { api } = rig();
    const s = api.state();
    s.elements = [element('left', 'stick_spring'), element('right', 'stick_spring'), routeMap({ guidance: undefined })];
    s.designing = true;
    s.designTab = 'route';
    const at = (attrs) => ({ getAttribute: (k) => attrs[k] });

    const tree = api.renderMain();
    const enable = find(tree, n => n.attrs && n.attrs.id === 'bowire-control-guide-map');
    enable.attrs.onChange({ target: { checked: true }, currentTarget: at(enable.attrs) });
    assert.ok(s.elements[2].guidance, 'checking it gives the element guidance');

    const again = api.renderMain();
    const forward = find(again, n => n.attrs && n.attrs.id === 'bowire-control-guide-map-forward');
    assert.ok(find(forward, n => n.attrs && n.attrs.value === 'left.y'), 'a stick axis is a choice');
    forward.attrs.onChange({ target: { value: 'left.y' }, currentTarget: at(forward.attrs) });
    const invert = find(again, n => n.attrs && n.attrs.id === 'bowire-control-guide-map-forward-invert');
    invert.attrs.onChange({ target: { checked: true }, currentTarget: at(invert.attrs) });
    const limit = find(again, n => n.attrs && n.attrs.id === 'bowire-control-guide-map-speedLimitMps');
    limit.attrs.onChange({ target: { value: '10' }, currentTarget: at(limit.attrs) });

    assert.deepEqual(s.elements[2].guidance.forward, { input: 'left.y', invert: true });
    assert.equal(s.elements[2].guidance.speedLimitMps, 10);
});

// #1208 — a route the target flies itself goes with its mission; it needs
// neither guidance nor position feeds, and the route tab says so.
test('a route flown as a mission goes with its mission, without guidance or position feeds (#1208)', () => {
    const { api } = rig();
    const flown = [];
    const mission = { store: { service: 'Mission', method: 'Store', template: '{"Points":[]}' }, waypointsPath: 'Points' };
    const s = controlled(api, { fly: (m) => flown.push(m) }, [routeMap({ guidance: undefined, mission })], []);
    s.feeds = [];

    assert.equal(api.routeProblem(s.elements[0]), '');
    assert.equal(api.instrumentContext(s.elements[0], { values: [] }).route.mission, true);
    api.fly('map');

    assert.deepEqual(flown[0].mission, mission);
    assert.equal(flown[0].guidance, undefined);
    assert.equal(flown[0].latitude, undefined);

    s.inControl = false; // designing happens released, in prepare
    s.operation = null;
    s.designing = true;
    s.designTab = 'route';
    const tree = api.renderMain();
    assert.ok(find(tree, n => n.attrs && n.attrs.className === 'bowire-control-guide-mission'), 'the tab says the target flies it');
    assert.equal(find(tree, n => n.attrs && n.attrs.id === 'bowire-control-guide-map'), null, 'and offers no guidance for it');
});

// #1209 — the rail in three states: prepare (picking and checking, no deck),
// watch (the deck, nothing sent) and operate (inControl: the deck, a slim bar
// with release). Every way out of operate lands in watch with the reason.
const deckIn = (main) => find(main, n => n.attrs && /bowire-control-deck/.test(n.attrs.className || ''));
const barIn = (main) => find(main, n => n.attrs && /bowire-control-statebar/.test(n.attrs.className || ''));
const textOf = (node) => JSON.stringify(node);

test('the rail opens in prepare: the cockpit, design, watch and take control, no deck (#1209)', () => {
    const { api } = rig();
    const s = opened(api);

    const main = api.renderMain();

    assert.equal(s.mode, 'prepare');
    for (const id of ['bowire-control-design', 'bowire-control-watch', 'bowire-control-take'])
        assert.ok(find(main, byId(id)), id);
    assert.ok(find(main, n => n.attrs && /bowire-control-preset/.test(n.attrs.className || '')), 'the cockpit picker');
    assert.equal(deckIn(main), null, 'no deck while preparing');
    assert.ok(find(main, n => n.attrs && /bowire-control-checklist/.test(n.attrs.className || '')), 'a checklist');
});

test('watch shows the deck under a slim bar with take control and back, and nothing to pick or design (#1209)', () => {
    const { api } = rig();
    const s = opened(api);

    find(api.renderMain(), byId('bowire-control-watch')).attrs.onClick();
    const main = api.renderMain();

    assert.equal(s.mode, 'watch');
    assert.ok(deckIn(main));
    const bar = barIn(main);
    assert.ok(bar, 'a slim bar');
    assert.equal(bar.attrs.role, 'status');
    assert.equal(bar.attrs['aria-live'], 'polite');
    assert.match(textOf(bar), new RegExp(t('control.state.watching')));
    assert.ok(find(bar, byId('bowire-control-take')));
    for (const id of ['bowire-control-design'])
        assert.equal(find(main, byId(id)), null, id + ' is not shown while watching');
    assert.equal(find(main, n => n.attrs && /bowire-control-preset/.test(n.attrs.className || '')), null);

    find(bar, byId('bowire-control-back')).attrs.onClick();
    assert.equal(s.mode, 'prepare');
});

test('operating shows the deck under a bar with release only: no back, no picking, no designing (#1209)', () => {
    const { api, s, opened: drv } = operations();
    s.loaded = true;
    api.take();
    drv[0].handlers.onOpened({});

    const main = api.renderMain();

    assert.ok(deckIn(main));
    const bar = barIn(main);
    assert.match(textOf(bar), new RegExp(t('control.state.inControl')));
    assert.ok(find(bar, byId('bowire-control-release')));
    for (const id of ['bowire-control-back', 'bowire-control-design', 'bowire-control-watch', 'bowire-control-take'])
        assert.equal(find(main, byId(id)), null, id + ' is not shown while in control');
});

test('releasing control, a dead man or a lost operation land in watch with the reason, never in prepare (#1209)', () => {
    const { api, s, opened: drv } = operations();
    s.loaded = true;

    api.take();
    drv[0].handlers.onOpened({});
    api.release();
    assert.equal(s.mode, 'watch');

    api.take();
    drv[1].handlers.onOpened({});
    drv[1].handlers.onNeutralised('dead_man');
    assert.equal(s.mode, 'watch');
    assert.match(textOf(barIn(api.renderMain())), new RegExp(t('control.neutralised.deadMan')));

    api.take();
    drv[1].handlers.onOpened({});
    drv[1].handlers.onLost();
    assert.equal(s.mode, 'watch');
    assert.match(textOf(barIn(api.renderMain())), new RegExp(t('control.lost')));
});

test('taking control puts every stick and lever at its neutral, latching ones too; steppers and toggles keep their state (#1209)', () => {
    const { api, s, opened: drv } = operations();
    s.elements.push(element('zoom', 'stepper'), element('light', 'toggle'));
    s.bindings.push(bind('pan2', 'hold.y', { neutral: -0.5, deadMan: false }), bind('zoom', 'zoom', { min: 0, max: 7, deadMan: false }),
        bind('light', 'light', { min: 0, max: 1, deadMan: false }));
    s.values = { left: { x: 0.4, y: 0.2 }, thr: 0.7, hold: { x: -0.4, y: 0.9 }, zoom: 3, light: true };

    api.take();
    drv[0].handlers.onOpened({});

    assert.deepEqual(s.values.left, { x: 0, y: 0 });
    assert.equal(s.values.thr, 0);
    assert.deepEqual(s.values.hold, { x: 0.5, y: -0.5 }, 'a latching stick at the neutral of its bindings');
    assert.equal(s.values.zoom, 3, 'a stepper mirrors the target and keeps its state');
    assert.equal(s.values.light, true);
});

test('Esc releases control wherever the focus is; released, it does nothing (#1209)', () => {
    const listeners = {};
    const { api, s, opened: drv } = operations({ addEventListener: (type, fn) => { (listeners[type] = listeners[type] || []).push(fn); } });
    s.loaded = true;
    api.renderMain();
    const key = (k) => { const ev = { key: k, prevented: false, preventDefault() { ev.prevented = true; } }; (listeners.keydown || []).forEach((fn) => fn(ev)); return ev; };

    assert.equal(key('Escape').prevented, false, 'released: Esc is left to the page');
    api.take();
    drv[0].handlers.onOpened({});
    api.renderMain();
    const ev = key('Escape');

    assert.equal(s.inControl, false);
    assert.equal(drv[0].closed, true);
    assert.equal(ev.prevented, true);
    assert.equal(s.mode, 'watch');
    assert.equal((listeners.keydown || []).length, 1, 'one listener, however often the rail is drawn');
});

test('in control the panel holds Esc, so focus mode waits; released, it lets go of the key (#1212)', () => {
    const listeners = {};
    const { api, s, opened: drv } = operations({ addEventListener: (type, fn) => { (listeners[type] = listeners[type] || []).push(fn); } });
    s.loaded = true;
    api.renderMain();
    assert.equal(api.holdsEscape(), false, 'watching: Esc is free for focus mode');
    api.take();
    assert.equal(api.holdsEscape(), true, 'taking: the panel holds Esc already');
    drv[0].handlers.onOpened({});
    assert.equal(api.holdsEscape(), true, 'in control');
    const ev = { key: 'Escape', preventDefault() {} };
    (listeners.keydown || []).forEach((fn) => fn(ev));
    assert.equal(s.inControl, false, 'the first Esc disarms');
    assert.equal(api.holdsEscape(), false, 'the second Esc is focus mode\'s');
});

test('a reload of a page that watched a cockpit opens that cockpit in watch, never in control (#1209)', async () => {
    const store = { 'bowire.control.watching': 'cockpit:Drone' };
    const sessionStorage = { getItem: (k) => store[k] ?? null, setItem: (k, v) => { store[k] = String(v); }, removeItem: (k) => { delete store[k]; } };
    const { api } = rig(async (method, path) => {
        if (path === '/presets') return { presets: [] };
        if (path === '/cockpits') return { cockpits: [{ name: 'Drone', revision: 2 }, { name: 'Other', revision: 1 }] };
        if (path === '/default') return { cockpit: 'Other' };
        if (path.startsWith('/cockpits/')) return { name: decodeURIComponent(path.slice(10)), revision: 2, elements: [], bindings: [bind('roll', 'left.x')] };
        return undefined;
    }, { sessionStorage });

    await api.load();
    const s = api.state();

    assert.equal(s.cockpit, 'Drone');
    assert.equal(s.mode, 'watch');
    assert.equal(s.inControl, false);

    find(barIn(api.renderMain()), byId('bowire-control-back')).attrs.onClick();
    assert.equal(store['bowire.control.watching'], undefined, 'back in prepare, a reload opens prepare');
});

test('prepare says what is ready, and why taking control is not (#1209)', () => {
    const { api } = rig();
    const s = opened(api);
    s.feeds = [{ id: 'alt', element: 'left', value: 'altitude', service: 'S', method: 'M', request: '{}', valuePath: 'A' },
        { id: 'lat', element: 'left', value: 'latitude', service: 'S', method: 'M', request: '{}', valuePath: 'L' }];
    api.renderMain(); // the feeds start, and start with no readings
    s.readings = { left: { values: { altitude: 120 } } };

    let list = find(api.renderMain(), n => n.attrs && /bowire-control-checklist/.test(n.attrs.className || ''));
    assert.match(textOf(list), new RegExp(t('control.check.feeds', { n: 1, m: 2 })));
    assert.match(textOf(list), new RegExp(t('control.check.noPosition')));

    s.bindings = [];
    const main = api.renderMain();
    assert.equal(find(main, byId('bowire-control-take')).attrs.disabled, 'disabled');
    assert.match(textOf(find(main, n => n.attrs && /bowire-control-checklist/.test(n.attrs.className || ''))), new RegExp(t('control.check.noBindings')));
});

test('operating keeps the screen awake, and lets go of it when control is released (#1209)', async () => {
    const locks = [];
    const navigator = { wakeLock: { request: async (type) => { const l = { type, released: false, release: async () => { l.released = true; } }; locks.push(l); return l; } } };
    const { api, s, opened: drv } = operations({}, { navigator });

    api.take();
    drv[0].handlers.onOpened({});
    await Promise.resolve();
    await Promise.resolve();

    assert.equal(locks.length, 1);
    assert.equal(locks[0].type, 'screen');
    api.release();
    await Promise.resolve();
    assert.equal(locks[0].released, true);
    assert.equal(s.inControl, false);
});

test('preparing, the first value of a feed redraws the checklist; later values do not (#1209)', () => {
    const { api, calls } = rig();
    const s = opened(api);
    const feed = { id: 'alt', element: 'left', value: 'altitude', service: 'S', method: 'M', request: '{}', valuePath: 'A' };
    s.feeds = [feed];
    api.renderMain();
    const before = calls.renders || 0;

    api.reading(feed, { data: '{"A":120}', receivedAt: '2026-12-12T20:00:00Z' });
    api.reading(feed, { data: '{"A":121}', receivedAt: '2026-12-12T20:00:01Z' });

    assert.equal((calls.renders || 0) - before, 1);
});

test("the bar names what is open: a preset by its name, not the name field's (#1209)", () => {
    const { api } = rig();
    const s = api.state();
    s.loaded = true;
    s.name = 'Old cockpit';
    s.presets = [{ pluginId: 'p', id: 'drone', displayName: 'Drone preset', elements: [element('left', 'stick_spring')], bindings: [bind('roll', 'left.x')] }];
    api.usePreset(s.presets[0]);
    s.mode = 'watch';

    const bar = barIn(api.renderMain());

    assert.match(textOf(bar), /Drone preset/);
    assert.doesNotMatch(textOf(bar), /Old cockpit/);
});

// #1210 — a mission the device flies on without the ground link: ending the
// operation hands it over instead of stopping it. #1214 — aborting it is an
// intervention: Watch says to take control, and the operation in control aborts it.
const missionFlown = (extra) => {
    const { api, s, opened } = operations();
    s.loaded = true;
    s.elements.push(routeMap({ guidance: undefined, mission: Object.assign({
        abort: { service: 'Mission', method: 'Abort', template: '{"Id":7}' } }, (extra && extra.mission) || {}) }));
    api.take();
    opened[0].handlers.onOpened({});
    opened[0].handlers.onRoute({ element: 'map', state: 'flying', active: 0, distanceM: 40 });
    return { api, s, opened };
};
const autonomousHintIn = (main) => find(main, byId('bowire-control-autonomous-hint'));
const mapRoute = (api, s) => api.instrumentContext(s.elements.find(e => e.id === 'map'), { values: [] }).route;

test('releasing control hands a mission the device flies on to it, and Watch says to take control to abort it (#1210, #1214)', () => {
    const { api, s } = missionFlown({ mission: { continuesWithoutOperator: true } });

    api.release();
    const main = api.renderMain();

    assert.equal(s.routes.map.state, 'autonomous');
    assert.match(textOf(barIn(main)), new RegExp(t('control.route.autonomous')));
    assert.match(textOf(autonomousHintIn(barIn(main))), new RegExp(t('control.route.takeToAbort')));
    assert.equal(find(main, byId('bowire-control-abort-mission')), null, 'Watch offers no abort');
    assert.equal(mapRoute(api, s).inControl, false, 'the map hides its abort');
});

test('without the capability, releasing control stops the mission as before and says nothing of taking control (#1210)', () => {
    const { api, s } = missionFlown();

    api.release();

    assert.equal(s.routes.map.state, 'stopped');
    assert.equal(autonomousHintIn(api.renderMain()), null);
});

test('with control taken again, the abort goes over the operation with the element and its mission (#1214)', () => {
    const { api, s, opened } = missionFlown({ mission: { continuesWithoutOperator: true } });
    api.release();
    api.take();
    opened[1].handlers.onOpened({});

    const route = mapRoute(api, s);
    assert.equal(route.inControl, true);
    route.abort();

    const [command, sent] = opened[1].commands[0];
    assert.equal(command, 'abort');
    assert.equal(sent.element, 'map');
    assert.deepEqual(sent.mission.abort, { service: 'Mission', method: 'Abort', template: '{"Id":7}' });
    opened[1].handlers.onRoute({ element: 'map', state: 'stopped', reason: 'abort' });
    assert.equal(s.routes.map.state, 'stopped');
});

test('a refused abort says why, and the mission still flies on (#1214)', () => {
    const { api, s, opened } = missionFlown({ mission: { continuesWithoutOperator: true } });
    api.release();
    api.take();
    opened[1].handlers.onOpened({});

    mapRoute(api, s).abort();
    opened[1].handlers.onRoute({ element: 'map', state: 'autonomous', reason: 'the target refused the abort: mission is landing' });

    assert.equal(s.routes.map.state, 'autonomous');
    assert.match(mapRoute(api, s).text, /mission is landing/);
});

test('a mission the target reports as flying on after the dead man reads the same (#1210)', () => {
    const { api, s, opened } = operations();
    s.elements.push(routeMap({ guidance: undefined, mission: { continuesWithoutOperator: true, abort: { service: 'Mission', method: 'Abort' } } }));
    api.take();
    opened[0].handlers.onOpened({});
    opened[0].handlers.onRoute({ element: 'map', state: 'autonomous', reason: 'dead_man' });

    assert.match(textOf(barIn(api.renderMain())), new RegExp(t('control.route.autonomous')));
});

// #1215 — in control only once the server says so; a refusal lands in Watch with why.
test('taking control waits for the server: taking until taken, in control after', () => {
    const { api, s, opened } = operations(undefined, { answerTake: false });
    api.take();
    opened[0].handlers.onOpened({});

    assert.equal(opened[0].takes, 1);
    assert.equal(s.inControl, false);
    assert.equal(s.opening, true, 'the bar says Taking control…');
    opened[0].handlers.onTaken();
    assert.equal(s.inControl, true);
    assert.equal(s.opening, false);
});

test('a refused take closes the operation and lands in Watch with the reason', () => {
    const { api, s, opened } = operations(undefined, { answerTake: false });
    api.take();
    opened[0].handlers.onOpened({});
    opened[0].handlers.onTakeRefused({ reason: 'twin not on DDS domain 2' });

    assert.equal(s.inControl, false);
    assert.equal(s.opening, false);
    assert.equal(opened[0].closed, true);
    assert.equal(s.operation, null);
    assert.equal(s.mode, 'watch');
    assert.match(s.error, /twin not on DDS domain 2/);
});

// #1215 — whether the target is there: Take disabled with why, the checklist,
// the bar's warning while in control, and greyed elements whose service is gone.
const reach = (target, reason, services) => ({ target, reason: reason || '',
    services: (services || []).map(([service, state, why]) => ({ service, state, reason: why || '' })) });

test('prepare: an unreachable target disables Take with the reason and offers Check again', () => {
    const { api } = rig();
    opened(api);
    api.reachReported(reach('unreachable', 'twin not on DDS domain 2'));

    const main = api.renderMain();
    const take = find(main, byId('bowire-control-take'));

    assert.equal(take.attrs.disabled, 'disabled');
    assert.equal(take.attrs.title, 'twin not on DDS domain 2');
    assert.ok(find(main, byId('bowire-control-reach-check')), 'Check again');
    const open = find(main, n => n.attrs && n.attrs.className === 'bowire-control-check-open' && /twin not on DDS domain 2/.test(textOf(n)));
    assert.ok(open, 'the checklist names the target');
});

test('an unknown reachability keeps Take enabled and says so', () => {
    const { api } = rig();
    opened(api);

    const main = api.renderMain();

    assert.equal(find(main, byId('bowire-control-take')).attrs.disabled, null);
    assert.equal(textOf(main).split(t('control.reach.unknown')).length - 1, 1, 'said once, in the checklist');
});

test('a reachable target reads Connected in the checklist', () => {
    const { api } = rig();
    opened(api);
    api.reachReported(reach('reachable'));

    const main = api.renderMain();

    assert.ok(find(main, n => n.attrs && n.attrs.className === 'bowire-control-check-ok' && textOf(n).includes(t('control.reach.connected'))));
});

test('in control, a lost target warns in the bar and Release stays; back again clears it', () => {
    const { api, opened: ops } = operations();
    api.take();
    ops[0].handlers.onOpened({});

    ops[0].handlers.onReachability(reach('unreachable', 'lease expired'));
    let bar = barIn(api.renderMain());
    assert.match(textOf(bar), new RegExp(t('control.reach.lost')));
    assert.equal(find(bar, byId('bowire-control-release')).attrs.disabled, undefined);

    ops[0].handlers.onReachability(reach('reachable'));
    bar = barIn(api.renderMain());
    assert.doesNotMatch(textOf(bar), new RegExp(t('control.reach.lost')));
});

test('an element whose service has no connection is greyed with why, and sends nothing', () => {
    const { api, s, opened: ops } = operations();
    s.elements.push(element('zoom', 'lever'));
    s.bindings.push(bind('zoom', 'zoom', { service: 'Camera', method: 'ConfigZoomLevel', min: 0, max: 1, neutral: 0 }));
    api.take();
    ops[0].handlers.onOpened({});
    api.reachReported(reach('reachable', '', [['HidJoystick', 'reachable'], ['Camera', 'unreachable', 'no service']]));

    const zoom = api.renderElement(s.elements.find(e => e.id === 'zoom'));
    const left = api.renderElement(s.elements.find(e => e.id === 'left'));
    api.input('zoom', 0.5);
    api.input('left.x', 0.5);

    assert.equal(zoom.attrs['aria-disabled'], 'true');
    assert.equal(zoom.attrs.title, t('control.reach.noConnection', { service: 'Camera' }));
    assert.match(zoom.attrs.className, /bowire-control-unavailable/);
    assert.equal(left.attrs['aria-disabled'], undefined);
    assert.deepEqual(ops[0].inputs.map(i => i[0]), ['roll']);
});

// #1217: a greyed element changes nothing, on screen either.
test('a greyed toggle or stepper keeps its state', () => {
    const { api, calls, operation } = rig();
    const light = element('light', 'toggle');
    const zoom = element('zoom', 'stepper');
    const s = controlled(api, operation, [light, zoom], [
        bind('lamp', 'light', { service: 'Camera', min: 0, max: 1, deadMan: false }),
        bind('level', 'zoom', { service: 'Camera', min: 0, max: 2, neutral: 1, deadMan: false }),
    ]);
    api.reachReported(reach('reachable', '', [['Camera', 'unreachable', 'no service']]));

    find(api.renderElement(light), n => n.tag === 'button').attrs.onClick();
    assert.equal(api.step(zoom, 1), 1);

    assert.equal(!!s.values.light, false);
    assert.equal(s.values.zoom, undefined);
    assert.deepEqual(calls.inputs, []);
});

test('a button let go after its service went away still sends its release', () => {
    const { api, calls, operation } = rig();
    const fire = element('fire', 'button');
    controlled(api, operation, [fire], [bind('trigger', 'fire', { service: 'Camera', min: 0, max: 1 })]);
    const button = find(api.renderElement(fire), n => n.tag === 'button');
    button.attrs.onPointerdown({});
    api.reachReported(reach('reachable', '', [['Camera', 'unreachable', 'no service']]));

    button.attrs.onPointerup({});

    assert.deepEqual(calls.inputs, [['trigger', 1], ['trigger', 0]]);
});

// #1211: Watch says when another session of this host operates the target; a panel leaves out its own.
test('another session in control shows in prepare and the bar; the panel leaves out its own', () => {
    const { api, opened: ops } = operations();
    api.renderMain();
    api.operatorsReported({ operators: [{ sessionId: 'theirs' }] });
    assert.match(textOf(api.renderMain()), new RegExp(t('control.operators.other')));

    api.take();
    ops[0].handlers.onOpened({ sessionId: 'mine' });
    api.operatorsReported({ operators: [{ sessionId: 'mine' }] });
    assert.doesNotMatch(textOf(barIn(api.renderMain())), new RegExp(t('control.operators.other')));

    api.operatorsReported({ operators: [{ sessionId: 'mine' }, { sessionId: 'tab2', sameUser: true }] });
    assert.match(textOf(barIn(api.renderMain())), new RegExp(t('control.operators.you')));
});

// #1211: a take refused because another session holds the target offers an administrator the takeover.
test('a held target offers an administrator Take over, which takes over; others get no offer', () => {
    const { api, s, opened: ops } = operations(undefined, { answerTake: false, admin: true });
    s.loaded = true;
    api.take();
    ops[0].handlers.onOpened({});
    ops[0].handlers.onTakeRefused({ reason: 'Another session on this host operates HidJoystick ReportAxis 0.', held: true });
    const over = find(api.renderMain(), byId('bowire-control-take-over'));
    assert.ok(over, 'Take over is offered');

    over.attrs.onClick();
    ops[1].handlers.onOpened({});
    assert.deepEqual(ops[1].takeOptions, [{ takeOver: true }]);

    const plain = operations(undefined, { answerTake: false, admin: false });
    plain.s.loaded = true;
    plain.api.take();
    plain.opened[0].handlers.onOpened({});
    plain.opened[0].handlers.onTakeRefused({ reason: 'held', held: true });
    assert.equal(find(plain.api.renderMain(), byId('bowire-control-take-over')), null);
});

test('a session taken over lands in Watch, saying by whom', () => {
    const { api, s, opened: ops } = operations();
    api.take();
    ops[0].handlers.onOpened({});

    ops[0].handlers.onNeutralised('taken_over', 'Alice');

    assert.equal(s.inControl, false);
    assert.equal(s.note, t('control.neutralised.takenOver', { name: 'Alice' }));
    assert.match(s.note, /Alice/);
});

test("an instrument whose feed has no connection is greyed too", () => {
    const { api, s } = operations();
    s.elements.push(element('alt', 'display'));
    s.feeds = [{ id: 'f', element: 'alt', service: 'CoordinateFrame', method: 'ReportPosition', request: '{}', valuePath: 'Alt', min: 0, max: 100, unit: 'm' }];
    api.reachReported(reach('reachable', '', [['CoordinateFrame', 'unreachable']]));

    const alt = api.renderElement(s.elements.find(e => e.id === 'alt'));

    assert.equal(alt.attrs['aria-disabled'], 'true');
    assert.equal(alt.attrs.title, t('control.reach.noConnection', { service: 'CoordinateFrame' }));
});

test('the watch asks for the bound and fed services, and runs for them without feeds', async () => {
    const posted = [];
    const fetch = async (url, init) => {
        posted.push([url, init && init.body ? JSON.parse(init.body) : null]);
        return { ok: false, status: 503, json: async () => ({}) };
    };
    const { api, s } = operations(undefined, { fetch });
    s.feeds = [];

    api.renderMain();
    await Promise.resolve();

    const watch = posted.find(([url]) => /control:watch$/.test(url));
    assert.ok(watch, 'a watch without feeds');
    assert.deepEqual(watch[1].services, ['HidJoystick']);
});

test('Check again asks the server and shows what it says', async () => {
    const posted = [];
    const fetch = async (url, init) => {
        posted.push([url, init && init.body ? JSON.parse(init.body) : null]);
        return { ok: true, status: 200, json: async () => /control:reachability$/.test(url) ? reach('reachable') : ({}) };
    };
    const { api, s } = operations(undefined, { fetch });

    await api.reachCheck();

    const asked = posted.find(([url]) => /control:reachability$/.test(url));
    assert.equal(asked[1].serverUrl, 'http://twin');
    assert.deepEqual(asked[1].services, ['HidJoystick']);
    assert.equal(s.reach.target, 'reachable');
});

// Review: a take the server ends otherwise than taken/refused does not leave the bar stuck.
test('a neutral while taking control ends Taking control…', () => {
    const { api, s, opened: ops } = operations(undefined, { answerTake: false });
    api.take();
    ops[0].handlers.onOpened({});

    ops[0].handlers.onNeutralised('shutdown');

    assert.equal(s.opening, false);
});

// Review: the operation reports the bound services only; what the watch said about fed ones stays.
test('a reachability report keeps what it does not name', () => {
    const { api, s } = operations();
    api.reachReported(reach('reachable', '', [['CoordinateFrame', 'unreachable']]));
    api.reachReported(reach('reachable', '', [['HidJoystick', 'reachable']]));

    assert.equal(s.reach.services.CoordinateFrame.state, 'unreachable');
    assert.equal(s.reach.services.HidJoystick.state, 'reachable');
});

// #1223: Check in Design, a dry run on the server of what Take control would find.
function designingWithCheck(routes) {
    const r = rig(routes);
    const s = r.api.state();
    s.loaded = true;
    s.designing = true;
    s.serverUrl = 'onboardapi://twin';
    s.elements = [element('left', 'stick_spring'), element('alt', 'gauge')];
    s.bindings = [bind('roll', 'left.x')];
    s.feeds = [{ id: 'alt', element: 'alt', service: 'Frame', method: 'Positions', request: '{}', valuePath: 'Altitude' }];
    return Object.assign(r, { s });
}

const checkRows = {
    first: { checks: [
        { kind: 'target', subject: 'onboardapi://twin', state: 'ok', reason: 'The target is there.', elements: [] },
        { kind: 'binding', subject: 'roll', state: 'problem', reason: "Binding 'roll': min (1) must not be above max (-1).", elements: ['left'] },
    ], nextPageToken: 'p2' },
    second: { checks: [
        { kind: 'feed', subject: 'alt', state: 'problem', reason: 'No message from Frame/Positions within 3000 ms.', elements: ['alt'] },
    ] },
};

test('Check sends the cockpit and lists every row, following the pages (#1223)', async () => {
    const bodies = [];
    const { api, s, calls } = designingWithCheck(async (method, path) => {
        if (path !== ':check') return undefined;
        bodies.push(JSON.parse(calls.fetches[calls.fetches.length - 1].init.body));
        return bodies.length === 1 ? checkRows.first : checkRows.second;
    });
    const button = find(api.renderMain(), byId('bowire-control-check'));
    assert.ok(button, 'Design offers Check');

    await api.check();

    assert.equal(bodies.length, 2);
    assert.equal(bodies[0].serverUrl, 'onboardapi://twin');
    assert.deepEqual(bodies[0].bindings.map(b => b.id), ['roll']);
    assert.deepEqual(bodies[0].feeds.map(f => f.id), ['alt']);
    assert.equal(bodies[1].pageToken, 'p2');
    assert.deepEqual(s.check.rows.map(r => r.subject), ['onboardapi://twin', 'roll', 'alt']);
    assert.equal(s.designTab, 'check');
    const text = textOf(api.renderMain());
    assert.match(text, /min \(1\) must not be above max/);
    assert.match(text, /within 3000 ms/);
});

test('an element with a problem is outlined in Design, with the reason; outside Design it is not', async () => {
    const { api, s } = designingWithCheck(async (method, path) => (path === ':check' ? checkRows.second : undefined));
    await api.check();

    const gauge = api.renderElement(s.elements[1]);
    assert.match(gauge.attrs.className, /bowire-control-check-problem/);
    assert.match(gauge.attrs.title, /within 3000 ms/);
    assert.doesNotMatch(api.renderElement(s.elements[0]).attrs.className, /bowire-control-check-problem/);

    s.designing = false;
    assert.doesNotMatch(api.renderElement(s.elements[1]).attrs.className, /bowire-control-check-problem/);
});

test('a check row opens the tab where its subject is set up', async () => {
    const { api, s } = designingWithCheck(async (method, path) => (path === ':check' ? { checks: [...checkRows.first.checks, ...checkRows.second.checks] } : undefined));
    await api.check();

    find(api.renderMain(), byId('bowire-control-check-row-1')).attrs.onClick();
    assert.equal(s.designTab, 'bindings');
    s.designTab = 'check';
    find(api.renderMain(), byId('bowire-control-check-row-2')).attrs.onClick();
    assert.equal(s.designTab, 'feeds');
});

test('a check that fails says why, and keeps nothing stale', async () => {
    const { api, s } = designingWithCheck(async (method, path) => {
        if (path === ':check') throw new Error('Target not allowed');
        return undefined;
    });
    s.check = { rows: [{ kind: 'binding', subject: 'old', state: 'ok', reason: '', elements: [] }] };

    await api.check();

    assert.deepEqual(s.check.rows, []);
    assert.match(s.check.error, /Target not allowed/);
    assert.match(textOf(api.renderMain()), /Target not allowed/);
});

// #1241 — the session the user's assistant operates through: named as the
// assistant's, with the values it holds and its route on the map.
const assistantOperator = (extra) => Object.assign({
    sessionId: 'assistant', sameUser: true, assistant: true,
    route: { element: 'map', state: 'flying', active: 1, distanceM: 42, reason: '' },
    waypoints: [{ latitude: 47, longitude: 8 }, { latitude: 47.1, longitude: 8.1 }, { latitude: 47.2, longitude: 8.2 }],
    values: [{ bindingId: 'fwd', input: 'left.y', value: 0.4 }, { bindingId: 'yaw', input: 'right.x', value: -0.25 }],
}, extra || {});

test('the assistant operating the target is named as the assistant, with the values it holds (#1241)', () => {
    const { api } = rig();
    const s = api.state();
    s.sessionId = 'tab';
    api.operatorsReported({ operators: [assistantOperator()] });

    const line = api.operatorsLine();
    assert.match(line.attrs.className, /bowire-control-operators-assistant/);
    assert.equal(line.children[0], t('control.operators.assistantValues', { values: 'left.y 0.4 · right.x -0.25' }));

    api.operatorsReported({ operators: [assistantOperator({ values: [] })] });
    assert.equal(api.operatorsLine().children[0], t('control.operators.assistant'));

    // Another tab of the user's, or someone else, reads as before.
    api.operatorsReported({ operators: [{ sessionId: 'tab-2', sameUser: true }] });
    assert.equal(api.operatorsLine().children[0], t('control.operators.you'));
    api.operatorsReported({ operators: [{ sessionId: 'x', sameUser: false, assistant: true }] });
    assert.equal(api.operatorsLine().children[0], t('control.operators.other'));
});

test('the map shows the assistant\'s route and waypoints, offering no commands; in control it is the panel\'s own (#1241)', () => {
    const { api, operation } = rig();
    const s = api.state();
    const map = element('map', 'kuestenlogik.map', { waypoints: [{ latitude: 1, longitude: 2 }] });
    s.elements = [map];
    s.sessionId = 'tab';
    api.operatorsReported({ operators: [assistantOperator()] });

    const theirs = api.routeContext(map);
    assert.equal(theirs.assistant, true);
    assert.equal(theirs.active, 1);
    assert.equal(theirs.waypoints.length, 3);
    assert.equal(theirs.text, t('control.route.assistant', { route: t('control.route.flying', { n: 2, m: 42 }) }));
    assert.equal(api.routeSummary(), theirs.text);

    // A route on another element is not this one's.
    assert.equal(api.routeContext(element('other', 'kuestenlogik.map')).assistant, undefined);

    // Taken over: the panel's own route context again.
    controlled(api, operation, [map], []);
    assert.equal(api.routeContext(map).assistant, undefined);
    assert.equal(api.routeSummary(), '');
});

