// #1194 — the flight instruments: what each shows for its values, its off
// flag when there are none, and that it registers with the control panel as
// element kinds of an extension (#1193).

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const SRC = '../../../src/Kuestenlogik.Bowire.Control.Instruments/wwwroot/js/flight-instruments.js';

function svgNode(tag) {
    return {
        tag, attrs: {}, children: [], textContent: '',
        setAttribute(k, v) { this.attrs[k] = v; },
        getAttribute(k) { return this.attrs[k] ?? null; },
        appendChild(c) { this.children.push(c); return c; },
        removeChild(c) { this.children.splice(this.children.indexOf(c), 1); return c; },
        get firstChild() { return this.children[0] || null; },
    };
}

function boot() {
    const kinds = {};
    const window = {
        BowireExtensions: {
            registerControlElement: (def) => { kinds[def.kind] = def; },
            t: (key) => 'T:' + key,
        },
    };
    const document = { createElementNS: (ns, tag) => svgNode(tag) };
    compileFragment(SRC, ['window', 'document'], '')({ window, document });
    return kinds;
}

const ctx = (values, feeds, extra) => Object.assign({ element: { id: 'x' }, values, feeds: feeds || {}, error: '' }, extra || {});
const near = (a, b) => assert.ok(Math.abs(a - b) < 1e-6, `${a} is not ${b}`);

test('every instrument registers as an element kind with the values its feeds fill', () => {
    const kinds = boot();
    assert.deepEqual(Object.keys(kinds), ['kuestenlogik.attitude', 'kuestenlogik.altimeter', 'kuestenlogik.heading',
        'kuestenlogik.speed', 'kuestenlogik.vertical-speed',
        'kuestenlogik.speed-tape', 'kuestenlogik.altitude-tape', 'kuestenlogik.vertical-speed-scale', 'kuestenlogik.horizon',
        'kuestenlogik.heading-tape', 'kuestenlogik.camera-azimuth', 'kuestenlogik.camera-elevation']);
    assert.deepEqual(kinds['kuestenlogik.attitude'].values, ['roll', 'pitch']);
    assert.deepEqual(kinds['kuestenlogik.vertical-speed'].values, ['climb']);
    assert.equal(kinds['kuestenlogik.altimeter'].label, 'T:control.instrument.altimeter', 'its name is translated when shown');
});

test('the attitude indicator turns the horizon against the roll and moves it with the pitch', () => {
    const face = boot()['kuestenlogik.attitude'].face;
    const f = face(ctx({ roll: 15, pitch: 5 }));
    assert.equal(f.off, false);
    assert.equal(f.rotation, -15);
    assert.equal(f.offset, 10);
    assert.equal(face(ctx({ roll: 0, pitch: 80 })).offset, 60, 'beyond the ladder the horizon stops');
});

test('an instrument without a value shows its off flag, not a needle at rest', () => {
    const kinds = boot();
    assert.equal(kinds['kuestenlogik.attitude'].face(ctx({ roll: 3, pitch: undefined })).off, true);
    assert.equal(kinds['kuestenlogik.altimeter'].face(ctx({ altitude: undefined })).off, true);
    assert.equal(kinds['kuestenlogik.heading'].face(ctx({ heading: 90 }, {}, { ended: true })).off, true, 'its stream ended');
    assert.equal(kinds['kuestenlogik.speed'].face(ctx({ speed: 3 }, {}, { error: 'UNAVAILABLE' })).off, true, 'its stream failed');
});

test('the altimeter: the long needle turns once a thousand, the short once ten thousand', () => {
    const face = boot()['kuestenlogik.altimeter'].face;
    const f = face(ctx({ altitude: 1234 }));
    near(f.hundreds, 234 / 1000 * 360);
    near(f.thousands, 1234 / 10000 * 360);
    assert.equal(f.text, '1234');
    assert.equal(f.unit, 'm');
    const feet = face(ctx({ altitude: 100 }, { altitude: { unit: 'ft' } }));
    assert.equal(feet.text, '328');
    assert.equal(feet.unit, 'ft');
    near(face(ctx({ altitude: -100 })).hundreds, 324);
});

