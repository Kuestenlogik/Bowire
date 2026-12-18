// #1189 — a game controller moves the panel's elements like the on-screen
// ones: polled once an animation frame while in control and the tab is visible;
// a springing element at rest lets go; a controller that disconnects lets go
// of everything it held.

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
    ['el', 'render', 'fetch', 'config', 'bowireOpenOperate', 'workspaceParam', 'document', 'window', 'serverUrls',
        'navigator', 'requestAnimationFrame', 'cancelAnimationFrame'],
    ['control-input.js', 'control-deck.js', 'control-reach.js', 'control-config.js', 'control-schema.js', 'control-feeds.js', 'control-gamepad.js'].map(js).join('\n') + `
    return {
        state: function () { return bowireControl; },
        renderMain: renderControlMain,
        renderGamepad: bowireControlRenderGamepad,
        addMapping: bowireControlAddMapping,
        removeElement: bowireControlRemoveElement,
        renameElement: bowireControlRenameElement,
        save: bowireControlSave,
        usePreset: bowireControlUsePreset,
    };
`);

// A controller in the standard layout: four axes, seventeen buttons.
function controller() {
    return { index: 0, id: 'Test pad', connected: true, axes: [0, 0, 0, 0],
        buttons: Array.from({ length: 17 }, () => ({ pressed: false, value: 0 })) };
}

function press(pad, index, value = 1) {
    pad.buttons[index] = { pressed: value > 0.5, value };
}

function rig() {
    const pads = [controller()];
    const frames = [];
    const listeners = {};
    const calls = { inputs: [], releases: 0, renders: 0, fetches: [] };
    const document = {
        visibilityState: 'visible',
        getElementById: () => null,
        addEventListener: (type, fn) => { (listeners[type] = listeners[type] || []).push(fn); },
    };
    const window = { __bowireRailRenderers: {}, __bowireRailLeave: {},
        addEventListener: (type, fn) => { (listeners[type] = listeners[type] || []).push(fn); } };
    let api = null;
    api = load({
        el: (tag, attrs, ...children) => ({ tag, attrs: attrs || {}, children }),
        // As in the workbench: a render draws the rail again.
        render: () => { calls.renders++; if (calls.renderMain) api.renderMain(); },
        fetch: async (url, init) => { calls.fetches.push({ url, init }); return { ok: true, status: 200, json: async () => ({ name: 'Drone', revision: 1 }) }; },
        config: { prefix: '/bowire' },
        bowireOpenOperate: () => ({}),
        workspaceParam: () => '?workspaceId=ws-1',
        document,
        window,
        serverUrls: ['onboardapi://twin'],
        navigator: { getGamepads: () => pads.slice() },
        requestAnimationFrame: (fn) => { frames.push(fn); return frames.length; },
        cancelAnimationFrame: (id) => { frames[id - 1] = null; },
    });
    const frame = () => {
        const pending = frames.splice(0).filter(Boolean);
        pending.forEach((fn) => fn(0));
        return pending.length;
    };
    const emit = (type, ev = {}) => (listeners[type] || []).forEach((fn) => fn(ev));
    return { api, pads, frames, frame, emit, document, calls };
}

const binding = (id, input, min, max, neutral = 0) => ({ id, input, service: 'S', method: 'M', template: '{}', valuePath: 'Value',
    min, max, neutral, deadZone: 0, invert: false, deadMan: true });

/** A drone panel in control on a stub operation, with every kind of element mapped onto the controller. */
function controlled(r) {
    const s = r.api.state();
    s.loaded = true;
    s.serverUrl = 'onboardapi://twin';
    s.elements = [
        { id: 'left', kind: 'stick_spring', label: 'left' },
        { id: 'throttle', kind: 'lever', label: 'throttle' },
        { id: 'zoom', kind: 'stepper', label: 'zoom' },
        { id: 'light', kind: 'toggle', label: 'light' },
        { id: 'shoot', kind: 'button', label: 'shoot' },
    ];
    s.bindings = [binding('roll', 'left.x', -1, 1), binding('pitch', 'left.y', -1, 1), binding('thr', 'throttle', 0, 100),
        binding('zoom', 'zoom', 0, 7), binding('light', 'light', 0, 1), binding('shoot', 'shoot', 0, 1)];
    s.gamepad = [
        { input: 'left.x', source: 'axis', index: 0 },
        { input: 'left.y', source: 'axis', index: 1, invert: true },
        { input: 'throttle', source: 'button', index: 7 },
        { input: 'zoom', source: 'button', index: 12, step: 1 },
        { input: 'zoom', source: 'button', index: 13, step: -1 },
        { input: 'light', source: 'button', index: 3 },
        { input: 'shoot', source: 'button', index: 0 },
    ];
    s.operation = {
        input: (bindingId, value) => r.calls.inputs.push([bindingId, value]),
        release: () => { r.calls.releases++; },
        close() {},
    };
    s.inControl = true;
    r.api.renderMain();
    r.frame(); // the controller at rest: where each control stands now
    return s;
}

