// #1185 — the control panel's input math: dead zone, scaling onto a binding's
// range, and the rate limit that sends at most one change per interval while
// the last value always gets out. The clock is injected; nothing waits.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const load = compileFragment(
    '../../../src/Kuestenlogik.Bowire.Control/wwwroot/js/control-input.js',
    [],
    `
    return {
        deadZone: bowireControlDeadZone,
        scale: bowireControlScale,
        scaleUnit: bowireControlScaleUnit,
        limiter: bowireControlLimiter,
    };
`);
const api = load();
const close = (actual, expected) => assert.ok(Math.abs(actual - expected) < 1e-9, `${actual} != ${expected}`);

test('dead zone: inside the zone is zero, outside keeps the full range', () => {
    assert.equal(api.deadZone(0.05, 0.1), 0);
    assert.equal(api.deadZone(-0.1, 0.1), 0);
    close(api.deadZone(0.55, 0.1), 0.5);
    close(api.deadZone(-0.55, 0.1), -0.5);
    assert.equal(api.deadZone(1, 0.1), 1);
    assert.equal(api.deadZone(-1, 0.1), -1);
    assert.equal(api.deadZone(0.3, 0), 0.3);
});

test('scale maps -1..1 onto the binding range', () => {
    assert.equal(api.scale(-1, 0, 7), 0);
    assert.equal(api.scale(0, 0, 7), 3.5);
    assert.equal(api.scale(1, 0, 7), 7);
    assert.equal(api.scale(0.5, -1, 1), 0.5);
});

test('a slider maps 0..1 onto the binding range', () => {
    assert.equal(api.scaleUnit(0, 0, 7), 0);
    assert.equal(api.scaleUnit(1, 0, 7), 7);
    assert.equal(api.scaleUnit(0.5, 2, 4), 3);
});

test('the limiter lets one change through per interval and keeps the last for flush', () => {
    let now = 1000;
    const limit = api.limiter(50, () => now);

    assert.equal(limit.offer(0.1), 0.1);
    now += 10;
    assert.equal(limit.offer(0.2), null);
    now += 10;
    assert.equal(limit.offer(0.3), null);
    assert.equal(limit.flush(), 0.3);
    assert.equal(limit.flush(), null);
    now += 50;
    assert.equal(limit.offer(0.4), 0.4);
});

test('the limiter sends nothing for a value that did not change', () => {
    let now = 0;
    const limit = api.limiter(50, () => now);
    assert.equal(limit.offer(0.5), 0.5);
    now += 100;
    assert.equal(limit.offer(0.5), null);
    assert.equal(limit.flush(), null);
    limit.reset();
    assert.equal(limit.offer(0.5), 0.5);
});
