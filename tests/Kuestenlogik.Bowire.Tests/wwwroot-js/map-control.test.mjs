// #1195 — the vehicle on a map, as a control panel element.
//
// The Map package registers the element kind `kuestenlogik.map` with the
// control panel (#1193): latitude, longitude and an optional heading, each
// from a feed. The element draws the vehicle's marker, keeps its track for
// the configured time, follows it until the user pans, and greys the marker
// out when the stream ended or failed. These tests drive the real bundle
// with a MapLibre stub.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment, t } from './_load-fragment.mjs';

const SRC = '../../../src/Kuestenlogik.Bowire.Map/wwwroot/js/widgets/map.js';

function makeElement(tag) {
    const node = {
        tagName: String(tag || 'div').toUpperCase(),
        style: {}, dataset: {}, children: [], parentNode: null, attributes: {},
        textContent: '', className: '', hidden: false, type: '', title: '',
        listeners: {},
        appendChild(c) { this.children.push(c); c.parentNode = this; return c; },
        removeChild(c) {
            const i = this.children.indexOf(c);
            if (i >= 0) this.children.splice(i, 1);
            c.parentNode = null; return c;
        },
        setAttribute(k, v) { this.attributes[k] = String(v); },
        getAttribute(k) { return this.attributes[k]; },
        addEventListener(e, cb) { (this.listeners[e] = this.listeners[e] || []).push(cb); },
        click() { (this.listeners.click || []).forEach((cb) => cb({ preventDefault() {} })); },
        querySelectorAll() { return []; },
    };
    node.classList = {
        add: (c) => { if (!node.className.split(' ').includes(c)) node.className = (node.className + ' ' + c).trim(); },
        remove: (c) => { node.className = node.className.split(' ').filter((x) => x && x !== c).join(' '); },
        toggle: (c, on) => (on ? node.classList.add(c) : node.classList.remove(c)),
        contains: (c) => node.className.split(' ').includes(c),
    };
    return node;
}

function makeDocument() {
    return {
        head: makeElement('head'), currentScript: null,
        createElement: makeElement,
        getElementById() { return null; },
        querySelectorAll() { return []; },
        addEventListener() {}, removeEventListener() {},
        documentElement: { getAttribute() { return 'dark'; } },
    };
}

function makeMapLibre(rec) {
    function Map_(options) {
        rec.maps++;
        rec.options = options;
        const handlers = {};
        const self = {
            on(evt, cb) { (handlers[evt] = handlers[evt] || []).push(cb); },
            fire(evt) { (handlers[evt] || []).forEach((cb) => cb({})); },
            addControl() {},
            addSource(id, spec) { rec.sources[id] = spec.data; },
            addLayer(spec) { rec.layers.push(spec); },
            getSource(id) { return id in rec.sources ? { setData(d) { rec.draws++; rec.sources[id] = d; } } : null; },
            jumpTo(o) { rec.jumps.push(o.center); rec.zooms.push(o.zoom); },
            resize() {}, remove() { rec.removed++; },
        };
        rec.map = self;
        setTimeout(() => self.fire('load'), 0);
        return self;
    }
    function Marker(opts) {
        rec.marker = { element: opts.element, at: null, rotation: null, added: false };
        const m = {
            setLngLat(ll) { rec.marker.at = ll; return m; },
            setRotation(r) { rec.marker.rotation = r; return m; },
            addTo() { rec.marker.added = true; return m; },
            remove() {},
        };
        return m;
    }
    return {
        Map: Map_, Marker,
        NavigationControl: function () { return {}; },
        LngLatBounds: function () { return { extend() { return this; } }; },
    };
}

const settle = async (n = 4) => {
    for (let i = 0; i < n; i++) await new Promise((r) => setTimeout(r, 0));
};

