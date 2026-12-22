// #1289 — an extension's element kind declares settings (a tape's scale, a
// dial's range, a compact variant); the Elements tab edits them in a row under
// the element, kept as text in the element's `settings`, and an emptied field
// drops the setting so the extension falls back to its default.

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
    ['control-input.js', 'control-deck.js', 'control-reach.js', 'control-config.js', 'control-schema.js', 'control-feeds.js'].map(js).join('\n') + `
    return {
        state: function () { return bowireControl; },
        renderElements: bowireControlRenderElements,
        settingsOf: bowireControlSettingsOf,
        setSetting: bowireControlSetSetting,
    };
`);

const TAPE = {
    kind: 'acme.tape', label: 'Tape', values: ['altitude'], render: () => ({}),
    settings: [
        { name: 'step', type: 'number', label: 'Label step' },
        { name: 'compact', type: 'check', default: false, label: 'Compact' },
        { name: 'side', type: 'choice', default: 'left', choices: ['left', 'right'], label: 'Side' },
    ],
};

function rig() {
    const calls = { renders: 0 };
    const window = {
        __bowireRailRenderers: {}, __bowireRailLeave: {}, addEventListener: () => {},
        BowireExtensions: {
            controlElement: (kind) => (kind === TAPE.kind ? TAPE : null),
            controlElements: () => [TAPE],
        },
    };
    const api = load({
        el: (tag, attrs, ...children) => ({ tag, attrs: attrs || {}, children: children.flat(Infinity).filter((c) => c !== null && c !== undefined) }),
        render: () => { calls.renders++; },
        fetch: async () => ({ ok: true, status: 200, json: async () => ({}) }),
        config: { prefix: '/bowire' },
        bowireOpenOperate: () => ({}),
        workspaceParam: () => '',
        document: { getElementById: () => null, addEventListener: () => {} },
        window,
        serverUrls: [],
    });
    return { api, calls };
}

const all = (node, pred, out = []) => {
    if (!node || typeof node !== 'object') return out;
    if (pred(node)) out.push(node);
    (node.children || []).forEach((c) => all(c, pred, out));
    return out;
};

test('a kind that declares settings gets a settings row under its element; others get none', () => {
    const { api } = rig();
    const s = api.state();
    s.elements = [{ id: 'alt', kind: 'acme.tape', label: 'Altitude' }, { id: 'arm', kind: 'toggle', label: 'Arm' }];
    const section = api.renderElements();
    const rows = all(section, (n) => n.tag === 'tr' && n.attrs.className === 'bowire-control-settings-row');
    assert.equal(rows.length, 2, 'every element has a row: how it is drawn (#1290), then its kind\'s settings');
    const labels = (row) => all(row, (n) => n.tag === 'label').map((l) => l.children[0].children[0]);
    assert.deepEqual(labels(rows[0]).slice(-3), ['Label step', 'Compact', 'Side']);
    assert.ok(!labels(rows[1]).includes('Label step'), 'a toggle has no kind settings');
    assert.deepEqual(api.settingsOf(s.elements[1]), []);
    assert.deepEqual(api.settingsOf({ id: 'gone', kind: 'acme.gone' }), [], 'an extension that is not loaded has no settings row');
});

test('a setting is kept as text, and an emptied field drops it so the default applies', () => {
    const { api } = rig();
    const s = api.state();
    const e = { id: 'alt', kind: 'acme.tape', label: 'Altitude' };
    s.elements = [e];
    api.setSetting(e, 'step', 50);
    api.setSetting(e, 'compact', 'true');
    assert.deepEqual(e.settings, { step: '50', compact: 'true' });
    api.setSetting(e, 'step', '');
    assert.deepEqual(e.settings, { compact: 'true' });
});

test('the fields show what is stored, and the default where nothing is', () => {
    const { api } = rig();
    const s = api.state();
    s.elements = [{ id: 'alt', kind: 'acme.tape', label: 'Altitude', settings: { step: '25', compact: 'true' } }];
    const section = api.renderElements();
    const inputs = all(section, (n) => n.tag === 'input' && String(n.attrs.id || '').includes('setting-'));
    const step = inputs.find((n) => n.attrs.id.endsWith('setting-step'));
    const compact = inputs.find((n) => n.attrs.id.endsWith('setting-compact'));
    assert.equal(step.attrs.value, '25');
    assert.equal(compact.attrs.checked, 'checked');
    compact.attrs.onChange({ target: { checked: false } });
    assert.equal(s.elements[0].settings.compact, 'false');
    step.attrs.onChange({ target: { value: '  ' } });
    assert.equal(s.elements[0].settings.step, undefined);
});
