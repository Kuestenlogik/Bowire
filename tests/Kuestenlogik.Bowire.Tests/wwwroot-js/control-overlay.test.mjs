// #1290 — elements over a video: placed in fractions of the visible picture,
// drawn in a layer over the host's picture in their order, left out of the
// layout, and back in it when dragged out of the picture or when the video
// goes. An element can be drawn without its background and at an opacity.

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
    ['control-input.js', 'control-deck.js', 'control-arrange.js', 'control-overlay.js', 'control-reach.js', 'control-config.js',
        'control-schema.js', 'control-feeds.js'].map(js).join('\n') + `
    return {
        state: function () { return bowireControl; },
        layout: bowireControlLayout,
        renderDeck: bowireControlRenderDeck,
        renderElement: bowireControlRenderElement,
        renderElements: bowireControlRenderElements,
        box: bowireControlOverlayBox,
        picture: bowireControlPictureRect,
        dragged: bowireControlOverlayDragged,
        outside: bowireControlOutsidePicture,
        put: bowireControlPutOverlay,
        lift: bowireControlLiftOverlay,
        restack: bowireControlOverlayRestack,
        host: bowireControlOverlayHost,
        overlaysOf: bowireControlOverlaysOf,
        removeElement: bowireControlRemoveElement,
        renameElement: bowireControlRenameElement,
    };
`);

const VIDEO = { kind: 'acme.video', values: ['whep'], hostsOverlays: true, render: () => ({ tag: 'video-node', attrs: {}, children: [] }) };
const TAPE = { kind: 'acme.tape', values: ['altitude'], render: () => ({ tag: 'svg', attrs: {}, children: [] }) };

function rig() {
    const window = {
        __bowireRailRenderers: {}, __bowireRailLeave: {}, addEventListener: () => {},
        BowireExtensions: {
            controlElement: (kind) => ({ 'acme.video': VIDEO, 'acme.tape': TAPE })[kind] || null,
            controlElements: () => [VIDEO, TAPE],
        },
    };
    return load({
        el: (tag, attrs, ...children) => ({ tag, attrs: attrs || {}, children: children.flat(Infinity).filter((c) => c !== null && c !== undefined) }),
        render: () => {},
        fetch: async () => ({ ok: true, status: 200, json: async () => ({}) }),
        config: { prefix: '/bowire' },
        bowireOpenOperate: () => ({}),
        workspaceParam: () => '',
        // No layout engine here: placing the layers measures nothing.
        document: { getElementById: () => null, addEventListener: () => {}, querySelectorAll: () => [] },
        window,
        serverUrls: [],
    });
}

const all = (node, pred, out = []) => {
    if (!node || typeof node !== 'object') return out;
    if (pred(node)) out.push(node);
    (node.children || []).forEach((c) => all(c, pred, out));
    return out;
};

const cockpit = (api, elements) => { api.state().elements = elements; return api.state(); };

test('an overlay lies at its anchor point, in fractions of the picture, and never sticks out', () => {
    const api = rig();
    assert.deepEqual(api.box({ x: 0.5, y: 0.5, width: 0.2, height: 0.4, anchor: 'center' }), { left: 0.4, top: 0.3, width: 0.2, height: 0.4 });
    assert.deepEqual(api.box({ x: 1, y: 1, width: 0.25, height: 0.5, anchor: 'bottom-right' }), { left: 0.75, top: 0.5, width: 0.25, height: 0.5 });
    assert.deepEqual(api.box({ x: 0.1, y: 0, width: 0.3, height: 0.2 }), { left: 0.1, top: 0, width: 0.3, height: 0.2 }, 'top-left by default');
    assert.deepEqual(api.box({ x: 0.95, y: 0.9, width: 0.3, height: 0.2 }), { left: 0.7, top: 0.8, width: 0.3, height: 0.2 }, 'moved back inside');
});

