// #1212 — focus mode: the stage takes the whole window, a floating rail keeps
// the navigation, Esc leaves — except while an armed control panel holds Esc,
// which disarms first. el() is a stub that returns a plain tree, so the
// handlers can be called as the browser would.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const load = compileFragment(
    '../../../src/Kuestenlogik.Bowire/wwwroot/js/focus.js',
    ['localStorage', 'render', 'switchRailMode', 'afterRender', 'document', 'isRailEnabled', '_railModes', 'bowireControlHoldsEscape'],
    `
    function el(tag, attrs) {
        var children = Array.prototype.slice.call(arguments, 2).filter(function (c) { return c != null; });
        return { tag: tag, attrs: attrs || {}, children: children, appendChild: function (c) { children.push(c); return c; } };
    }
    function svgIcon(name) { return '<svg data-icon="' + name + '"/>'; }
    var railMode = 'home';
    var activeWorkspaceId = null;
    var searchSuggestionsOpen = false;
    var searchSuggestionIndex = 3;
    return {
        read: focusModeRead,
        set: focusModeSet,
        toggle: focusModeToggle,
        isChord: focusModeIsChord,
        escAction: focusEscAction,
        escHeld: focusEscHeld,
        railModes: focusRailModes,
        button: renderFocusModeButton,
        rail: renderFocusRail,
        on: function () { return focusMode; },
        palette: function () { return { open: searchSuggestionsOpen, index: searchSuggestionIndex }; },
        setRail: function (id) { railMode = id; },
        setWorkspace: function (id) { activeWorkspaceId = id; },
    };
`);

function memoryStore(initial) {
    const data = { ...initial };
    return {
        data,
        getItem: (k) => (k in data ? data[k] : null),
        setItem: (k, v) => { data[k] = String(v); },
    };
}

const RAILS = [
    { id: 'home', icon: 'house', label: 'Home' },
    { id: 'discover', icon: 'discover', label: 'Discover' },
    { id: 'control', icon: 'joystick', label: 'Control' },
    { id: 'workspaces', icon: 'layers', label: 'Workspaces', requiresWorkspace: true },
    { id: 'help', icon: 'help', label: 'Help', hideFromRail: true },
    { id: 'mocks', icon: 'server', label: 'Mocks' },
];

function rig(overrides = {}) {
    const store = overrides.store || memoryStore({});
    const calls = { render: 0, switched: [], after: [] };
    const api = load({
        localStorage: store,
        render: () => { calls.render++; },
        switchRailMode: (id) => { calls.switched.push(id); },
        afterRender: (fn) => { calls.after.push(fn); },
        document: { getElementById: () => null },
        isRailEnabled: overrides.isRailEnabled || ((id) => id !== 'mocks'),
        _railModes: RAILS,
        bowireControlHoldsEscape: overrides.holds,
    });
    return { api, store, calls };
}

const flat = (node) => [node, ...(node.children || []).flatMap((c) => (c && typeof c === 'object' ? flat(c) : []))];
const byId = (node, id) => flat(node).find((n) => n.attrs && n.attrs.id === id);
const railButtons = (node) => flat(node).filter((n) => n.attrs && n.attrs['data-focus-rail-id']);

test('focus mode starts off, and on only when it was switched on before the reload', () => {
    assert.equal(rig().api.on(), false);
    assert.equal(rig({ store: memoryStore({ bowire_focus_mode: '1' }) }).api.on(), true);
    assert.equal(rig({ store: memoryStore({ bowire_focus_mode: '0' }) }).api.on(), false);
    const { api } = rig();
    assert.equal(api.read({ getItem: () => { throw new Error('denied'); } }), false, 'a store that refuses means off');
    assert.equal(api.read(null), false);
});

test('entering and leaving persists the choice and redraws', () => {
    const { api, store, calls } = rig();
    api.set(true);
    assert.equal(api.on(), true);
    assert.equal(store.data.bowire_focus_mode, '1');
    api.toggle();
    assert.equal(api.on(), false);
    assert.equal(store.data.bowire_focus_mode, '0');
    assert.equal(calls.render, 2);
});

