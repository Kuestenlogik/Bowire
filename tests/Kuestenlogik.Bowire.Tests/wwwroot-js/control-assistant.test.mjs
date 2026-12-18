// #1240 — the assistant knows the control rail it runs next to: the rail adds a
// section to the assistant's workbench context (cockpit, target, who is in
// control, readings, routes, how the bowire_control_* tools reach it), through a
// hook in core so the Ai and Control packages stay independent.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { compileFragment } from './_load-fragment.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const read = (path) => readFileSync(resolve(here, '../../../src', path), 'utf8');
const control = (name) => read('Kuestenlogik.Bowire.Control/wwwroot/js/' + name);

// The hook as helpers.js declares it: everything from its declaration to the end of the file.
const helpers = read('Kuestenlogik.Bowire/wwwroot/js/helpers.js');
const hook = helpers.slice(helpers.indexOf('    var bowireAssistantContextProviders;'));

const load = compileFragment(
    '../../../src/Kuestenlogik.Bowire.Control/wwwroot/js/control-rail.js',
    ['el', 'render', 'fetch', 'config', 'bowireOpenOperate', 'workspaceParam', 'document', 'window', 'serverUrls'],
    hook + '\n' + ['control-reach.js', 'control-assistant.js'].map(control).join('\n') + `
    return {
        state: function () { return bowireControl; },
        sections: bowireAssistantContextSections,
        register: bowireRegisterAssistantContext,
    };
`);

function rig() {
    return load({
        el: () => ({}),
        render: () => {},
        fetch: async () => ({ ok: true, status: 200, json: async () => ({}) }),
        config: { prefix: '' },
        bowireOpenOperate: () => ({}),
        workspaceParam: () => '',
        document: { getElementById: () => null },
        window: { __bowireRailRenderers: {}, __bowireRailLeave: {} },
        serverUrls: ['onboardapi://twin'],
    });
}

function drone(api) {
    const s = api.state();
    s.loaded = true;
    s.source = 'onboardapi/drone';
    s.serverUrl = 'onboardapi://twin';
    s.elements = [{ id: 'left', kind: 'stick_spring' }, { id: 'altitude', kind: 'kuestenlogik.altimeter' },
        { id: 'map', kind: 'kuestenlogik.map' }];
    s.readings = {
        altitude: { value: 155.28406981479543 },
        map: { values: { latitude: 47.01999999945064, longitude: 8.33999999815648, heading: undefined } },
    };
    return s;
}

const section = (api) => {
    const all = api.sections();
    assert.equal(all.length, 1);
    assert.equal(all[0].title, 'Control rail');
    return all[0].lines.join('\n');
};

test('the rail tells the assistant the preset on screen, its target and how the tools reach it', () => {
    const api = rig();
    drone(api);
    const text = section(api);
    assert.match(text, /open on the preset "onboardapi\/drone", operating the target onboardapi:\/\/twin\./);
    assert.match(text, /This tab is not in control; the user is preparing the cockpit\./);
    assert.match(text, /never ask the user to open Bowire/);
    assert.match(text, /bowire_control_\* tools with url "onboardapi:\/\/twin" and preset "onboardapi\/drone"/);
});

test('a saved cockpit is named as the cockpit the tools take', () => {
    const api = rig();
    const s = drone(api);
    s.source = 'cockpit:Drone at the lake';
    const text = section(api);
    assert.match(text, /open on the cockpit "Drone at the lake"/);
    assert.match(text, /url "onboardapi:\/\/twin" and cockpit "Drone at the lake"/);
});

test('the readings go along, numbers to six decimals, unknown values left out', () => {
    const api = rig();
    drone(api);
    const text = section(api);
    assert.match(text, /  - altitude: 155\.28407/);
    assert.match(text, /  - map: latitude 47\.02, longitude 8\.34$/m);
    assert.doesNotMatch(text, /heading/);
    assert.doesNotMatch(text, /  - left:/);
});

test('who is in control: this tab, the user elsewhere, or someone else', () => {
    const api = rig();
    const s = drone(api);
    s.inControl = true;
    s.sessionId = 'tab';
    s.operators = [{ sessionId: 'tab', sameUser: true }];
    assert.match(section(api), /This tab is in control of the target/);
    assert.doesNotMatch(section(api), /Another/);

    s.inControl = false;
    s.mode = 'watch';
    s.operators = [{ sessionId: 'tab-2', sameUser: true }];
    const mine = section(api);
    assert.match(mine, /the user is watching the instruments/);
    assert.match(mine, /Another session of this user is in control, in another tab or from the CLI or MCP/);

    // #1241: the assistant's own session, which the user can take over at any moment.
    s.operators = [{ sessionId: 'assistant', sameUser: true, assistant: true }];
    assert.match(section(api), /Your own session \(opened with bowire_control_open\) is in control/);
    assert.match(section(api), /its next call says the user took over/);

    s.operators = [{ sessionId: 'someone', sameUser: false }];
    assert.match(section(api), /Another operator is in control of the target\./);
});

test('a flown route says its waypoint and the distance to go; an unreachable target says why', () => {
    const api = rig();
    const s = drone(api);
    s.routes = { map: { state: 'flying', active: 0, distanceM: 412.6, reason: '' } };
    s.reach = { target: 'unreachable', reason: 'no DDS participant', services: {} };
    const text = section(api);
    assert.match(text, /  - map: flying, waypoint 1, 413 m to go/);
    assert.match(text, /The target is not reachable: no DDS participant\./);
});

test('with no cockpit on screen the rail says nothing', () => {
    const api = rig();
    api.state().source = '';
    assert.deepEqual(api.sections(), []);
    api.state().source = '__empty';
    assert.deepEqual(api.sections(), []);
});

test('a provider that throws or has nothing leaves only its own section out', () => {
    const api = rig();
    drone(api);
    api.register(() => { throw new Error('broken'); });
    api.register(() => null);
    api.register(() => ({ title: 'Recordings', lines: ['2 recordings'] }));
    api.register('not a function');
    assert.deepEqual(api.sections().map((s) => s.title), ['Control rail', 'Recordings']);
});
