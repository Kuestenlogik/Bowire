// #1095 — a recorded stream step offers its frames to the response pane, and
// they keep the time they were recorded at.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const appended = `
    return { count: recordedFrameCount, start: recordedStepStart };
`;

const load = compileFragment(
    '../../../src/Kuestenlogik.Bowire.Recordings/wwwroot/js/recording.js',
    ['window', 'config', 'fetch', 'localStorage', 'EventSource'],
    appended,
);

function api() {
    return load({
        window: {},
        config: { prefix: '' },
        fetch: () => Promise.reject(new Error('no fetch')),
        localStorage: { getItem: () => null, setItem: () => {} },
        EventSource: undefined,
    });
}

test('only a step that recorded frames offers them', () => {
    const a = api();

    assert.equal(a.count({ receivedMessages: [{}, {}, {}] }), 3);
    assert.equal(a.count({ response: '{}' }), 0);
    assert.equal(a.count(null), 0);
});

test('a captured step starts at its own wall-clock time', () => {
    const a = api();

    assert.equal(a.start({ createdAt: 1 }, { capturedAt: 1795600123456 }), 1795600123456);
});

test('a hand-written step counts its offset from the recording', () => {
    const a = api();

    assert.equal(a.start({ createdAt: 1795600000000 }, { capturedAt: 150 }), 1795600000150);
    assert.equal(a.start({ createdAt: 1795600000000 }, {}), 1795600000000);
});