function load({ trackSeconds, frames } = {}) {
    const rec = { draws: 0, zooms: [], maps: 0, sources: {}, layers: [], jumps: [], removed: 0, marker: null, map: null, options: null };
    const kinds = {};
    const win = {
        __BOWIRE_CONFIG__: { mapBasemap: 'none', mapTrackSeconds: trackSeconds ?? null },
        maplibregl: makeMapLibre(rec),
        // A test that passes `frames` runs the animation frames itself.
        ...(frames ? { requestAnimationFrame: (cb) => frames.push(cb) } : {}),
        __bowireExtFramework: { register() {}, markBuiltIn() {} },
        BowireExtensions: {
            t,
            registerResponseTreeDecorator() {}, registerResponseTreeMenuContributor() {},
            registerControlElement(def) { kinds[def.kind] = def; },
        },
    };
    compileFragment(SRC, ['window', 'document'], '')({ window: win, document: makeDocument() });
    return { rec, def: kinds['kuestenlogik.map'] };
}

const element = { id: 'map', kind: 'kuestenlogik.map', label: 'Map' };
const ctx = (values, more = {}) => ({ element, values, feeds: {}, error: '', ended: false, at: undefined, ...more });

describe('map control element (#1195)', () => {
    it('registers the kind with latitude, longitude and heading', () => {
        const { def } = load();
        assert.ok(def, 'kuestenlogik.map is registered with the control panel');
        assert.deepEqual([...def.values], ['latitude', 'longitude', 'heading']);
        assert.equal(def.label, t('control.instrument.map'));
    });

    it('draws a preview without loading the map', async () => {
        const { def, rec } = load();
        const node = def.render(ctx({}, { element: { ...element, id: 'gallery.kuestenlogik.map' }, preview: true }));
        await settle();
        assert.equal(rec.maps, 0);
        assert.ok(node.className.includes('bowire-control-map'));
    });

    it('puts the vehicle where the feeds say, turned to its heading, and follows it', async () => {
        const { def, rec } = load();
        const node = def.render(ctx({}));
        await settle();
        assert.equal(rec.maps, 1);
        assert.equal(rec.options.style.layers[0].id, 'background', "the configured basemap 'none' is used");

        def.update(node, ctx({ latitude: 54.1, longitude: 11.2, heading: 90 }, { at: 1000 }));

        assert.deepEqual(rec.marker.at, [11.2, 54.1]);
        assert.equal(rec.marker.rotation, 90);
        assert.ok(rec.marker.added);
        assert.deepEqual(rec.jumps.at(-1), [11.2, 54.1]);
        assert.ok(!rec.marker.element.className.includes('bowire-control-map-off'));
        assert.ok(rec.zooms[0] >= 14, 'the first position zooms in on the vehicle');

        def.update(node, ctx({ latitude: 54.2, longitude: 11.2, heading: 90 }, { at: 1100 }));
        assert.equal(rec.zooms.at(-1), undefined, 'later positions keep the zoom the user chose');
    });

    it('keeps the track for the configured seconds', async () => {
        const { def, rec } = load({ trackSeconds: 2 });
        const node = def.render(ctx({}));
        await settle();
        def.update(node, ctx({ latitude: 54.0, longitude: 11.0 }, { at: 0 }));
        def.update(node, ctx({ latitude: 54.1, longitude: 11.0 }, { at: 1000 }));
        def.update(node, ctx({ latitude: 54.2, longitude: 11.0 }, { at: 2500 }));

        const line = rec.sources['bowire-control-map-track'];
        assert.deepEqual(line.geometry.coordinates, [[11.0, 54.1], [11.0, 54.2]]);
    });

    // #1198 — a twin reports ~110 positions a second: the track keeps only
    // changes of place, a point per 100 ms, and is redrawn once per frame.
    it('adds no point while the vehicle stands still', async () => {
        const { def, rec } = load({ trackSeconds: 10 });
        const node = def.render(ctx({}));
        await settle();
        for (const at of [0, 1000, 2000, 3000]) def.update(node, ctx({ latitude: 54.0, longitude: 11.0 }, { at }));

        assert.deepEqual(rec.sources['bowire-control-map-track'].geometry.coordinates, [[11.0, 54.0]]);
    });

    it('keeps a point per 100 ms of a fast stream, its end at the vehicle', async () => {
        const { def, rec } = load({ trackSeconds: 10 });
        const node = def.render(ctx({}));
        await settle();
        for (let i = 0; i < 50; i++) def.update(node, ctx({ latitude: 54.0 + i * 0.0001, longitude: 11.0 }, { at: i * 10 }));

        const coords = rec.sources['bowire-control-map-track'].geometry.coordinates;
        assert.equal(coords.length, 5);
        assert.deepEqual(coords.at(-1), [11.0, 54.0 + 49 * 0.0001]);
    });

    it('moves the track and the vehicle together, once per frame', async () => {
        const frames = [];
        const { def, rec } = load({ trackSeconds: 10, frames });
        const node = def.render(ctx({}));
        await settle();
        const before = rec.draws;
        for (let i = 0; i < 20; i++) def.update(node, ctx({ latitude: 54.0 + i * 0.001, longitude: 11.0 }, { at: i * 150 }));
        assert.equal(rec.draws, before, 'nothing is drawn between frames');

        frames.splice(0).forEach((cb) => cb());
        assert.equal(rec.draws, before + 1);
        assert.deepEqual(rec.marker.at, [11.0, 54.0 + 19 * 0.001]);
        assert.deepEqual(rec.sources['bowire-control-map-track'].geometry.coordinates.at(-1), rec.marker.at);
    });

    it('draws no track when no track length is configured', async () => {
        const { def, rec } = load();
        const node = def.render(ctx({}));
        await settle();
        def.update(node, ctx({ latitude: 54.0, longitude: 11.0 }, { at: 0 }));
        def.update(node, ctx({ latitude: 54.1, longitude: 11.0 }, { at: 1000 }));

        assert.deepEqual(rec.sources['bowire-control-map-track'].geometry.coordinates, []);
    });

    it('stops following when the user pans, and follows again on request', async () => {
        const { def, rec } = load();
        const node = def.render(ctx({}));
        await settle();
        def.update(node, ctx({ latitude: 54.0, longitude: 11.0 }, { at: 0 }));
        const jumps = rec.jumps.length;

        rec.map.fire('dragstart');
        def.update(node, ctx({ latitude: 54.1, longitude: 11.0 }, { at: 100 }));
        assert.equal(rec.jumps.length, jumps, 'no jump while the user looks elsewhere');

        const follow = node.children.find((c) => c.className.includes('bowire-control-map-follow'));
        assert.ok(follow && !follow.hidden, 'the follow button shows once the map stopped following');
        follow.click();
        assert.deepEqual(rec.jumps.at(-1), [11.0, 54.1]);
        assert.ok(follow.hidden);
    });

    it('greys the vehicle out when the stream ended, and without a position', async () => {
        const { def, rec } = load();
        const node = def.render(ctx({}));
        await settle();
        def.update(node, ctx({ latitude: 54.0, longitude: 11.0 }, { at: 0 }));
        def.update(node, ctx({ latitude: 54.0, longitude: 11.0 }, { at: 100, ended: true }));
        assert.ok(rec.marker.element.className.includes('bowire-control-map-off'));

        def.update(node, ctx({ latitude: 54.0, longitude: 11.0 }, { at: 200 }));
        assert.ok(!rec.marker.element.className.includes('bowire-control-map-off'));
        def.update(node, ctx({ latitude: undefined, longitude: 11.0 }, { at: 300 }));
        assert.ok(rec.marker.element.className.includes('bowire-control-map-off'));
    });

    it('keeps one map per element when the panel draws it again', async () => {
        const { def, rec } = load();
        const first = def.render(ctx({}));
        await settle();
        const second = def.render(ctx({}));
        await settle();
        assert.equal(second, first);
        assert.equal(rec.maps, 1);
    });

    it('takes readings that arrive before the map has loaded', async () => {
        const { def, rec } = load();
        const node = def.render(ctx({}));
        def.update(node, ctx({ latitude: 54.3, longitude: 11.4, heading: 10 }, { at: 0 }));
        await settle();
        assert.deepEqual(rec.marker.at, [11.4, 54.3]);
    });
});