test('the visible picture is the frame without its black bars', () => {
    const api = rig();
    assert.deepEqual(api.picture(400, 300, 16 / 9), { left: 0, top: 37.5, width: 400, height: 225 }, 'bars above and below');
    assert.deepEqual(api.picture(400, 300, 1), { left: 50, top: 0, width: 300, height: 300 }, 'bars left and right');
    assert.deepEqual(api.picture(320, 180, 0), { left: 0, top: 0, width: 320, height: 180 }, 'no known ratio is 16:9');
});

test('an element over a video leaves the layout and is drawn on the picture, in its order', () => {
    const api = rig();
    cockpit(api, [
        { id: 'cam', kind: 'acme.video', label: 'Camera' },
        { id: 'alt', kind: 'acme.tape', label: 'Altitude', overlay: { over: 'cam', x: 1, y: 0.5, width: 0.2, height: 0.6, anchor: 'right', order: 2 } },
        { id: 'spd', kind: 'acme.tape', label: 'Speed', overlay: { over: 'cam', x: 0, y: 0.5, width: 0.2, height: 0.6, anchor: 'left', order: 1 } },
        { id: 'arm', kind: 'toggle', label: 'Arm' },
    ]);
    const laid = api.layout(api.state().elements).flatMap((g) => g.rows.flat().map((e) => e.id));
    assert.deepEqual(laid, ['cam', 'arm']);
    const deck = api.renderDeck();
    const layer = all(deck, (n) => n.attrs.className && String(n.attrs.className).startsWith('bowire-control-overlay-layer'));
    assert.equal(layer.length, 1);
    assert.equal(layer[0].attrs['data-over'], 'cam');
    const stack = all(layer[0], (n) => n.attrs['data-overlay']);
    assert.deepEqual(stack.map((n) => n.attrs['data-overlay']), ['spd', 'alt'], 'the lower order first, so the higher is on top');
    assert.match(stack[1].attrs.style, /left:80%;top:20%;width:20%;height:60%;z-index:2;/);
    assert.ok(all(stack[0], (n) => n.attrs['data-element'] === 'spd').length, 'the element itself is drawn inside');
});

test('an overlay naming a missing element or one that takes none stays in the layout', () => {
    const api = rig();
    cockpit(api, [
        { id: 'arm', kind: 'toggle', label: 'Arm' },
        { id: 'a', kind: 'acme.tape', label: 'A', overlay: { over: 'gone', x: 0, y: 0, width: 0.2, height: 0.2 } },
        { id: 'b', kind: 'acme.tape', label: 'B', overlay: { over: 'arm', x: 0, y: 0, width: 0.2, height: 0.2 } },
    ]);
    assert.equal(api.host(api.state().elements[1]), null);
    assert.equal(api.host(api.state().elements[2]), null);
    assert.deepEqual(api.layout(api.state().elements).flatMap((g) => g.rows.flat().map((e) => e.id)), ['arm', 'a', 'b']);
});

test('designing: dragging moves inside the picture, the grip resizes, and out of the picture it goes back into the layout', () => {
    const api = rig();
    const o = { over: 'cam', x: 0.5, y: 0.5, width: 0.2, height: 0.2, anchor: 'center', order: 1 };
    const moved = api.dragged(o, 'move', 0.1, -0.1);
    assert.deepEqual([moved.x, moved.y, moved.width], [0.6, 0.4, 0.2]);
    const far = api.dragged(o, 'move', 2, 2);
    assert.deepEqual([far.x, far.y], [0.9, 0.9], 'the box stops at the picture\'s edge');
    const sized = api.dragged(o, 'resize', 0.1, 0.05);
    assert.deepEqual([sized.width, sized.height], [0.3, 0.25]);
    assert.deepEqual(api.box(sized).left, 0.4, 'the top-left corner stays');
    assert.equal(api.dragged(o, 'resize', -1, -1).width, 0.05, 'never smaller than a sliver');
    assert.equal(api.outside(0.5, 1.2), true);
    assert.equal(api.outside(0.5, 1.01), false);
    const s = cockpit(api, [{ id: 'cam', kind: 'acme.video' }, { id: 'alt', kind: 'acme.tape', group: 'Flight', row: 2, column: 1, overlay: o }]);
    assert.equal(api.lift(s.elements[1]), true);
    assert.equal(s.elements[1].overlay, undefined);
    assert.equal(s.elements[1].row, 2, 'back where its group, row and column place it');
});

