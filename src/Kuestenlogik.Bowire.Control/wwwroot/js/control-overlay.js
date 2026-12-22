// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1290 — elements over a video. A camera view is often read with its
// instruments drawn over the picture: an element may name an element it lies
// over (its `overlay`, instead of group, row and column), placed in fractions
// of the visible picture, not of the frame with its black bars, so it holds
// when the panel is resized and when the picture's aspect ratio changes. The
// kind it lies over says it hosts overlays (`hostsOverlays`, a video).
//
// The deck draws a layer over the host's picture and the overlays in it, in
// their order. The layer catches no clicks; an overlaid element does, so its
// controls stay usable, and the host's own buttons stay reachable around it.
// Without a picture the layer keeps the last aspect ratio it saw (16:9 at
// first), so overlays stay where they are and keep showing their values.
//
// While designing, an overlay is dragged and resized inside the picture and
// brought forward or back; dragged out of the picture it goes back into the
// layout. The Elements tab edits the same values.

var BOWIRE_CONTROL_OVERLAY_ANCHORS = ['top-left', 'top', 'top-right', 'left', 'center', 'right', 'bottom-left', 'bottom', 'bottom-right'];
var BOWIRE_CONTROL_OVERLAY_SIZE = { width: 0.3, height: 0.4 };
var BOWIRE_CONTROL_OVERLAY_MIN = 0.05;
var BOWIRE_CONTROL_DEFAULT_RATIO = 16 / 9;

/** Whether elements may lie over this one: its kind's extension says so (a video). */
function bowireControlHostsOverlays(element) {
    if (!element || typeof bowireControlExtensionKind !== 'function') return false;
    var def = bowireControlExtensionKind(element.kind);
    return !!(def && def.hostsOverlays);
}

/** The element an element lies over, when it names one the panel has and that hosts overlays; else null. */
function bowireControlOverlayHost(element) {
    if (!element || !element.overlay || !element.overlay.over) return null;
    var list = bowireControl.elements || [];
    for (var i = 0; i < list.length; i++) {
        var host = list[i];
        if (host.id === element.overlay.over && host.id !== element.id && !host.overlay && bowireControlHostsOverlays(host)) return host;
    }
    return null;
}

/** The elements that lie over a host, bottom first: by order, then list order. */
function bowireControlOverlaysOf(hostId) {
    var list = (bowireControl.elements || []).map(function (e, i) { return { e: e, i: i }; })
        .filter(function (it) { return it.e.overlay && it.e.overlay.over === hostId && bowireControlOverlayHost(it.e); });
    list.sort(function (a, b) { return ((a.e.overlay.order || 0) - (b.e.overlay.order || 0)) || a.i - b.i; });
    return list.map(function (it) { return it.e; });
}

function bowireControlClamp01(v) { return Math.max(0, Math.min(1, v)); }

/**
 * Where an overlay lies in its picture, as fractions: the anchor point at
 * x, y, then moved back inside the picture where it would stick out.
 */
function bowireControlOverlayBox(o) {
    var width = Math.max(BOWIRE_CONTROL_OVERLAY_MIN, Math.min(1, Number(o.width) || BOWIRE_CONTROL_OVERLAY_SIZE.width));
    var height = Math.max(BOWIRE_CONTROL_OVERLAY_MIN, Math.min(1, Number(o.height) || BOWIRE_CONTROL_OVERLAY_SIZE.height));
    var anchor = BOWIRE_CONTROL_OVERLAY_ANCHORS.indexOf(o.anchor) >= 0 ? o.anchor : 'top-left';
    var fx = /right$/.test(anchor) ? 1 : (/left$/.test(anchor) ? 0 : 0.5);
    var fy = /^bottom/.test(anchor) ? 1 : (/^top/.test(anchor) ? 0 : 0.5);
    var left = bowireControlClamp01(Number(o.x) || 0) - fx * width;
    var top = bowireControlClamp01(Number(o.y) || 0) - fy * height;
    return {
        left: Math.max(0, Math.min(1 - width, left)),
        top: Math.max(0, Math.min(1 - height, top)),
        width: width,
        height: height,
    };
}