test('Ctrl/Cmd+Shift+F is the chord; without Shift, or with Alt, it is not', () => {
    const { api } = rig();
    assert.equal(api.isChord({ ctrlKey: true, shiftKey: true, key: 'F' }), true);
    assert.equal(api.isChord({ metaKey: true, shiftKey: true, key: 'f' }), true);
    assert.equal(api.isChord({ ctrlKey: true, shiftKey: false, key: 'f' }), false);
    assert.equal(api.isChord({ ctrlKey: true, shiftKey: true, altKey: true, key: 'F' }), false);
    assert.equal(api.isChord({ shiftKey: true, key: 'F' }), false);
    assert.equal(api.isChord(null), false);
});

test('Esc leaves focus mode, does nothing outside it, and waits while a surface holds the key', () => {
    const { api } = rig();
    assert.equal(api.escAction(false, false), 'none');
    assert.equal(api.escAction(false, true), 'none');
    assert.equal(api.escAction(true, false), 'leave');
    assert.equal(api.escAction(true, true), 'hold');
});

test('an armed control panel holds Esc: the first Esc disarms, the second leaves', () => {
    let armed = true;
    const { api } = rig({ holds: () => armed });
    api.set(true);
    assert.equal(api.escAction(api.on(), api.escHeld()), 'hold', 'armed: the panel acts first');
    armed = false; // the panel's own Esc listener released control
    assert.equal(api.escAction(api.on(), api.escHeld()), 'leave');
});

test('without the control package nothing holds Esc', () => {
    const { api } = rig({ holds: undefined });
    assert.equal(api.escHeld(), false);
});

test('the floating rail offers the rails the activity rail shows', () => {
    const { api } = rig();
    assert.deepEqual(api.railModes(RAILS, (id) => id !== 'mocks').map((m) => m.id), ['home', 'discover', 'control', 'workspaces']);
    assert.deepEqual(api.railModes(RAILS, null).map((m) => m.id), ['home', 'discover', 'control', 'workspaces', 'mocks']);
    assert.deepEqual(api.railModes(undefined, null), []);
});

test('the floating rail is drawn only in focus mode', () => {
    const { api } = rig();
    assert.equal(api.rail(), null);
    api.set(true);
    assert.equal(api.rail().attrs.id, 'bowire-focus-rail');
});

test('a rail button switches rails; the active one is marked, one that needs a workspace is disabled without one', () => {
    const { api, calls } = rig();
    api.set(true);
    api.setRail('control');
    const buttons = railButtons(api.rail());
    assert.deepEqual(buttons.map((b) => b.attrs['data-focus-rail-id']), ['home', 'discover', 'control', 'workspaces']);
    const control = buttons.find((b) => b.attrs['data-focus-rail-id'] === 'control');
    assert.match(control.attrs.className, /\bactive\b/);
    assert.equal(control.attrs['aria-current'], 'page');

    buttons.find((b) => b.attrs['data-focus-rail-id'] === 'discover').attrs.onClick();
    assert.deepEqual(calls.switched, ['discover']);

    const ws = buttons.find((b) => b.attrs['data-focus-rail-id'] === 'workspaces');
    assert.equal(ws.attrs.disabled, 'disabled');
    ws.attrs.onClick();
    assert.deepEqual(calls.switched, ['discover'], 'a disabled rail does nothing');

    api.setWorkspace('ws-1');
    const wsNow = railButtons(api.rail()).find((b) => b.attrs['data-focus-rail-id'] === 'workspaces');
    assert.equal(wsNow.attrs.disabled, null);
});

test('the floating rail opens the command palette and leads out of focus mode', () => {
    const { api, calls, store } = rig();
    api.set(true);
    const rail = api.rail();
    let stopped = false;
    byId(rail, 'bowire-focus-rail-palette').attrs.onClick({ stopPropagation() { stopped = true; } });
    assert.deepEqual(api.palette(), { open: true, index: 0 });
    assert.equal(stopped, true, 'the click that opens the palette must not reach the outside-click handler');
    assert.equal(calls.after.length, 1, 'the input is focused after the redraw');
    calls.after[0]();

    byId(rail, 'bowire-focus-rail-exit').attrs.onClick();
    assert.equal(api.on(), false);
    assert.equal(store.data.bowire_focus_mode, '0');
});

test('the topbar button enters focus mode', () => {
    const { api } = rig();
    const btn = api.button();
    assert.equal(btn.attrs.id, 'bowire-focus-mode-btn');
    assert.equal(btn.attrs.title, 'Focus mode: the stage takes the whole window (Ctrl/Cmd+Shift+F)');
    btn.attrs.onClick();
    assert.equal(api.on(), true);
});