const sentTo = (calls, id) => calls.inputs.filter(([b]) => b === id).map(([, v]) => v);

test('taking control polls the controller once an animation frame; preparing, nothing is polled', () => {
    const r = rig();
    const s = controlled(r);
    assert.equal(r.frames.length, 1);
    r.frame();
    assert.equal(r.frames.length, 1, 'each frame asks for the next');
    s.inControl = false;
    s.mode = 'prepare';
    r.frame();
    assert.equal(r.frames.length, 0);
    r.api.renderMain();
    assert.equal(r.frames.length, 0);
});

// #1209 — watching, the controller moves the deck as a pre-flight check and sends nothing.
test('watching, the controller moves the deck and sends nothing (#1209)', () => {
    const r = rig();
    const s = controlled(r);
    s.inControl = false;
    s.operation = null;
    s.mode = 'watch';
    r.api.renderMain();
    r.frame();

    r.pads[0].axes[0] = 0.5;
    r.frame();

    assert.equal(s.values.left.x, 0.5);
    assert.equal(Math.abs(s.values.left.y), 0);
    assert.deepEqual(r.calls.inputs, []);
    assert.equal(r.frames.length, 1, 'watching polls');
});

test('taking control sends nothing for a controller at rest, wherever its levers stand', () => {
    const r = rig();
    const s = controlled(r);
    s.inControl = false;
    r.frame();
    r.pads[0].axes[2] = 0; // a stick at rest, on a one-way lever: half way
    press(r.pads[0], 3);   // a toggle's button already held
    s.gamepad.push({ input: 'throttle', source: 'axis', index: 2 });
    s.gamepad = s.gamepad.filter((m) => !(m.input === 'throttle' && m.source === 'button'));
    s.inControl = true;
    r.api.renderMain();
    r.frame();
    r.frame();
    assert.deepEqual(r.calls.inputs, []);
});

// #1209 — a latching control sends where it stands: one away from its
// neutral when control is taken is held until it has passed through neutral once.
test('in control, a lever standing away from its neutral is held until it passes through neutral, and the deck says which (#1209)', () => {
    const r = rig();
    const s = controlled(r);
    s.inControl = false;
    s.mode = 'watch';
    s.gamepad = [{ input: 'throttle', source: 'axis', index: 2 }];
    r.pads[0].axes[2] = 0; // half throttle
    r.frame();
    s.inControl = true;
    r.api.renderMain();
    r.frame();

    r.pads[0].axes[2] = 0.5;
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'thr'), [], 'held: 75 % is not sent');
    assert.ok(JSON.stringify(r.api.renderMain()).includes(t('control.centre', { names: 'throttle' })), 'the bar names the control to centre');

    r.pads[0].axes[2] = -1; // through neutral
    r.frame();
    r.pads[0].axes[2] = -0.5;
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'thr'), [25], 'taken over from neutral on');
});

test('in control, a lever that jumps across its neutral between two frames is taken over too (#1209)', () => {
    const r = rig();
    const s = controlled(r);
    s.elements.push({ id: 'trim', kind: 'lever', label: 'trim', centered: true });
    s.bindings.push(binding('trim', 'trim', -1, 1));
    s.inControl = false;
    s.gamepad = [{ input: 'trim', source: 'axis', index: 2 }];
    r.pads[0].axes[2] = 0.6;
    r.frame();
    s.inControl = true;
    r.api.renderMain();
    r.frame();

    r.pads[0].axes[2] = -0.4; // crossed 0 without a frame there
    r.frame();
    r.pads[0].axes[2] = -0.3;
    r.frame();

    assert.ok(Math.abs(sentTo(r.calls, 'trim').at(-1) + 0.3) < 1e-9);
});