/** The anchor point's x, y for a box's top-left corner, the inverse of the box. */
function bowireControlOverlayAnchorAt(o, left, top) {
    var anchor = BOWIRE_CONTROL_OVERLAY_ANCHORS.indexOf(o.anchor) >= 0 ? o.anchor : 'top-left';
    var fx = /right$/.test(anchor) ? 1 : (/left$/.test(anchor) ? 0 : 0.5);
    var fy = /^bottom/.test(anchor) ? 1 : (/^top/.test(anchor) ? 0 : 0.5);
    return { x: bowireControlRound(left + fx * o.width), y: bowireControlRound(top + fy * o.height) };
}

function bowireControlRound(v) { return Math.round(v * 10000) / 10000; }

/**
 * The visible picture inside a frame of boxW by boxH that shows a picture of
 * ratio (width / height) whole, as a video with object-fit: contain does:
 * the black bars left and right, or above and below, are not picture.
 */
function bowireControlPictureRect(boxW, boxH, ratio) {
    var r = ratio > 0 && isFinite(ratio) ? ratio : BOWIRE_CONTROL_DEFAULT_RATIO;
    if (!(boxW > 0) || !(boxH > 0)) return { left: 0, top: 0, width: 0, height: 0 };
    var width = boxW;
    var height = boxW / r;
    if (height > boxH) { height = boxH; width = boxH * r; }
    return { left: (boxW - width) / 2, top: (boxH - height) / 2, width: width, height: height };
}

function bowireControlPercent(v) { return (Math.round(v * 100000) / 1000) + '%'; }

/** The style that places an overlay in its layer. */
function bowireControlOverlayStyle(element, index) {
    var box = bowireControlOverlayBox(element.overlay);
    return 'left:' + bowireControlPercent(box.left) + ';top:' + bowireControlPercent(box.top)
        + ';width:' + bowireControlPercent(box.width) + ';height:' + bowireControlPercent(box.height)
        + ';z-index:' + (index + 1) + ';';
}

/** The style that places a host's layer over its picture, from the last measurement (none yet: the whole frame). */
function bowireControlLayerStyle(hostId) {
    var rect = (bowireControl.overlayRects || {})[hostId];
    if (!rect) return 'left:0;top:0;width:100%;height:100%;';
    return 'left:' + rect.left + 'px;top:' + rect.top + 'px;width:' + rect.width + 'px;height:' + rect.height + 'px;';
}

/** The layer over a host's picture, with the elements that lie over it; null when none does. */
function bowireControlRenderOverlayLayer(host) {
    if (host.preview) return null;
    var overlays = bowireControlOverlaysOf(host.id);
    if (!overlays.length) return null;
    bowireControlScheduleOverlayPlacement();
    var designing = !!bowireControl.designing;
    return el('div', {
        className: 'bowire-control-overlay-layer' + (designing ? ' bowire-control-overlay-designing' : ''),
        'data-over': host.id, style: bowireControlLayerStyle(host.id),
    }, overlays.map(function (e, i) {
        var node = bowireControlRenderElement(e);
        return el('div', {
            className: 'bowire-control-overlay', 'data-overlay': e.id, style: bowireControlOverlayStyle(e, i),
            // Always attached: a redrawn node keeps the listeners it was first drawn with.
            onPointerDown: bowireControlOverlayGrab,
        }, [node].concat(designing ? bowireControlOverlayTools(e) : []));
    }));
}

/** While designing: a resize grip and forward / back, on the overlay itself. */
function bowireControlOverlayTools(element) {
    return [
        el('span', { className: 'bowire-control-overlay-grip', 'data-grip': element.id, title: t('control.overlay.resize'), 'aria-hidden': 'true' }),
        el('span', { className: 'bowire-control-overlay-order' }, [
            el('button', { type: 'button', className: 'bowire-control-overlay-step', 'data-forward': element.id,
                title: t('control.overlay.forward'), 'aria-label': t('control.overlay.forwardOf', { name: element.id }),
                onClick: function (ev) { ev.stopPropagation(); bowireControlOverlayRestack(ev.currentTarget.getAttribute('data-forward'), 1); render(); } }, '▲'),
            el('button', { type: 'button', className: 'bowire-control-overlay-step', 'data-back': element.id,
                title: t('control.overlay.back'), 'aria-label': t('control.overlay.backOf', { name: element.id }),
                onClick: function (ev) { ev.stopPropagation(); bowireControlOverlayRestack(ev.currentTarget.getAttribute('data-back'), -1); render(); } }, '▼'),
        ]),
    ];
}

