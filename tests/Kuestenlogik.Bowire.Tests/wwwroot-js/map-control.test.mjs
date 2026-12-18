// #1195 — the vehicle on a map, as a control panel element.
//
// The Map package registers the element kind `kuestenlogik.map` with the
// control panel (#1193): latitude, longitude and an optional heading, each
// from a feed. The element draws the vehicle's marker, keeps its track for
// the configured time, follows it until the user pans, and greys the marker
// out when the stream ended or failed. These tests operation the real bundle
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
            fire(evt, payload) { (handlers[evt] || []).forEach((cb) => cb(payload || {})); },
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
        const r = { element: opts.element, at: null, rotation: null, added: false, draggable: !!opts.draggable, handlers: {}, removed: false };
        rec.marker = r;
        rec.markers.push(r);
        const m = {
            setLngLat(ll) { r.at = ll; return m; },
            getLngLat() { return { lng: r.at[0], lat: r.at[1] }; },
            setRotation(x) { r.rotation = x; return m; },
            setDraggable(d) { r.draggable = d; return m; },
            getElement() { return r.element; },
            on(evt, cb) { (r.handlers[evt] = r.handlers[evt] || []).push(cb); return m; },
            addTo() { r.added = true; return m; },
            remove() { r.removed = true; },
        };
        r.drag = (lng, lat) => { r.at = [lng, lat]; (r.handlers.dragend || []).forEach((cb) => cb({ target: m })); };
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
    const rec = { draws: 0, zooms: [], maps: 0, sources: {}, layers: [], jumps: [], removed: 0, marker: null, markers: [], map: null, options: null };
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

// #1206 — a route on the map: designing, a click sets a waypoint, the
// numbered points can be dragged, and a list under the map removes them;
// the element keeps them, so the cockpit saves them.
describe('route on the map (#1206)', () => {
    const walk = (n, match, out = []) => {
        if (!n || typeof n !== 'object') return out;
        if (match(n)) out.push(n);
        (n.children || []).forEach((c) => walk(c, match, out));
        return out;
    };
    const routeMarkers = (rec) => rec.markers.filter((m) => !m.removed && /bowire-control-map-waypoint/.test(m.element.className));

    it('designing, a click on the map sets a waypoint and asks the panel to draw again; operating, it does not', async () => {
        const { def, rec } = load();
        const el = { ...element, id: 'route-map', waypoints: [] };
        let changed = 0;
        def.render(ctx({}, { element: el, designing: true, changed: () => changed++ }));
        await settle();
        rec.map.fire('click', { lngLat: { lng: 8.31, lat: 47.05 } });
        assert.deepEqual(el.waypoints, [{ latitude: 47.05, longitude: 8.31 }]);
        assert.equal(changed, 1);

        def.render(ctx({}, { element: el, designing: false, changed: () => changed++ }));
        rec.map.fire('click', { lngLat: { lng: 9, lat: 48 } });
        assert.equal(el.waypoints.length, 1);
        assert.equal(changed, 1);
    });

    it('draws the route as a line through numbered points, draggable only while designing', async () => {
        const { def, rec } = load();
        const el = { ...element, id: 'route-map', waypoints: [{ latitude: 47, longitude: 8 }, { latitude: 47.1, longitude: 8.2 }] };
        let changed = 0;
        def.render(ctx({}, { element: el, designing: true, changed: () => changed++ }));
        await settle();

        assert.deepEqual(rec.sources['bowire-control-map-route'].geometry.coordinates, [[8, 47], [8.2, 47.1]]);
        const points = routeMarkers(rec);
        assert.deepEqual(points.map((m) => m.element.textContent), ['1', '2']);
        assert.ok(points.every((m) => m.draggable));

        points[1].drag(8.3, 47.2);
        assert.deepEqual(el.waypoints[1], { latitude: 47.2, longitude: 8.3 });
        assert.equal(changed, 1);
        assert.deepEqual(rec.sources['bowire-control-map-route'].geometry.coordinates[1], [8.3, 47.2]);

        def.render(ctx({}, { element: el, designing: false, changed: () => changed++ }));
        assert.ok(routeMarkers(rec).every((m) => !m.draggable));
    });

    it('designing, a list under the map removes a waypoint; operating, there is no list', async () => {
        const { def, rec } = load();
        const el = { ...element, id: 'route-map', waypoints: [{ latitude: 47, longitude: 8 }, { latitude: 47.1, longitude: 8.2 }] };
        let changed = 0;
        const node = def.render(ctx({}, { element: el, designing: true, changed: () => changed++ }));
        await settle();
        const list = walk(node, (n) => /bowire-control-map-waypoints/.test(n.className || ''))[0];
        assert.ok(list && !list.hidden, 'a list while designing');
        const removes = walk(list, (n) => n.tagName === 'BUTTON');
        assert.equal(removes.length, 2);

        removes[0].click();
        assert.deepEqual(el.waypoints, [{ latitude: 47.1, longitude: 8.2 }]);
        assert.equal(changed, 1);
        assert.equal(routeMarkers(rec).length, 1);
        assert.equal(routeMarkers(rec)[0].element.textContent, '1');

        def.render(ctx({}, { element: el, designing: false, changed: () => changed++ }));
        assert.equal(list.hidden, true);
    });
});

