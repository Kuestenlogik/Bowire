// #1193 — a UI extension adds element kinds to the control panel: its bundle
// registers how to draw each through BowireExtensions.registerControlElement,
// and the panel finds them there. A bundle loads after the workbench drew
// the panel, so a registration draws again.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const SRC = '../../../src/Kuestenlogik.Bowire/wwwroot/js/extensions.js';

function boot() {
    const calls = { renders: 0 };
    const host = {
        window: { __BOWIRE_CONFIG__: { prefix: '' } },
        document: {
            createElement: () => ({ style: {}, appendChild() {}, setAttribute() {} }),
            addEventListener() {}, removeEventListener() {}, dispatchEvent() { return true; },
            getElementById() { return null; }, querySelectorAll() { return []; }, querySelector() { return null; },
            documentElement: { getAttribute() { return 'dark'; } }, head: { appendChild() {} }, currentScript: null,
        },
        config: { prefix: '' }, render() { calls.renders++; }, state: {}, services: [],
        el: () => ({}), fetch: () => Promise.resolve({ ok: true, json: async () => ({}) }),
        localStorage: { getItem() { return null; }, setItem() {} },
        getComputedStyle() { return {}; },
    };
    compileFragment(SRC, Object.keys(host), '')(host);
    return { ext: host.window.BowireExtensions, calls };
}

const attitude = { kind: 'vendor.attitude', label: 'Attitude', values: ['roll', 'pitch'], render: () => ({}) };

test('a registered element kind is found by its name, and listed', () => {
    const { ext } = boot();
    ext.registerControlElement(attitude);
    assert.equal(ext.controlElement('vendor.attitude'), attitude);
    assert.deepEqual(ext.controlElements().map((d) => d.kind), ['vendor.attitude']);
    assert.equal(ext.controlElement('vendor.nothing'), null);
});

test('registering draws the workbench again: the panel may be on screen already', () => {
    const { ext, calls } = boot();
    const before = calls.renders;
    ext.registerControlElement(attitude);
    assert.equal(calls.renders, before + 1);
});

test('a kind without a dot, without values or without a drawing is not taken: built-in kinds stay the panel\'s own', () => {
    const { ext } = boot();
    ext.registerControlElement({ kind: 'gauge', values: ['v'], render: () => ({}) });
    ext.registerControlElement({ kind: 'vendor.empty', values: [], render: () => ({}) });
    ext.registerControlElement({ kind: 'vendor.blind', values: ['v'] });
    assert.deepEqual(ext.controlElements(), []);
});

test('the first registration of a kind stays', () => {
    const { ext } = boot();
    ext.registerControlElement(attitude);
    ext.registerControlElement(Object.assign({}, attitude, { label: 'Other' }));
    assert.equal(ext.controlElement('vendor.attitude').label, 'Attitude');
});