test('a stick follows the controller axes, up made positive by invert', () => {
    const r = rig();
    controlled(r);
    r.pads[0].axes[0] = 0.5;
    r.pads[0].axes[1] = -1;
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'roll'), [0.5]);
    assert.deepEqual(sentTo(r.calls, 'pitch'), [1]);
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'roll'), [0.5], 'an unchanged axis sends nothing again');
});

test('a springing stick back at rest lets go, which releases the operation', () => {
    const r = rig();
    const s = controlled(r);
    r.pads[0].axes[0] = 0.8;
    r.frame();
    assert.equal(s.held.left, true);
    r.pads[0].axes[0] = 0.01; // the noise of a stick at rest
    r.frame();
    assert.equal(s.held.left, undefined);
    assert.equal(r.calls.releases, 1);
    r.frame();
    assert.equal(r.calls.releases, 1, 'letting go happens once');
});

test('a trigger moves a one-way lever from 0 to 1', () => {
    const r = rig();
    controlled(r);
    press(r.pads[0], 7, 0.25);
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'thr'), [25]);
});

test('an axis on a one-way lever spans its whole travel', () => {
    const r = rig();
    const s = controlled(r);
    s.gamepad = [{ input: 'throttle', source: 'axis', index: 2 }];
    r.pads[0].axes[2] = -1;
    r.frame();
    r.pads[0].axes[2] = 0;
    r.frame();
    r.pads[0].axes[2] = 1;
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'thr'), [50, 100]);
});

test('a stepper takes one step per press, either way', () => {
    const r = rig();
    controlled(r);
    press(r.pads[0], 12);
    r.frame();
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'zoom'), [1], 'holding the button is one press');
    press(r.pads[0], 12, 0);
    r.frame();
    press(r.pads[0], 12);
    r.frame();
    press(r.pads[0], 12, 0);
    press(r.pads[0], 13);
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'zoom'), [1, 2, 1]);
});

test('a toggle flips on each press', () => {
    const r = rig();
    const s = controlled(r);
    press(r.pads[0], 3);
    r.frame();
    press(r.pads[0], 3, 0);
    r.frame();
    press(r.pads[0], 3);
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'light'), [1, 0]);
    assert.equal(s.values.light, false);
});

test('a button sends while held and lets go when released', () => {
    const r = rig();
    const s = controlled(r);
    press(r.pads[0], 0);
    r.frame();
    assert.equal(s.held.shoot, true);
    press(r.pads[0], 0, 0);
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'shoot'), [1, 0]);
    assert.equal(s.held.shoot, undefined);
});

test('a controller that disconnects lets go of everything it held', () => {
    const r = rig();
    const s = controlled(r);
    r.pads[0].axes[0] = 0.8;
    press(r.pads[0], 0);
    r.frame();
    r.pads.splice(0, 1);
    r.frame();
    assert.deepEqual(s.held, {});
    assert.equal(r.calls.releases, 1);
});

test('a hidden tab lets go and stops polling; visible again, polling goes on', () => {
    const r = rig();
    const s = controlled(r);
    r.pads[0].axes[0] = 0.8;
    r.frame();
    r.document.visibilityState = 'hidden';
    r.emit('visibilitychange');
    assert.deepEqual(s.held, {});
    assert.equal(r.calls.releases, 1);
    assert.equal(r.frame(), 0, 'no frame is pending');
    r.document.visibilityState = 'visible';
    r.emit('visibilitychange');
    assert.equal(r.frames.length, 1);
});

test('the mappings are saved with the cockpit and come with a preset', async () => {
    const r = rig();
    const s = controlled(r);
    s.inControl = false;
    s.operation = null;
    s.name = 'Drone';
    await r.api.save();
    const body = JSON.parse(r.calls.fetches.find((f) => f.init && f.init.method === 'PUT').init.body);
    assert.equal(body.cockpit.gamepad.length, 7);
    r.api.usePreset({ pluginId: 'p', id: 'drone', bindings: [], elements: [], gamepad: [{ input: 'left.x', source: 'axis', index: 2 }] });
    assert.deepEqual(s.gamepad, [{ input: 'left.x', source: 'axis', index: 2 }]);
});