test('the heading indicator turns the card against the heading, and reads it in three digits', () => {
    const face = boot()['kuestenlogik.heading'].face;
    assert.equal(face(ctx({ heading: 90 })).rotation, -90);
    assert.equal(face(ctx({ heading: 370 })).text, '010°');
    assert.equal(face(ctx({ heading: -10 })).text, '350°');
    assert.equal(face(ctx({ heading: 359.7 })).text, '000°');
});

test('the speed indicator shows the unit the feed asks for, within its scale', () => {
    const face = boot()['kuestenlogik.speed'].face;
    const knots = face(ctx({ speed: 10 }, { speed: { unit: 'kn' } }));
    assert.equal(knots.text, '19.4');
    assert.equal(knots.unit, 'kn');
    assert.equal(face(ctx({ speed: 0 })).angle, -150);
    assert.equal(face(ctx({ speed: 500 })).angle, 150, 'beyond the scale the needle stops');
    assert.equal(face(ctx({ speed: 10 }, { speed: { unit: 'm/s', max: 20 } })).angle, 0, 'a feed\'s max is the scale\'s end');
});

test('the vertical speed indicator rests at nine o\'clock and swings up for a climb', () => {
    const face = boot()['kuestenlogik.vertical-speed'].face;
    assert.equal(face(ctx({ climb: 0 })).angle, -90);
    assert.equal(face(ctx({ climb: 10 })).angle, 85);
    assert.equal(face(ctx({ climb: -50 })).angle, -265);
    assert.equal(face(ctx({ climb: 2.5 })).text, '+2.5');
    assert.equal(face(ctx({ climb: 1 }, { climb: { unit: 'ft/min' } })).text, '+196.9');
});

test('an instrument is drawn once and moved in place as values arrive', () => {
    const kind = boot()['kuestenlogik.attitude'];
    const node = kind.render(ctx({ roll: undefined, pitch: undefined }));
    assert.equal(node.tag, 'svg');
    const find = (n, pred) => (pred(n) ? n : n.children.map((c) => find(c, pred)).find(Boolean) || null);
    const flag = find(node, (n) => n.attrs.class === 'bowire-fi-off');
    assert.equal(flag.attrs.display, 'inline');
    kind.update(node, ctx({ roll: 20, pitch: 0 }));
    assert.equal(flag.attrs.display, 'none');
    assert.ok(find(node, (n) => String(n.attrs.transform || '').startsWith('rotate(-20)')), 'the horizon turned');
});

// ---- #1289: modern instruments — tapes, scales, a horizon, camera dials ----

const withSettings = (values, settings, feeds, extra) =>
    Object.assign(ctx(values, feeds, extra), { element: { id: 'x', settings: settings || {} } });

test('the modern instruments register with the values and settings they read', () => {
    const kinds = boot();
    assert.deepEqual(kinds['kuestenlogik.horizon'].values, ['roll', 'pitch']);
    assert.deepEqual(kinds['kuestenlogik.heading-tape'].values, ['heading', 'bearing']);
    assert.deepEqual(kinds['kuestenlogik.camera-elevation'].values, ['elevation']);
    assert.deepEqual(kinds['kuestenlogik.speed-tape'].settings.map((d) => d.name), ['step', 'scale', 'compact']);
    assert.deepEqual(kinds['kuestenlogik.camera-elevation'].settings.map((d) => [d.name, d.default]), [['min', -90], ['max', 20], ['compact', false]]);
    assert.equal(kinds['kuestenlogik.speed-tape'].settings[0].label, 'T:control.instrument.setting.step', 'a setting\'s name is translated');
    assert.equal(kinds['kuestenlogik.heading-tape'].label, 'T:control.instrument.headingTape');
    for (const k of Object.values(kinds)) assert.ok(Array.isArray(k.settings));
});