/**
 * Moves an overlay one place up (+1) or down (-1) among the overlays of its
 * host, numbering them all again from 1 so the order is explicit.
 */
function bowireControlOverlayRestack(id, step) {
    var e = (bowireControl.elements || []).find(function (x) { return x.id === id; });
    if (!e || !e.overlay) return false;
    var stack = bowireControlOverlaysOf(e.overlay.over);
    var at = stack.indexOf(e);
    var to = Math.max(0, Math.min(stack.length - 1, at + step));
    if (at < 0 || to === at) return false;
    stack.splice(at, 1);
    stack.splice(to, 0, e);
    stack.forEach(function (x, i) { x.overlay = Object.assign({}, x.overlay, { order: i + 1 }); });
    bowireControl.gen++;
    return true;
}

/** Lays an element over a host: in the middle of the picture at the default size, on top. */
function bowireControlPutOverlay(element, hostId) {
    var top = bowireControlOverlaysOf(hostId).reduce(function (m, x) { return Math.max(m, x.overlay.order || 0); }, 0);
    element.overlay = { over: hostId, x: 0.5, y: 0.5, width: BOWIRE_CONTROL_OVERLAY_SIZE.width,
        height: BOWIRE_CONTROL_OVERLAY_SIZE.height, anchor: 'center', order: top + 1 };
    bowireControl.gen++;
}

/** Puts an overlaid element back into the layout, where its group, row and column place it. */
function bowireControlLiftOverlay(element) {
    if (!element || !element.overlay) return false;
    delete element.overlay;
    bowireControl.gen++;
    return true;
}

/** A host that leaves the cockpit puts the elements over it back into the layout. */
function bowireControlLiftOverlaysOf(hostId) {
    (bowireControl.elements || []).forEach(function (e) {
        if (e.overlay && e.overlay.over === hostId) delete e.overlay;
    });
}

/**
 * Moves or resizes an overlay by a pointer's travel, in fractions of the
 * picture: kind 'move' keeps the size, 'resize' keeps the top-left corner.
 * Returns the new overlay; the place stays inside the picture.
 */
function bowireControlOverlayDragged(o, kind, dx, dy) {
    var box = bowireControlOverlayBox(o);
    if (kind === 'resize') {
        var width = Math.max(BOWIRE_CONTROL_OVERLAY_MIN, Math.min(1 - box.left, box.width + dx));
        var height = Math.max(BOWIRE_CONTROL_OVERLAY_MIN, Math.min(1 - box.top, box.height + dy));
        var sized = Object.assign({}, o, { width: bowireControlRound(width), height: bowireControlRound(height) });
        return Object.assign(sized, bowireControlOverlayAnchorAt(sized, box.left, box.top));
    }
    var left = Math.max(0, Math.min(1 - box.width, box.left + dx));
    var top = Math.max(0, Math.min(1 - box.height, box.top + dy));
    return Object.assign({}, o, bowireControlOverlayAnchorAt(o, left, top));
}

/** Whether a point (in fractions of the picture) lies outside it, far enough to mean "take it out". */
function bowireControlOutsidePicture(fx, fy) {
    var margin = 0.02;
    return fx < -margin || fy < -margin || fx > 1 + margin || fy > 1 + margin;
}