test('removing an element removes its mappings; renaming it moves them', () => {
    const r = rig();
    const s = controlled(r);
    s.inControl = false;
    s.operation = null;
    assert.ok(r.api.renameElement('left', 'right'));
    assert.deepEqual(s.gamepad.slice(0, 2).map((m) => m.input), ['right.x', 'right.y']);
    r.api.removeElement('right');
    assert.ok(s.gamepad.every((m) => !m.input.startsWith('right')));
});

test('a new mapping takes the first input, the first axis', () => {
    const r = rig();
    const s = controlled(r);
    s.gamepad = [];
    r.api.addMapping();
    assert.deepEqual(s.gamepad, [{ input: 'left.x', source: 'axis', index: 0, invert: false, step: 0 }]);
});

test('a springing control resting away from zero is rest, not a push: taking control sends nothing', () => {
    const r = rig();
    const s = controlled(r);
    s.inControl = false;
    r.frame();
    s.elements.push({ id: 'trim', kind: 'lever', label: 'trim', centered: true, springs: true });
    s.bindings.push(binding('trim', 'trim', -1, 1));
    s.gamepad.push({ input: 'trim', source: 'axis', index: 2 });
    r.pads[0].axes[2] = -1; // a trigger reported as an axis rests at -1
    s.inControl = true;
    r.api.renderMain();
    r.frame();
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'trim'), []);
    r.pads[0].axes[2] = 0.6;
    r.frame();
    r.pads[0].axes[2] = -1;
    r.frame();
    const trim = sentTo(r.calls, 'trim');
    assert.equal(trim.length, 1);
    assert.ok(Math.abs(trim[0] - 0.6) < 1e-9);
    assert.equal(s.held.trim, undefined, 'back where it rests, it lets go');
});

test('a press that redraws the panel keeps one polling loop and loses no frame', () => {
    const r = rig();
    controlled(r);
    r.calls.renderMain = true;
    press(r.pads[0], 3);
    r.frame();
    assert.equal(r.frames.length, 1);
    press(r.pads[0], 3, 0);
    press(r.pads[0], 12);
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'zoom'), [1], 'the next frame still reads presses');
});

test('a controller that goes away lets go of a button whose binding has no dead man', () => {
    const r = rig();
    const s = controlled(r);
    s.bindings.find((b) => b.id === 'shoot').deadMan = false;
    press(r.pads[0], 0);
    r.frame();
    r.pads.splice(0, 1);
    r.frame();
    assert.deepEqual(sentTo(r.calls, 'shoot'), [1, 0]);
});


// #1191 — two controller buttons on one push-button element: the element is
// down while either is, and goes up only when both are let go.
test('two buttons mapped to one push-button: letting go of one keeps it held while the other is down', () => {
    const r = rig();
    const s = controlled(r);
    s.gamepad.push({ input: 'shoot', source: 'button', index: 1 });
    r.frame();                                          // the new mapping at rest
    press(r.pads[0], 0);
    r.frame();
    press(r.pads[0], 1);
    r.frame();
    press(r.pads[0], 0, 0);
    r.frame();
    assert.equal(s.held.shoot, true);
    assert.deepEqual(sentTo(r.calls, 'shoot'), [1]);
    press(r.pads[0], 1, 0);
    r.frame();
    assert.equal(s.held.shoot, undefined);
    assert.deepEqual(sentTo(r.calls, 'shoot'), [1, 0]);
});

// #1191 — only the controller that drives the panel lets go when it disconnects.
test('a second controller that is not in use disconnecting lets go of nothing', () => {
    const r = rig();
    const spare = { ...controller(), index: 1, id: 'Spare pad' };
    r.pads.push(spare);
    const s = controlled(r);
    press(r.pads[0], 0);
    r.frame();
    assert.equal(s.held.shoot, true);
    r.pads.splice(1, 1);
    r.emit('gamepaddisconnected', { gamepad: spare });
    r.frame();
    assert.equal(s.held.shoot, true);
    assert.equal(r.calls.releases, 0);
    assert.deepEqual(sentTo(r.calls, 'shoot'), [1]);
});

test('the controller in use disconnecting lets go at once, before the next frame', () => {
    const r = rig();
    const s = controlled(r);
    const pad = r.pads[0];
    press(pad, 0);
    r.frame();
    r.pads.splice(0, 1);
    r.emit('gamepaddisconnected', { gamepad: pad });
    assert.equal(s.held.shoot, undefined);
    assert.deepEqual(sentTo(r.calls, 'shoot'), [1, 0]);
});