test('a tape puts a higher value above the readout box, at the scale the settings give', () => {
    const face = boot()['kuestenlogik.altitude-tape'].face;
    const f = face(withSettings({ altitude: 100 }, { step: '20', scale: '2' }));
    assert.equal(f.text, '100');
    assert.equal(f.unit, 'm');
    const at = (v) => f.ticks.find((t) => t.value === v);
    assert.equal(at(120).y, -40, '20 m above at 2 px/m');
    assert.equal(at(80).y, 40);
    assert.equal(at(110).major, false, 'half a step is a minor tick');
    assert.equal(at(140).label, '140');
    assert.ok(f.ticks.every((t) => Math.abs(t.y) <= 110), 'only what fits the tape');
    const feet = face(withSettings({ altitude: 100 }, {}, { altitude: { unit: 'ft' } }));
    assert.equal(feet.text, '328');
    assert.equal(feet.unit, 'ft');
});

test('a tape hides labels too close to its readout box, so the value stays legible', () => {
    const face = boot()['kuestenlogik.altitude-tape'].face;
    const f = face(withSettings({ altitude: 104 }, { step: '10', scale: '2' }));
    const at = (v) => f.ticks.find((t) => t.value === v);
    assert.equal(at(100).label, '', '8 px from the box: hidden');
    assert.equal(at(110).label, '', '12 px: still inside the clearance');
    assert.equal(at(120).label, '120', '32 px: shown');
    assert.equal(at(90).label, '90');
});

test('the speed tape stops at zero and reads in the feed\'s unit', () => {
    const face = boot()['kuestenlogik.speed-tape'].face;
    const f = face(withSettings({ speed: 2 }, { step: '5', scale: '4' }));
    assert.ok(f.ticks.length > 0);
    assert.ok(f.ticks.every((t) => t.value >= 0), 'no tape below zero');
    const kmh = face(withSettings({ speed: 10 }, {}, { speed: { unit: 'km/h' } }));
    assert.equal(kmh.text, '36');
    assert.equal(kmh.unit, 'km/h');
});

test('the vertical speed bar grows from zero and stops at the end of the scale; the number tells the true value', () => {
    const face = boot()['kuestenlogik.vertical-speed-scale'].face;
    assert.equal(face(withSettings({ climb: 2.5 })).fraction, 0.5, 'default range ±5 m/s');
    const far = face(withSettings({ climb: 12 }, { range: '5' }));
    assert.equal(far.fraction, 1);
    assert.equal(far.text, '+12');
    assert.equal(face(withSettings({ climb: -20 }, { range: '10' })).fraction, -1);
    assert.equal(face(withSettings({ climb: -1 }, { range: '10' })).text, '-1');
    assert.equal(face(withSettings({ climb: 1 }, {}, { climb: { unit: 'ft/min' } })).range, 1000);
});

test('the horizon rolls against the roll and moves with the pitch, by the field of view when one is set', () => {
    const face = boot()['kuestenlogik.horizon'].face;
    const plain = face(withSettings({ roll: 10, pitch: 5 }));
    assert.equal(plain.rotation, -10);
    assert.equal(plain.offset, 10, '2 px per degree without a field of view');
    const camera = face(withSettings({ roll: 0, pitch: 10 }, { fov: '40' }));
    assert.equal(camera.offset, 40, '160 px high over 40° is 4 px per degree');
    const compact = face(withSettings({ roll: 0, pitch: 10 }, { fov: '40', compact: 'true' }));
    assert.equal(compact.offset, 25, 'the compact horizon is 100 px high');
    assert.equal(compact.compact, true);
    assert.equal(face(withSettings({ roll: 0, pitch: 10 }, { fov: 'wide' })).offset, 20, 'a setting that is no number falls back');
});

test('the heading tape reads the heading, hides labels at its box, and pins a bearing outside the span to the edge', () => {
    const face = boot()['kuestenlogik.heading-tape'].face;
    const f = face(withSettings({ heading: 340 }));
    assert.equal(f.text, '340');
    const north = f.ticks.find((t) => t.label === 'N');
    assert.equal(north.x, 80, '20° right of the nose at 4 px per degree (240 px over 60°)');
    assert.equal(f.ticks.find((t) => t.x === 0).label, '', 'no label under the readout box');
    assert.equal(face(withSettings({ heading: 355 })).ticks.find((t) => t.x === 20).label, '', 'N 5° off sits inside the box\'s clearance');
    assert.equal(f.bearing, null, 'no bearing without a value');
    const cam = face(withSettings({ heading: 90, bearing: 100 }));
    assert.deepEqual(cam.bearing, { x: 40, beyond: false });
    const behind = face(withSettings({ heading: 90, bearing: 270 }));
    assert.equal(behind.bearing.beyond, true);
    assert.equal(Math.abs(behind.bearing.x), 120);
    const wide = face(withSettings({ heading: 0 }, { span: '180' }));
    assert.ok(wide.ticks.filter((t) => t.label).every((t) => ['N', 'E', 'W', '3', '6', '30', '33'].includes(t.label)), 'labels every 30° on a wide span');
});

