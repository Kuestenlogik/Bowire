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
        'kuestenlogik.speed', 'kuestenlogik.vertical-speed']);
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
