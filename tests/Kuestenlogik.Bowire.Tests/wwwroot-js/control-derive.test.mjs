// #1193 — what a feed derives from what it reads: a value's rate, and the
// ground speed and course from successive positions. Times are the host's
// receive times, so a recorded stream derives the same every run.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { compileFragment } from './_load-fragment.mjs';

const load = compileFragment(
    '../../../src/Kuestenlogik.Bowire.Control/wwwroot/js/control-derive.js',
    [],
    'return { derive: bowireControlDerive, window: BOWIRE_CONTROL_DERIVE_WINDOW_MS };');
const api = load({});

// Feed a list of samples through one derivation; the values it shows after each.
function run(derive, samples) {
    let state = null;
    return samples.map((sample) => {
        const out = api.derive(derive, state, sample);
        state = out.state;
        return out.value;
    });
}

const near = (actual, expected, tolerance) =>
    assert.ok(Math.abs(actual - expected) <= tolerance, `${actual} is not within ${tolerance} of ${expected}`);

test('a feed without a derivation shows what it reads', () => {
    assert.deepEqual(run('', [{ at: 0, value: 70 }, { at: 10, value: 71 }]), [70, 71]);
});

test('a rate is the change per second, taken once a window of time has passed', () => {
    const w = api.window;
    const shown = run('rate', [{ at: 0, value: 100 }, { at: w / 2, value: 101 }, { at: w, value: 102 }, { at: 2 * w, value: 102 }]);
    assert.equal(shown[0], undefined);           // one sample is no rate yet
    assert.equal(shown[1], undefined);           // too soon: it would jitter at 60 messages a second
    near(shown[2], 2 / (w / 1000), 1e-9);         // 2 up over one window
    assert.equal(shown[3], 0);                    // level since
});

test('between windows a rate keeps showing the last one taken', () => {
    const w = api.window;
    const shown = run('rate', [{ at: 0, value: 0 }, { at: w, value: 5 }, { at: w + 1, value: 9 }]);
    assert.equal(shown[2], shown[1]);
});

test('a sample older than the one before is left out', () => {
    const w = api.window;
    const shown = run('rate', [{ at: 0, value: 0 }, { at: w, value: 5 }, { at: w / 2, value: 100 }, { at: 2 * w, value: 10 }]);
    assert.equal(shown[2], shown[1]);
    near(shown[3], 5 / (w / 1000), 1e-9);
});

test('a value that is not a number derives nothing', () => {
    const w = api.window;
    assert.deepEqual(run('rate', [{ at: 0, value: 'x' }, { at: w, value: 'y' }]), [undefined, undefined]);
});

// One second of latitude on the equator is 1/3600 degree: 30.87 m on the mean earth.
const metresPerDegree = 6371008.8 * Math.PI / 180;

test('a ground speed is the distance over ground per second', () => {
    const w = api.window;
    const shown = run('ground_speed', [{ at: 0, lat: 0, lon: 0 }, { at: w, lat: 0, lon: 10 / metresPerDegree }]);
    assert.equal(shown[0], undefined);
    near(shown[1], 10 / (w / 1000), 1e-6);
});

test('a course is the direction of travel, degrees clockwise from north', () => {
    const w = api.window;
    const step = 10 / metresPerDegree;
    near(run('course', [{ at: 0, lat: 0, lon: 0 }, { at: w, lat: step, lon: 0 }])[1], 0, 1e-6);
    near(run('course', [{ at: 0, lat: 0, lon: 0 }, { at: w, lat: 0, lon: step }])[1], 90, 1e-6);
    near(run('course', [{ at: 0, lat: 0, lon: 0 }, { at: w, lat: -step, lon: 0 }])[1], 180, 1e-6);
    near(run('course', [{ at: 0, lat: 0, lon: 0 }, { at: w, lat: 0, lon: -step }])[1], 270, 1e-6);
});

test('hovering keeps the last course: a standing drone has no direction', () => {
    const w = api.window;
    const step = 10 / metresPerDegree;
    const shown = run('course', [{ at: 0, lat: 0, lon: 0 }, { at: w, lat: 0, lon: step }, { at: 2 * w, lat: 0, lon: step }]);
    near(shown[2], 90, 1e-6);
});

// #1228 — the cases the server's FeedDerivation is held to as well, so a
// session the server holds shows what the panel would.
const shared = JSON.parse(readFileSync(resolve(dirname(fileURLToPath(import.meta.url)), '../Fixtures/control/derive-cases.json'), 'utf8')).derive;
for (const c of shared) {
    test(`shared case: ${c.name}`, () => {
        const shown = run(c.derive, c.samples);
        c.expect.forEach((want, i) => {
            if (want === null) assert.equal(shown[i], undefined, `sample ${i}`);
            else near(shown[i], want, c.tolerance ?? 1e-9);
        });
    });
}