describe('flying the route (#1207)', () => {
    const walk = (n, match, out = []) => {
        if (!n || typeof n !== 'object') return out;
        if (match(n)) out.push(n);
        (n.children || []).forEach((c) => walk(c, match, out));
        return out;
    };
    const routeMarkers = (rec) => rec.markers.filter((m) => !m.removed && /bowire-control-map-waypoint/.test(m.element.className));
    const route = (calls, state, more = {}) => ({
        state, active: 1, distanceM: 35.4, reason: '', text: state ? 'text:' + state : '', problem: '',
        fly: () => calls.push('fly'), pause: () => calls.push('pause'), resume: () => calls.push('resume'), abort: () => calls.push('abort'),
        ...more,
    });
    const waypoints = () => [{ latitude: 47, longitude: 8 }, { latitude: 47.1, longitude: 8.2 }];

    it('operating, a bar on the map says how the route goes and offers what fits its state', async () => {
        const { def } = load();
        const el = { ...element, id: 'fly-map', waypoints: waypoints() };
        const calls = [];
        const node = def.render(ctx({}, { element: el, route: route(calls, '') }));
        await settle();
        const bar = walk(node, (n) => /bowire-control-map-route-bar/.test(n.className || ''))[0];
        const shown = () => walk(bar, (n) => n.tagName === 'BUTTON' && !n.hidden).map((b) => b.textContent);
        const text = () => walk(bar, (n) => /bowire-control-map-route-text/.test(n.className || ''))[0].textContent;

        assert.ok(bar && !bar.hidden, 'a bar while operating');
        assert.deepEqual(shown(), [t('control.route.fly')]);
        walk(bar, (n) => n.tagName === 'BUTTON' && !n.hidden)[0].click();
        assert.deepEqual(calls, ['fly']);

        def.render(ctx({}, { element: el, route: route(calls, 'flying') }));
        assert.deepEqual(shown(), [t('control.route.pause'), t('control.route.abort')]);
        assert.equal(text(), 'text:flying');

        def.render(ctx({}, { element: el, route: route(calls, 'paused') }));
        assert.deepEqual(shown(), [t('control.route.resume'), t('control.route.abort')]);

        def.render(ctx({}, { element: el, route: route(calls, 'done', { problem: 'arm first' }) }));
        const fly = walk(bar, (n) => n.tagName === 'BUTTON' && !n.hidden)[0];
        assert.equal(fly.disabled, true, 'a route that cannot be flown cannot be started');
        assert.equal(fly.title, 'arm first');

        def.render(ctx({}, { element: el, designing: true, route: route(calls, '') }));
        assert.equal(bar.hidden, true, 'designing, there is no bar');
    });

    it('a mission is the target\'s: the bar offers abort, never pause (#1208)', async () => {
        const { def } = load();
        const el = { ...element, id: 'fly-map', waypoints: waypoints() };
        const node = def.render(ctx({}, { element: el, route: route([], 'flying', { mission: true }) }));
        await settle();
        const bar = walk(node, (n) => /bowire-control-map-route-bar/.test(n.className || ''))[0];

        assert.deepEqual(walk(bar, (n) => n.tagName === 'BUTTON' && !n.hidden).map((b) => b.textContent), [t('control.route.abort')]);
    });

    it('a mission the target flies on its own offers its abort in control, not a new flight (#1210, #1214)', async () => {
        const { def } = load();
        const el = { ...element, id: 'fly-map', waypoints: waypoints() };
        const node = def.render(ctx({}, { element: el, route: route([], 'autonomous', { mission: true, inControl: true }) }));
        await settle();
        const bar = walk(node, (n) => /bowire-control-map-route-bar/.test(n.className || ''))[0];

        assert.deepEqual(walk(bar, (n) => n.tagName === 'BUTTON' && !n.hidden).map((b) => b.textContent), [t('control.route.abort')]);
    });

    it('watching, a mission the target flies on its own offers no abort (#1214)', async () => {
        const { def } = load();
        const el = { ...element, id: 'fly-map', waypoints: waypoints() };
        const node = def.render(ctx({}, { element: el, route: route([], 'autonomous', { mission: true, inControl: false }) }));
        await settle();
        const bar = walk(node, (n) => /bowire-control-map-route-bar/.test(n.className || ''))[0];

        assert.deepEqual(walk(bar, (n) => n.tagName === 'BUTTON' && !n.hidden).map((b) => b.textContent), []);
    });

    it('marks the waypoint being flown to', async () => {
        const { def, rec } = load();
        const el = { ...element, id: 'fly-map', waypoints: waypoints() };
        def.render(ctx({}, { element: el, route: route([], 'flying') }));
        await settle();

        const active = routeMarkers(rec).map((m) => /bowire-control-map-waypoint-active/.test(m.element.className));
        assert.deepEqual(active, [false, true]);

        def.render(ctx({}, { element: el, route: route([], 'done') }));
        assert.ok(routeMarkers(rec).every((m) => !/bowire-control-map-waypoint-active/.test(m.element.className)));
    });

    it('the assistant\'s route shows its own waypoints and active one, with no commands until control is taken (#1241)', async () => {
        const { def, rec } = load();
        const el = { ...element, id: 'fly-map', waypoints: waypoints() };
        const theirs = [{ latitude: 46, longitude: 7 }, { latitude: 46.1, longitude: 7.1 }, { latitude: 46.2, longitude: 7.2 }];
        const node = def.render(ctx({}, { element: el, route: route([], 'flying', { assistant: true, active: 2, waypoints: theirs, text: 'Assistant: flying' }) }));
        await settle();
        const bar = walk(node, (n) => /bowire-control-map-route-bar/.test(n.className || ''))[0];

        assert.deepEqual(walk(bar, (n) => n.tagName === 'BUTTON' && !n.hidden).map((b) => b.textContent), []);
        assert.equal(walk(bar, (n) => /bowire-control-map-route-text/.test(n.className || ''))[0].textContent, 'Assistant: flying');
        assert.deepEqual(rec.sources['bowire-control-map-route'].geometry.coordinates, [[7, 46], [7.1, 46.1], [7.2, 46.2]]);
        assert.deepEqual(routeMarkers(rec).map((m) => /bowire-control-map-waypoint-active/.test(m.element.className)), [false, false, true]);
        assert.equal(el.waypoints.length, 2, 'the element keeps its own route');
    });
});