/** Pointer down on an overlay while designing: drag it, or resize it from its grip. */
function bowireControlOverlayGrab(ev) {
    if (!bowireControl.designing || (ev.button !== undefined && ev.button !== 0)) return;
    var grip = ev.target && ev.target.getAttribute ? ev.target.getAttribute('data-grip') : null;
    if (ev.target && ev.target.closest && ev.target.closest('.bowire-control-overlay-order')) return;
    var node = ev.currentTarget;
    var id = node.getAttribute('data-overlay');
    var e = (bowireControl.elements || []).find(function (x) { return x.id === id; });
    var layer = node.parentNode;
    if (!e || !e.overlay || !layer || !layer.getBoundingClientRect) return;
    var rect = layer.getBoundingClientRect();
    if (!(rect.width > 0) || !(rect.height > 0)) return;
    ev.preventDefault();
    var start = { x: ev.clientX, y: ev.clientY, overlay: Object.assign({}, e.overlay) };
    var kind = grip ? 'resize' : 'move';
    var move = function (m) {
        e.overlay = bowireControlOverlayDragged(start.overlay, kind, (m.clientX - start.x) / rect.width, (m.clientY - start.y) / rect.height);
        node.setAttribute('style', bowireControlOverlayStyle(e, Number((node.style && node.style.zIndex) || 1) - 1));
    };
    var up = function (u) {
        document.removeEventListener('pointermove', move);
        document.removeEventListener('pointerup', up);
        var fx = (u.clientX - rect.left) / rect.width;
        var fy = (u.clientY - rect.top) / rect.height;
        if (kind === 'move' && bowireControlOutsidePicture(fx, fy)) bowireControlLiftOverlay(e);
        bowireControl.gen++;
        render();
    };
    document.addEventListener('pointermove', move);
    document.addEventListener('pointerup', up);
}

// ---- placing the layers on their pictures ---------------------------------

var bowireControlOverlayPending = false;
var bowireControlOverlayWatching = false;

/** Measures every layer's picture after the deck was drawn, and again when a frame resizes or a picture's size becomes known. */
function bowireControlScheduleOverlayPlacement() {
    if (typeof document === 'undefined' || typeof window === 'undefined') return;
    bowireControlWatchOverlayPictures();
    if (bowireControlOverlayPending) return;
    bowireControlOverlayPending = true;
    var run = function () { bowireControlOverlayPending = false; bowireControlPlaceOverlays(); };
    if (typeof requestAnimationFrame === 'function') requestAnimationFrame(run);
    else setTimeout(run, 0);
}

function bowireControlWatchOverlayPictures() {
    if (bowireControlOverlayWatching || typeof document.addEventListener !== 'function') return;
    bowireControlOverlayWatching = true;
    var again = function () { bowireControlScheduleOverlayPlacement(); };
    // A video tells its picture's size when it knows it, and again when it changes.
    document.addEventListener('loadedmetadata', again, true);
    document.addEventListener('resize', again, true);
    if (typeof window.addEventListener === 'function') window.addEventListener('resize', again);
}

/**
 * Sets each layer over the visible picture of its host: the frame of the
 * host's video (or its drawing, without one) and the picture's aspect ratio,
 * the last one known when there is no picture now.
 */
function bowireControlPlaceOverlays() {
    if (typeof document.querySelectorAll !== 'function') return;
    var s = bowireControl;
    s.overlayRects = s.overlayRects || {};
    s.overlayRatios = s.overlayRatios || {};
    Array.prototype.forEach.call(document.querySelectorAll('.bowire-control-overlay-layer'), function (layer) {
        var hostId = layer.getAttribute('data-over');
        var container = layer.parentNode;
        if (!container || !container.getBoundingClientRect) return;
        var video = container.querySelector ? container.querySelector('video') : null;
        var frame = video || container.firstChild;
        if (!frame || !frame.getBoundingClientRect) return;
        if (video && video.videoWidth > 0 && video.videoHeight > 0) s.overlayRatios[hostId] = video.videoWidth / video.videoHeight;
        var outer = container.getBoundingClientRect();
        var box = frame.getBoundingClientRect();
        var pic = bowireControlPictureRect(box.width, box.height, s.overlayRatios[hostId] || BOWIRE_CONTROL_DEFAULT_RATIO);
        var rect = {
            left: Math.round((box.left - outer.left + pic.left) * 10) / 10,
            top: Math.round((box.top - outer.top + pic.top) * 10) / 10,
            width: Math.round(pic.width * 10) / 10,
            height: Math.round(pic.height * 10) / 10,
        };
        s.overlayRects[hostId] = rect;
        layer.setAttribute('style', bowireControlLayerStyle(hostId));
        if (video && typeof ResizeObserver === 'function' && !video.__bowireOverlayWatched) {
            video.__bowireOverlayWatched = true;
            new ResizeObserver(function () { bowireControlScheduleOverlayPlacement(); }).observe(video);
        }
    });
}