test('designing: an element is brought forward or back among the overlays of its video', () => {
    const api = rig();
    const s = cockpit(api, [{ id: 'cam', kind: 'acme.video' }, { id: 'a', kind: 'acme.tape' }, { id: 'b', kind: 'acme.tape' }, { id: 'c', kind: 'acme.tape' }]);
    s.elements.slice(1).forEach((e) => api.put(e, 'cam'));
    assert.deepEqual(api.overlaysOf('cam').map((e) => e.id), ['a', 'b', 'c'], 'each new one on top');
    assert.equal(api.restack('a', 1), true);
    assert.deepEqual(api.overlaysOf('cam').map((e) => e.id), ['b', 'a', 'c']);
    assert.equal(api.restack('c', 1), false, 'the top one cannot go higher');
    api.restack('c', -2);
    assert.deepEqual(api.overlaysOf('cam').map((e) => [e.id, e.overlay.order]), [['c', 1], ['b', 2], ['a', 3]]);
});

test('removing the video puts what lay over it back into the layout; renaming it carries them along', () => {
    const api = rig();
    const s = cockpit(api, [{ id: 'cam', kind: 'acme.video' }, { id: 'a', kind: 'acme.tape' }]);
    api.put(s.elements[1], 'cam');
    assert.equal(api.renameElement('cam', 'front'), true);
    assert.equal(s.elements[1].overlay.over, 'front');
    api.removeElement('front');
    assert.equal(s.elements[0].overlay, undefined);
    assert.deepEqual(api.layout(s.elements).flatMap((g) => g.rows.flat().map((e) => e.id)), ['a']);
});

test('an element can be drawn without its background and at an opacity', () => {
    const api = rig();
    cockpit(api, []);
    const node = api.renderElement({ id: 'arm', kind: 'toggle', label: 'Arm', transparent: true, opacity: 0.6 });
    assert.match(node.attrs.className, /bowire-control-transparent/);
    assert.equal(node.attrs.style, 'opacity:0.6;');
    const plain = api.renderElement({ id: 'arm', kind: 'toggle', label: 'Arm', opacity: 1 });
    assert.doesNotMatch(plain.attrs.className, /bowire-control-transparent/);
    assert.equal(plain.attrs.style, undefined);
});

test('the Elements tab lays an element over a video and edits its place', () => {
    const api = rig();
    const s = cockpit(api, [{ id: 'cam', kind: 'acme.video', label: 'Camera' }, { id: 'alt', kind: 'acme.tape', label: 'Altitude' }]);
    const find = (suffix) => all(api.renderElements(), (n) => String(n.attrs.id || '').endsWith(suffix))[0];
    const over = find('-1-over');
    assert.ok(over, 'a choice of what to lie over');
    assert.equal(find('-0-over'), undefined, 'a video lies over nothing');
    over.attrs.onChange({ target: { value: 'cam' } });
    assert.equal(s.elements[1].overlay.over, 'cam');
    assert.equal(s.elements[1].overlay.anchor, 'center');
    find('-1-overlay-width').attrs.onChange({ target: { value: '0.5' } });
    assert.equal(s.elements[1].overlay.width, 0.5);
    find('-1-overlay-x').attrs.onChange({ target: { value: '7' } });
    assert.equal(s.elements[1].overlay.x, 1, 'kept within the picture');
    find('-1-over').attrs.onChange({ target: { value: '' } });
    assert.equal(s.elements[1].overlay, undefined, 'back in the layout');
});