test('the camera dials read azimuth and elevation, the elevation clamped to its arc', () => {
    const kinds = boot();
    const az = kinds['kuestenlogik.camera-azimuth'].face;
    assert.equal(az(withSettings({ azimuth: 270 })).angle, -90);
    assert.equal(az(withSettings({ azimuth: 45 })).text, '+45°');
    const el = kinds['kuestenlogik.camera-elevation'].face;
    assert.equal(el(withSettings({ elevation: -30 })).angle, -30);
    assert.equal(el(withSettings({ elevation: -120 })).angle, -90, 'below the arc it stops');
    assert.equal(el(withSettings({ elevation: -120 })).text, '-120°', 'the number tells the true value');
    assert.equal(el(withSettings({ elevation: 30 }, { min: '-45', max: '10' })).angle, 10);
    assert.equal(el(withSettings({ elevation: 0 }, { min: '5', max: '-5' })).min, -90, 'an arc upside down falls back');
});

test('a modern instrument without a value, or whose feed ended or failed, is greyed out', () => {
    const kinds = boot();
    assert.equal(kinds['kuestenlogik.speed-tape'].face(withSettings({ speed: undefined })).off, true);
    assert.equal(kinds['kuestenlogik.horizon'].face(withSettings({ roll: 1, pitch: 2 }, {}, {}, { ended: true })).off, true);
    assert.equal(kinds['kuestenlogik.camera-azimuth'].face(withSettings({ azimuth: 3 }, {}, {}, { error: 'UNAVAILABLE' })).off, true);
    const kind = kinds['kuestenlogik.altitude-tape'];
    const node = kind.render(withSettings({ altitude: undefined }));
    assert.match(node.attrs.class, /bowire-fm-is-off/);
    kind.update(node, withSettings({ altitude: 50 }));
    assert.doesNotMatch(node.attrs.class, /bowire-fm-is-off/);
});

test('every modern instrument draws, at its own size when compact, and moves in place', () => {
    const kinds = boot();
    const find = (n, pred) => (pred(n) ? n : n.children.map((c) => find(c, pred)).find(Boolean) || null);
    const values = { speed: 5, altitude: 120, climb: 1, roll: 10, pitch: 3, heading: 45, bearing: 60, azimuth: 30, elevation: -20 };
    for (const name of ['speed-tape', 'altitude-tape', 'vertical-speed-scale', 'horizon', 'heading-tape', 'camera-azimuth', 'camera-elevation']) {
        const kind = kinds['kuestenlogik.' + name];
        const full = kind.render(withSettings(values));
        const small = kind.render(withSettings(values, { compact: 'true' }));
        assert.equal(full.tag, 'svg', name);
        assert.match(full.attrs.class, new RegExp('bowire-fm-' + name), name);
        assert.match(small.attrs.class, /bowire-fm-compact/, name);
        assert.ok(Number(small.attrs.height) < Number(full.attrs.height) || Number(small.attrs.width) < Number(full.attrs.width), name + ' is smaller');
        kind.update(full, withSettings({ ...values, altitude: 300, heading: 200 }));
    }
    const tape = kinds['kuestenlogik.altitude-tape'].render(withSettings({ altitude: 100 }, { step: '20', scale: '1' }));
    assert.ok(find(tape, (n) => n.tag === 'text' && n.textContent === '140'), 'a tape labels its steps');
    assert.ok(find(tape, (n) => n.tag === 'text' && n.textContent === '100'), 'and reads the value in its box');
    const horizon = kinds['kuestenlogik.horizon'].render(withSettings({ roll: 15, pitch: 0 }));
    assert.ok(find(horizon, (n) => String(n.attrs.transform || '').startsWith('rotate(-15)')), 'the horizon rolled');
});
