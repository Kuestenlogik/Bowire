// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0
//
// #1194 — the classic flight instruments for the control panel: attitude
// indicator, altimeter, heading indicator, speed indicator and vertical
// speed indicator, drawn as a pilot knows them. Each is an element kind the
// panel takes from a UI extension (#1193): this bundle registers how to draw
// it, the package's descriptor declares it to the host. Any protocol's
// streams feed them; a feed may derive a climb rate, a ground speed or a
// course from positions.
//
// Values arrive in SI units (degrees, metres, metres per second); a feed's
// unit picks what the instrument shows: ft for an altimeter, km/h or kn for a
// speed, ft/min for a vertical speed. An instrument without a value, or
// whose stream ended or failed, shows its off flag rather than a needle at
// rest.
(function () {
    'use strict';

    var NS = 'http://www.w3.org/2000/svg';
    var PX_PER_DEGREE = 2;          // attitude: how far the horizon moves per degree of pitch
    var PITCH_SHOWN = 30;           // attitude: the ladder's reach, beyond which the horizon stops moving
    var FEET_PER_METRE = 3.28084;
    var SPEED = { 'm/s': { factor: 1, max: 50 }, 'km/h': { factor: 3.6, max: 180 }, 'kn': { factor: 1.943844, max: 100 } };
    var CLIMB = { 'm/s': { factor: 1, max: 10 }, 'ft/min': { factor: 196.8504, max: 2000 } };
    var SPEED_SWEEP = 300;          // a speed dial runs from -150° to +150°, 0 at the bottom left
    var CLIMB_SWEEP = 175;          // a vertical speed needle rests at 9 o'clock and swings up for a climb
    var clipIds = 0;

    function t(key, params) {
        var api = window.BowireExtensions || window.__bowireExtFramework;
        if (api && typeof api.t === 'function') return api.t(key, params);
        return key;
    }

    // ---- faces: what each instrument shows, no DOM -----------------------

    function isNumber(v) { return typeof v === 'number' && isFinite(v); }
    function clamp(v, lo, hi) { return Math.max(lo, Math.min(hi, v)); }
    function wrap360(v) { return ((v % 360) + 360) % 360; }
    function round1(v) { return Number(v.toFixed(1)); }
    function unitOf(ctx, name) { var f = ctx.feeds && ctx.feeds[name]; return (f && f.unit) || ''; }
    function maxOf(ctx, name) { var f = ctx.feeds && ctx.feeds[name]; return f && Number(f.max) > 0 ? Number(f.max) : 0; }
    function off(ctx, value) { return !isNumber(value) || !!ctx.error || !!ctx.ended; }

    function attitudeFace(ctx) {
        var roll = ctx.values.roll;
        var pitch = ctx.values.pitch;
        if (off(ctx, roll) || off(ctx, pitch)) return { off: true, rotation: 0, offset: 0 };
        return { off: false, rotation: -roll, offset: clamp(pitch, -PITCH_SHOWN, PITCH_SHOWN) * PX_PER_DEGREE };
    }

    function altimeterFace(ctx) {
        var metres = ctx.values.altitude;
        var unit = unitOf(ctx, 'altitude') === 'ft' ? 'ft' : 'm';
        if (off(ctx, metres)) return { off: true, hundreds: 0, thousands: 0, text: '', unit: unit };
        var v = unit === 'ft' ? metres * FEET_PER_METRE : metres;
        return {
            off: false,
            hundreds: ((v % 1000) + 1000) % 1000 / 1000 * 360,
            thousands: ((v % 10000) + 10000) % 10000 / 10000 * 360,
            text: String(Math.round(v)), unit: unit,
        };
    }

    function headingFace(ctx) {
        var heading = ctx.values.heading;
        if (off(ctx, heading)) return { off: true, rotation: 0, text: '' };
        var h = wrap360(heading);
        var shown = Math.round(h) % 360;
        return { off: false, rotation: -h, text: ('00' + shown).slice(-3) + '°' }; // i18n-exempt: degrees
    }

    function speedFace(ctx) {
        var speed = ctx.values.speed;
        var unit = SPEED[unitOf(ctx, 'speed')] ? unitOf(ctx, 'speed') : 'm/s';
        var max = maxOf(ctx, 'speed') || SPEED[unit].max;
        if (off(ctx, speed)) return { off: true, angle: -SPEED_SWEEP / 2, text: '', unit: unit, max: max };
        var v = speed * SPEED[unit].factor;
        return { off: false, angle: -SPEED_SWEEP / 2 + clamp(v / max, 0, 1) * SPEED_SWEEP, text: String(round1(v)), unit: unit, max: max };
    }

    function climbFace(ctx) {
        var climb = ctx.values.climb;
        var unit = CLIMB[unitOf(ctx, 'climb')] ? unitOf(ctx, 'climb') : 'm/s';
        var max = maxOf(ctx, 'climb') || CLIMB[unit].max;
        if (off(ctx, climb)) return { off: true, angle: -90, text: '', unit: unit, max: max };
        var v = climb * CLIMB[unit].factor;
        var shown = round1(v);
        return { off: false, angle: -90 + clamp(v / max, -1, 1) * CLIMB_SWEEP, text: (shown > 0 ? '+' : '') + shown, unit: unit, max: max };
    }

    // ---- drawing ------------------------------------------------------------

    function svg(tag, attrs, children) {
        var node = document.createElementNS(NS, tag);
        Object.keys(attrs || {}).forEach(function (k) { node.setAttribute(k, String(attrs[k])); });
        (children || []).forEach(function (c) { if (c) node.appendChild(c); });
        return node;
    }

    function label(x, y, text, cls) {
        var node = svg('text', { x: x, y: y, 'class': cls || 'bowire-fi-scale', 'text-anchor': 'middle', 'dominant-baseline': 'central' });
        node.textContent = text;
        return node;
    }

    function polar(angle, radius) {
        var a = (angle - 90) * Math.PI / 180;
        return { x: round1(radius * Math.cos(a)), y: round1(radius * Math.sin(a)) };
    }

    function tick(angle, inner, outer, cls) {
        var a = polar(angle, inner);
        var b = polar(angle, outer);
        return svg('line', { x1: a.x, y1: a.y, x2: b.x, y2: b.y, 'class': cls || 'bowire-fi-tick' });
    }

    function frame(kind, children) {
        return svg('svg', { viewBox: '-80 -80 160 160', width: 160, height: 160, 'class': 'bowire-fi bowire-fi-' + kind, role: 'img' },
            [svg('circle', { r: 76, 'class': 'bowire-fi-bezel' })].concat(children));
    }

    function needle(length, cls) {
        return svg('g', {}, [svg('path', { d: 'M -2.5 10 L 0 ' + (-length) + ' L 2.5 10 Z', 'class': cls || 'bowire-fi-needle' })]);
    }

    function readout(y) {
        var text = label(0, y, '', 'bowire-fi-readout');
        return { box: svg('rect', { x: -30, y: y - 9, width: 60, height: 18, rx: 3, 'class': 'bowire-fi-window' }), text: text };
    }

    function offFlag() {
        return svg('g', { 'class': 'bowire-fi-off' }, [
            svg('rect', { x: -22, y: -40, width: 44, height: 16, rx: 2 }),
            label(0, -32, t('control.instrument.off'), 'bowire-fi-off-text'),
        ]);
    }

    function rotate(angle, about) {
        return 'rotate(' + angle + (about ? ' ' + about : '') + ')'; // i18n-exempt: an SVG transform
    }

    function show(node, visible) { node.setAttribute('display', visible ? 'inline' : 'none'); }
    function setText(node, text) { if (node.textContent !== text) node.textContent = text; }

    // Attitude indicator: sky and ground move behind a fixed aircraft symbol.
    function drawAttitude(ctx) {
        var id = 'bowire-fi-clip-' + (++clipIds);
        var ladder = [];
        [-30, -20, -10, 10, 20, 30].forEach(function (p) {
            var y = -p * PX_PER_DEGREE;
            var half = p % 20 === 0 ? 22 : 12;
            ladder.push(svg('line', { x1: -half, y1: y, x2: half, y2: y, 'class': 'bowire-fi-ladder' }));
            ladder.push(label(half + 10, y, String(Math.abs(p)), 'bowire-fi-ladder-text'));
        });
        var horizon = svg('g', {}, [
            svg('rect', { x: -240, y: -480, width: 480, height: 480, 'class': 'bowire-fi-sky' }),
            svg('rect', { x: -240, y: 0, width: 480, height: 480, 'class': 'bowire-fi-ground' }),
            svg('line', { x1: -240, y1: 0, x2: 240, y2: 0, 'class': 'bowire-fi-horizon' }),
        ].concat(ladder));
        var scale = [-60, -45, -30, -20, -10, 0, 10, 20, 30, 45, 60].map(function (a) {
            return tick(a, 62, a % 30 === 0 ? 70 : 66);
        });
        var pointer = svg('g', {}, [svg('path', { d: 'M 0 -61 L -5 -53 L 5 -53 Z', 'class': 'bowire-fi-pointer' })]);
        var flag = offFlag();
        var node = frame('attitude', [
            svg('defs', {}, [svg('clipPath', { id: id }, [svg('circle', { r: 70 })])]),
            svg('g', { 'clip-path': 'url(#' + id + ')' }, [horizon]),
            svg('g', {}, scale),
            pointer,
            svg('path', { d: 'M -46 0 L -16 0 L -9 7 M 46 0 L 16 0 L 9 7', 'class': 'bowire-fi-aircraft' }),
            svg('circle', { r: 2.5, 'class': 'bowire-fi-aircraft-dot' }),
            flag,
        ]);
        node.__fi = function (c) {
            var f = attitudeFace(c);
            horizon.setAttribute('transform', rotate(f.rotation) + ' translate(0 ' + f.offset + ')'); // i18n-exempt: an SVG transform
            pointer.setAttribute('transform', rotate(f.rotation));
            show(flag, f.off);
        };
        node.__fi(ctx);
        return node;
    }

    // Altimeter: one revolution of the long needle is a thousand, of the short one ten thousand.
    function drawAltimeter(ctx) {
        var marks = [];
        for (var i = 0; i < 50; i++) marks.push(tick(i * 7.2, i % 5 === 0 ? 58 : 63, 70));
        for (var n = 0; n < 10; n++) {
            var p = polar(n * 36, 48);
            marks.push(label(p.x, p.y, String(n)));
        }
        var win = readout(26);
        var unit = label(0, 12, '', 'bowire-fi-unit');
        var thousands = needle(36, 'bowire-fi-needle bowire-fi-needle-short');
        var hundreds = needle(60);
        var flag = offFlag();
        var node = frame('altimeter', marks.concat([unit, win.box, win.text, thousands, hundreds,
            svg('circle', { r: 4, 'class': 'bowire-fi-hub' }), flag]));
        node.__fi = function (c) {
            var f = altimeterFace(c);
            hundreds.setAttribute('transform', rotate(f.hundreds));
            thousands.setAttribute('transform', rotate(f.thousands));
            setText(win.text, f.text);
            setText(unit, f.unit);
            show(flag, f.off);
        };
        node.__fi(ctx);
        return node;
    }

    // Heading indicator: the compass card turns under a fixed lubber line.
    function drawHeading(ctx) {
        var card = [];
        for (var a = 0; a < 360; a += 5) card.push(tick(a, a % 10 === 0 ? 58 : 63, 70));
        var names = { 0: 'N', 90: 'E', 180: 'S', 270: 'W' }; // i18n-exempt: compass points, as a compass card prints them
        for (var d = 0; d < 360; d += 30) {
            var p = polar(d, 47);
            var text = label(p.x, p.y, names[d] || String(d / 10), names[d] ? 'bowire-fi-cardinal' : 'bowire-fi-scale');
            text.setAttribute('transform', rotate(d, p.x + ' ' + p.y));
            card.push(text);
        }
        var rose = svg('g', {}, card);
        var win = readout(24);
        var flag = offFlag();
        var node = frame('heading', [rose,
            svg('path', { d: 'M 0 -71 L -5 -79 L 5 -79 Z', 'class': 'bowire-fi-pointer' }),
            svg('path', { d: 'M 0 -18 L 0 14 M -14 -2 L 14 -2 M -6 12 L 6 12', 'class': 'bowire-fi-aircraft' }),
            win.box, win.text, flag]);
        node.__fi = function (c) {
            var f = headingFace(c);
            rose.setAttribute('transform', rotate(f.rotation));
            setText(win.text, f.text);
            show(flag, f.off);
        };
        node.__fi(ctx);
        return node;
    }

    function dial(kind, ctx, faceOf, scaleOf) {
        var scale = svg('g', {}, []);
        var unit = label(0, -16, '', 'bowire-fi-unit');
        var win = readout(22);
        var hand = needle(60);
        var flag = offFlag();
        var node = frame(kind, [scale, unit, win.box, win.text, hand, svg('circle', { r: 4, 'class': 'bowire-fi-hub' }), flag]);
        var drawnFor = '';
        node.__fi = function (c) {
            var f = faceOf(c);
            var key = f.unit + '|' + f.max;
            if (key !== drawnFor) {
                while (scale.firstChild) scale.removeChild(scale.firstChild);
                scaleOf(f).forEach(function (m) { scale.appendChild(m); });
                drawnFor = key;
            }
            hand.setAttribute('transform', rotate(f.angle));
            setText(win.text, f.text);
            setText(unit, f.unit);
            show(flag, f.off);
        };
        node.__fi(ctx);
        return node;
    }

    function speedScale(f) {
        var marks = [];
        for (var i = 0; i <= 50; i++) marks.push(tick(-SPEED_SWEEP / 2 + i * SPEED_SWEEP / 50, i % 5 === 0 ? 58 : 64, 70));
        for (var n = 0; n <= 10; n += 2) {
            var p = polar(-SPEED_SWEEP / 2 + n * SPEED_SWEEP / 10, 48);
            marks.push(label(p.x, p.y, String(round1(f.max * n / 10))));
        }
        return marks;
    }

    function climbScale(f) {
        var marks = [];
        for (var i = -20; i <= 20; i++) marks.push(tick(-90 + i * CLIMB_SWEEP / 20, i % 5 === 0 ? 58 : 64, 70));
        // Both ends of the scale meet at three o'clock: one label serves them.
        [[-0.5, -90 - CLIMB_SWEEP / 2], [0, -90], [0.5, -90 + CLIMB_SWEEP / 2], [1, 90]].forEach(function (m) {
            var p = polar(m[1], 46);
            marks.push(label(p.x, p.y, String(round1(Math.abs(f.max * m[0])))));
        });
        return marks;
    }

    // ---- #1289: modern instruments — tapes, scales, a horizon, camera dials --
    //
    // The glass-cockpit and camera-view counterparts of the round gauges.
    // They have no face of their own: lines and glyphs carry a dark outline
    // so they stay readable over a bright or busy picture (a video element,
    // #1245). Scale, label step and range come from the element's settings
    // (#1289), never from here; each falls back to a default per unit. A
    // compact variant is drawn at its own, smaller size, not shrunk.

    var TAPE = { height: 220, width: 64, box: 24, compactHeight: 140, compactWidth: 50, compactBox: 20 };
    var SPEED_TAPE = { 'm/s': { step: 5, scale: 4 }, 'km/h': { step: 10, scale: 2 }, 'kn': { step: 10, scale: 3 } };
    var ALT_TAPE = { 'm': { step: 20, scale: 1 }, 'ft': { step: 100, scale: 0.25 } };
    var VS_RANGE = { 'm/s': 5, 'ft/min': 1000 };
    var HORIZON = { width: 220, height: 160, compactWidth: 140, compactHeight: 100, pxPerDegree: 2 };
    var HEADING_TAPE = { width: 240, height: 44, compactWidth: 160, compactHeight: 36, span: 60, box: 44 };
    var LABEL_CLEARANCE = 6;        // a tape label this close to the readout box is hidden

    /** A setting of the element (#1289) as a number above 0, or the fallback. */
    function numberSetting(ctx, name, fallback) {
        var s = ctx.element && ctx.element.settings;
        var v = s && s[name] !== undefined && s[name] !== '' ? Number(s[name]) : NaN;
        return isFinite(v) && v > 0 ? v : fallback;
    }

    /** A setting that may be negative or zero (a dial's lowest value). */
    function signedSetting(ctx, name, fallback) {
        var s = ctx.element && ctx.element.settings;
        var v = s && s[name] !== undefined && s[name] !== '' ? Number(s[name]) : NaN;
        return isFinite(v) ? v : fallback;
    }

    function compactOf(ctx) {
        var s = ctx.element && ctx.element.settings;
        return !!(s && s.compact === 'true');
    }

    /** A value with its sign, as a climb or a camera angle reads: +2.5, -1, 0. */
    function signed(v) { return (v > 0 ? '+' : '') + v; }

    /**
     * Where a tape's ticks lie for a value: y grows downwards and 0 is the
     * readout box, so a higher value sits above it. A label inside the box's
     * clearance is hidden, so the current value is always legible; `floor`
     * stops the tape (a speed tape at zero).
     */
    function tapeTicks(value, step, scale, height, box, floor) {
        var half = height / 2;
        var reach = half / scale;
        var minor = step / 2;
        var from = Math.ceil((value - reach) / minor) * minor;
        var ticks = [];
        for (var v = from; v <= value + reach + 1e-9; v += minor) {
            var at = Number(v.toFixed(6));
            if (floor !== null && at < floor - 1e-9) continue;
            var y = round1((value - at) * scale);
            var major = Math.abs(at / step - Math.round(at / step)) < 1e-6;
            var hidden = Math.abs(y) < box / 2 + LABEL_CLEARANCE;
            ticks.push({ value: at, y: y, major: major, label: major && !hidden ? String(Number(at.toFixed(3))) : '' });
        }
        return ticks;
    }

    function speedTapeFace(ctx) {
        var unit = SPEED_TAPE[unitOf(ctx, 'speed')] ? unitOf(ctx, 'speed') : 'm/s';
        var compact = compactOf(ctx);
        var height = compact ? TAPE.compactHeight : TAPE.height;
        var box = compact ? TAPE.compactBox : TAPE.box;
        var step = numberSetting(ctx, 'step', SPEED_TAPE[unit].step);
        var scale = numberSetting(ctx, 'scale', SPEED_TAPE[unit].scale);
        var speed = ctx.values.speed;
        if (off(ctx, speed)) return { off: true, text: '', unit: unit, ticks: [], compact: compact, height: height, box: box };
        var v = speed * SPEED[unit].factor;
        return { off: false, text: String(Math.round(v)), unit: unit, compact: compact, height: height, box: box,
            ticks: tapeTicks(v, step, scale, height, box, 0) };
    }

    function altitudeTapeFace(ctx) {
        var unit = unitOf(ctx, 'altitude') === 'ft' ? 'ft' : 'm';
        var compact = compactOf(ctx);
        var height = compact ? TAPE.compactHeight : TAPE.height;
        var box = compact ? TAPE.compactBox : TAPE.box;
        var step = numberSetting(ctx, 'step', ALT_TAPE[unit].step);
        var scale = numberSetting(ctx, 'scale', ALT_TAPE[unit].scale);
        var metres = ctx.values.altitude;
        if (off(ctx, metres)) return { off: true, text: '', unit: unit, ticks: [], compact: compact, height: height, box: box };
        var v = unit === 'ft' ? metres * FEET_PER_METRE : metres;
        return { off: false, text: String(Math.round(v)), unit: unit, compact: compact, height: height, box: box,
            ticks: tapeTicks(v, step, scale, height, box, null) };
    }

    /** The vertical speed bar grows from zero and stops at the scale's end; the number tells the true value. */
    function verticalSpeedScaleFace(ctx) {
        var unit = CLIMB[unitOf(ctx, 'climb')] ? unitOf(ctx, 'climb') : 'm/s';
        var range = numberSetting(ctx, 'range', VS_RANGE[unit]);
        var compact = compactOf(ctx);
        var height = compact ? TAPE.compactHeight : TAPE.height;
        var climb = ctx.values.climb;
        if (off(ctx, climb)) return { off: true, fraction: 0, text: '', unit: unit, range: range, compact: compact, height: height };
        var v = climb * CLIMB[unit].factor;
        return { off: false, fraction: clamp(v / range, -1, 1), text: signed(round1(v)), unit: unit, range: range,
            compact: compact, height: height };
    }

    /**
     * The horizon line rolls against the roll and moves with the pitch. With a
     * field of view (degrees from the frame's top to its bottom) it moves as
     * far as the real horizon does in a camera picture of that view.
     */
    function horizonFace(ctx) {
        var compact = compactOf(ctx);
        var width = compact ? HORIZON.compactWidth : HORIZON.width;
        var height = compact ? HORIZON.compactHeight : HORIZON.height;
        var fov = numberSetting(ctx, 'fov', 0);
        var perDegree = fov > 0 ? height / fov : HORIZON.pxPerDegree;
        var roll = ctx.values.roll;
        var pitch = ctx.values.pitch;
        if (off(ctx, roll) || off(ctx, pitch)) {
            return { off: true, rotation: 0, offset: 0, perDegree: perDegree, width: width, height: height, compact: compact };
        }
        return { off: false, rotation: -roll, offset: round1(clamp(pitch, -90, 90) * perDegree), perDegree: perDegree,
            width: width, height: height, compact: compact };
    }

    /** -180..180: how far a direction lies right (+) or left (-) of another. */
    function wrap180(v) { var w = wrap360(v); return w > 180 ? w - 360 : w; }

    function compassName(d) {
        var names = { 0: 'N', 90: 'E', 180: 'S', 270: 'W' }; // i18n-exempt: compass points, as a compass prints them
        return names[d] || String(d / 10);
    }

    /**
     * A compass band: ticks every 5°, labels every 10° (every 30° when the
     * span is wide), the heading in the readout box, and an optional second
     * mark for another direction (a camera's bearing), pinned to the band's
     * edge when it lies outside the span.
     */
    function headingTapeFace(ctx) {
        var compact = compactOf(ctx);
        var width = compact ? HEADING_TAPE.compactWidth : HEADING_TAPE.width;
        var span = Math.min(numberSetting(ctx, 'span', HEADING_TAPE.span), 360);
        var perDegree = width / span;
        var labelEvery = span > 120 ? 30 : 10;
        var heading = ctx.values.heading;
        if (off(ctx, heading)) return { off: true, text: '', ticks: [], bearing: null, width: width, compact: compact };
        var h = wrap360(heading);
        var ticks = [];
        var from = Math.ceil((h - span / 2) / 5) * 5;
        for (var d = from; d <= h + span / 2 + 1e-9; d += 5) {
            var x = round1((d - h) * perDegree);
            var dir = wrap360(d);
            var major = dir % labelEvery === 0;
            var hidden = Math.abs(x) < HEADING_TAPE.box / 2 + LABEL_CLEARANCE;
            ticks.push({ x: x, major: major, label: major && !hidden ? compassName(dir) : '' });
        }
        var bearing = null;
        var b = ctx.values.bearing;
        if (isNumber(b)) {
            var delta = wrap180(b - h);
            var limit = width / 2;
            var bx = delta * perDegree;
            bearing = { x: round1(clamp(bx, -limit, limit)), beyond: Math.abs(bx) > limit };
        }
        return { off: false, text: ('00' + (Math.round(h) % 360)).slice(-3), ticks: ticks, bearing: bearing, width: width, compact: compact };
    }

    /** The camera's azimuth from the nose, -180..180, as a needle and wedge on a dial. */
    function cameraAzimuthFace(ctx) {
        var compact = compactOf(ctx);
        var az = ctx.values.azimuth;
        if (off(ctx, az)) return { off: true, angle: 0, text: '', compact: compact };
        var a = wrap180(az);
        return { off: false, angle: round1(a), text: signed(Math.round(a)) + '°', compact: compact }; // i18n-exempt: degrees
    }

    /** The camera's elevation on an arc from `max` (up) to `min` (down), clamped to it. */
    function cameraElevationFace(ctx) {
        var compact = compactOf(ctx);
        var min = signedSetting(ctx, 'min', -90);
        var max = signedSetting(ctx, 'max', 20);
        if (max <= min) { min = -90; max = 20; }
        var el = ctx.values.elevation;
        if (off(ctx, el)) return { off: true, angle: clamp(0, min, max), text: '', min: min, max: max, compact: compact };
        return { off: false, angle: round1(clamp(el, min, max)), text: signed(Math.round(el)) + '°', min: min, max: max, compact: compact }; // i18n-exempt: degrees
    }

    // ---- drawing: modern instruments ----------------------------------------

    function modernFrame(kind, width, height, compact, children) {
        return svg('svg', {
            viewBox: (-width / 2) + ' ' + (-height / 2) + ' ' + width + ' ' + height, // i18n-exempt: an SVG viewBox
            width: width, height: height, role: 'img',
            'class': 'bowire-fm bowire-fm-' + kind + (compact ? ' bowire-fm-compact' : ''),
        }, children);
    }

    function setOff(node, isOff) {
        var cls = node.getAttribute ? (node.getAttribute('class') || '') : '';
        var next = cls.replace(/\s*bowire-fm-is-off/g, '') + (isOff ? ' bowire-fm-is-off' : '');
        if (next !== cls) node.setAttribute('class', next);
    }

    function clear(group) { while (group.firstChild) group.removeChild(group.firstChild); }

    /** The box the current value reads in, and its unit beneath. */
    function valueBox(x, w, h) {
        var text = label(x, 0, '', 'bowire-fm-readout');
        return { nodes: [svg('rect', { x: x - w / 2, y: -h / 2, width: w, height: h, rx: 3, 'class': 'bowire-fm-box' }), text], text: text };
    }

    // A tape: the ticks run past a fixed box; labels sit on the outer side
    // (left of a speed tape, right of an altitude tape).
    function drawTape(kind, ctx, faceOf, outer) {
        var f0 = faceOf(ctx);
        var width = f0.compact ? TAPE.compactWidth : TAPE.width;
        var height = f0.height;
        var side = outer === 'left' ? -1 : 1;
        var edge = -side * width / 2 + side * 2;        // the inner edge, where ticks start
        var ticks = svg('g', { 'class': 'bowire-fm-ticks' }, []);
        var box = valueBox(side * 4, width - 8, f0.box);
        var unit = label(0, height / 2 - 6, '', 'bowire-fm-unit');
        var node = modernFrame(kind, width, height, f0.compact, [
            svg('line', { x1: edge, y1: -height / 2, x2: edge, y2: height / 2, 'class': 'bowire-fm-line' }),
            ticks].concat(box.nodes, [unit]));
        node.__fi = function (c) {
            var f = faceOf(c);
            clear(ticks);
            f.ticks.forEach(function (tk) {
                var len = tk.major ? 10 : 5;
                ticks.appendChild(svg('line', { x1: edge, y1: tk.y, x2: edge + side * len, y2: tk.y, 'class': 'bowire-fm-line' }));
                if (tk.label) {
                    var l = label(edge + side * 14, tk.y, tk.label, 'bowire-fm-scale');
                    l.setAttribute('text-anchor', side > 0 ? 'start' : 'end');
                    ticks.appendChild(l);
                }
            });
            setText(box.text, f.text);
            setText(unit, f.unit);
            setOff(node, f.off);
        };
        node.__fi(ctx);
        return node;
    }

    function drawVerticalSpeedScale(ctx) {
        var f0 = verticalSpeedScaleFace(ctx);
        var width = f0.compact ? 36 : 46;
        var height = f0.height;
        var half = height / 2 - 14;
        var x = -width / 2 + 6;
        var marks = svg('g', {}, []);
        var bar = svg('rect', { x: x - 3, y: 0, width: 6, height: 0, 'class': 'bowire-fm-bar' });
        var text = label(0, -height / 2 + 7, '', 'bowire-fm-readout');
        var unit = label(0, height / 2 - 6, '', 'bowire-fm-unit');
        var node = modernFrame('vertical-speed-scale', width, height, f0.compact, [
            svg('line', { x1: x, y1: -half, x2: x, y2: half, 'class': 'bowire-fm-line' }), marks, bar, text, unit]);
        var drawnFor = '';
        node.__fi = function (c) {
            var f = verticalSpeedScaleFace(c);
            var key = f.range + '|' + f.unit;
            if (key !== drawnFor) {
                clear(marks);
                [-1, -0.5, 0, 0.5, 1].forEach(function (m) {
                    var y = round1(-m * half);
                    marks.appendChild(svg('line', { x1: x, y1: y, x2: x + (m === 0 ? 9 : 6), y2: y, 'class': 'bowire-fm-line' }));
                    if (m !== 0.5 && m !== -0.5) {
                        var l = label(x + 12, y, String(round1(Math.abs(f.range * m))), 'bowire-fm-scale');
                        l.setAttribute('text-anchor', 'start');
                        marks.appendChild(l);
                    }
                });
                drawnFor = key;
            }
            var h = round1(Math.abs(f.fraction) * half);
            bar.setAttribute('y', f.fraction >= 0 ? -h : 0);
            bar.setAttribute('height', h);
            setText(text, f.text);
            setText(unit, f.unit);
            setOff(node, f.off);
        };
        node.__fi(ctx);
        return node;
    }

    function drawHorizon(ctx) {
        var f0 = horizonFace(ctx);
        var w = f0.width;
        var h = f0.height;
        var ladder = [];
        [-20, -10, 10, 20].forEach(function (p) {
            var y = -p * f0.perDegree;
            var halfLen = p % 20 === 0 ? 24 : 14;
            ladder.push(svg('line', { x1: -halfLen, y1: y, x2: halfLen, y2: y, 'class': 'bowire-fm-line bowire-fm-ladder' }));
        });
        var line = svg('g', {}, [svg('line', { x1: -w * 2, y1: 0, x2: w * 2, y2: 0, 'class': 'bowire-fm-line bowire-fm-horizon' })].concat(ladder));
        var id = 'bowire-fm-clip-' + (++clipIds);
        var node = modernFrame('horizon', w, h, f0.compact, [
            svg('defs', {}, [svg('clipPath', { id: id }, [svg('rect', { x: -w / 2, y: -h / 2, width: w, height: h })])]),
            svg('g', { 'clip-path': 'url(#' + id + ')' }, [line]),
            // The fixed aircraft symbol: a crosshair in the centre.
            svg('path', { d: 'M -30 0 L -10 0 M 10 0 L 30 0 M 0 -8 L 0 8', 'class': 'bowire-fm-line bowire-fm-aircraft' }),
        ]);
        node.__fi = function (c) {
            var f = horizonFace(c);
            line.setAttribute('transform', rotate(f.rotation) + ' translate(0 ' + f.offset + ')'); // i18n-exempt: an SVG transform
            setOff(node, f.off);
        };
        node.__fi(ctx);
        return node;
    }

    function drawHeadingTape(ctx) {
        var f0 = headingTapeFace(ctx);
        var w = f0.width;
        var h = f0.compact ? HEADING_TAPE.compactHeight : HEADING_TAPE.height;
        var base = h / 2 - 2;
        var ticks = svg('g', {}, []);
        var bearing = svg('path', { d: 'M 0 ' + (base - 12) + ' L -5 ' + base + ' L 5 ' + base + ' Z', 'class': 'bowire-fm-bearing' });
        var box = valueBox(0, HEADING_TAPE.box, 18);
        box.nodes[0].setAttribute('y', -h / 2);
        box.text.setAttribute('y', -h / 2 + 9);
        var node = modernFrame('heading-tape', w, h, f0.compact, [
            svg('line', { x1: -w / 2, y1: base, x2: w / 2, y2: base, 'class': 'bowire-fm-line' }),
            ticks, bearing].concat(box.nodes));
        node.__fi = function (c) {
            var f = headingTapeFace(c);
            clear(ticks);
            f.ticks.forEach(function (tk) {
                ticks.appendChild(svg('line', { x1: tk.x, y1: base, x2: tk.x, y2: base - (tk.major ? 9 : 5), 'class': 'bowire-fm-line' }));
                if (tk.label) ticks.appendChild(label(tk.x, base - 17, tk.label, 'bowire-fm-scale'));
            });
            show(bearing, !!f.bearing);
            if (f.bearing) {
                bearing.setAttribute('transform', 'translate(' + f.bearing.x + ' 0)'); // i18n-exempt: an SVG transform
                bearing.setAttribute('class', 'bowire-fm-bearing' + (f.bearing.beyond ? ' bowire-fm-bearing-beyond' : ''));
            }
            setText(box.text, f.text);
            setOff(node, f.off);
        };
        node.__fi(ctx);
        return node;
    }

    function arcPath(from, to, radius) {
        var a = polar(from, radius);
        var b = polar(to, radius);
        var large = Math.abs(to - from) > 180 ? 1 : 0;
        return 'M ' + a.x + ' ' + a.y + ' A ' + radius + ' ' + radius + ' 0 ' + large + ' 1 ' + b.x + ' ' + b.y;
    }

    // Camera azimuth: the nose up, the camera's direction as a needle with a wedge.
    function drawCameraAzimuth(ctx) {
        var f0 = cameraAzimuthFace(ctx);
        var size = f0.compact ? 80 : 120;
        var r = size / 2 - 8;
        var marks = [svg('circle', { r: r, 'class': 'bowire-fm-line bowire-fm-ring' })];
        for (var a = 0; a < 360; a += 30) marks.push(tick(a, r - (a % 90 === 0 ? 8 : 4), r, 'bowire-fm-line'));
        var w0 = polar(-15, r - 2);
        var w1 = polar(15, r - 2);
        var wedge = svg('path', {
            d: 'M 0 0 L ' + w0.x + ' ' + w0.y + ' A ' + (r - 2) + ' ' + (r - 2) + ' 0 0 1 ' + w1.x + ' ' + w1.y + ' Z', // i18n-exempt: an SVG path
            'class': 'bowire-fm-wedge' });
        var hand = svg('line', { x1: 0, y1: 0, x2: 0, y2: -(r - 2), 'class': 'bowire-fm-line bowire-fm-needle' });
        var pointer = svg('g', {}, [wedge, hand]);
        var nose = svg('path', { d: 'M 0 ' + (-r - 6) + ' L -4 ' + (-r + 2) + ' L 4 ' + (-r + 2) + ' Z', 'class': 'bowire-fm-nose' });
        var text = label(0, r * 0.45, '', 'bowire-fm-readout');
        var node = modernFrame('camera-azimuth', size, size, f0.compact, marks.concat([pointer, nose, text]));
        node.__fi = function (c) {
            var f = cameraAzimuthFace(c);
            pointer.setAttribute('transform', rotate(f.angle));
            setText(text, f.text);
            setOff(node, f.off);
        };
        node.__fi(ctx);
        return node;
    }

    // Camera elevation: an arc from the highest (up) to the lowest angle (down),
    // horizontal pointing right; the needle at the camera's elevation.
    function drawCameraElevation(ctx) {
        var f0 = cameraElevationFace(ctx);
        var size = f0.compact ? 80 : 120;
        var r = size / 2 - 10;
        // polar() measures from straight up, clockwise: horizontal right is 90°.
        var toPolar = function (deg) { return 90 - deg; };
        var scale = svg('g', {}, []);
        var hand = svg('line', { x1: 0, y1: 0, x2: r - 2, y2: 0, 'class': 'bowire-fm-line bowire-fm-needle' });
        var text = label(-r * 0.35, r * 0.55, '', 'bowire-fm-readout');
        var node = modernFrame('camera-elevation', size, size, f0.compact, [scale, hand, text]);
        var drawnFor = '';
        node.__fi = function (c) {
            var f = cameraElevationFace(c);
            var key = f.min + '|' + f.max;
            if (key !== drawnFor) {
                clear(scale);
                scale.appendChild(svg('path', { d: arcPath(toPolar(f.max), toPolar(f.min), r), 'class': 'bowire-fm-line bowire-fm-ring' }));
                var marks = [f.max, 0, f.min].filter(function (m, i, all) { return m >= f.min && m <= f.max && all.indexOf(m) === i; });
                marks.forEach(function (m) {
                    scale.appendChild(tick(toPolar(m), r - 8, r, 'bowire-fm-line'));
                    var p = polar(toPolar(m), r - 18);
                    scale.appendChild(label(p.x, p.y, signed(m), 'bowire-fm-scale'));
                });
                drawnFor = key;
            }
            hand.setAttribute('transform', rotate(-f.angle));
            setText(text, f.text);
            setOff(node, f.off);
        };
        node.__fi(ctx);
        return node;
    }

    function update(node, ctx) { if (node && typeof node.__fi === 'function') node.__fi(ctx); }

    var kinds = [
        { kind: 'kuestenlogik.attitude', key: 'attitude', values: ['roll', 'pitch'], face: attitudeFace, render: drawAttitude },
        { kind: 'kuestenlogik.altimeter', key: 'altimeter', values: ['altitude'], face: altimeterFace, render: drawAltimeter },
        { kind: 'kuestenlogik.heading', key: 'heading', values: ['heading'], face: headingFace, render: drawHeading },
        { kind: 'kuestenlogik.speed', key: 'speed', values: ['speed'], face: speedFace,
          render: function (ctx) { return dial('speed', ctx, speedFace, speedScale); } },
        { kind: 'kuestenlogik.vertical-speed', key: 'verticalSpeed', values: ['climb'], face: climbFace,
          render: function (ctx) { return dial('vertical-speed', ctx, climbFace, climbScale); } },
        // #1289: the modern counterparts, with the settings each reads.
        { kind: 'kuestenlogik.speed-tape', key: 'speedTape', values: ['speed'], face: speedTapeFace,
          settings: ['step', 'scale', 'compact'],
          render: function (ctx) { return drawTape('speed-tape', ctx, speedTapeFace, 'left'); } },
        { kind: 'kuestenlogik.altitude-tape', key: 'altitudeTape', values: ['altitude'], face: altitudeTapeFace,
          settings: ['step', 'scale', 'compact'],
          render: function (ctx) { return drawTape('altitude-tape', ctx, altitudeTapeFace, 'right'); } },
        { kind: 'kuestenlogik.vertical-speed-scale', key: 'verticalSpeedScale', values: ['climb'], face: verticalSpeedScaleFace,
          settings: ['range', 'compact'], render: drawVerticalSpeedScale },
        { kind: 'kuestenlogik.horizon', key: 'horizon', values: ['roll', 'pitch'], face: horizonFace,
          settings: ['fov', 'compact'], render: drawHorizon },
        { kind: 'kuestenlogik.heading-tape', key: 'headingTape', values: ['heading', 'bearing'], face: headingTapeFace,
          settings: ['span', 'compact'], render: drawHeadingTape },
        { kind: 'kuestenlogik.camera-azimuth', key: 'cameraAzimuth', values: ['azimuth'], face: cameraAzimuthFace,
          settings: ['compact'], render: drawCameraAzimuth },
        { kind: 'kuestenlogik.camera-elevation', key: 'cameraElevation', values: ['elevation'], face: cameraElevationFace,
          settings: ['min', 'max', 'compact'], render: drawCameraElevation },
    ];

    // #1289: what each setting is, for the Elements tab; labels follow the language.
    var SETTINGS = {
        step: { type: 'number' }, scale: { type: 'number' }, range: { type: 'number' }, fov: { type: 'number' },
        span: { type: 'number', default: HEADING_TAPE.span }, min: { type: 'number', default: -90 },
        max: { type: 'number', default: 20 }, compact: { type: 'check', default: false },
    };

    function settingsOf(names) {
        return (names || []).map(function (name) {
            var d = SETTINGS[name];
            return {
                name: name, type: d.type, default: d.default,
                get label() { return t('control.instrument.setting.' + name); },
            };
        });
    }

    var api = window.BowireExtensions;
    if (!api || typeof api.registerControlElement !== 'function') return;
    kinds.forEach(function (k) {
        api.registerControlElement({
            kind: k.kind,
            // Read when the panel shows it, so it follows the language.
            get label() { return t('control.instrument.' + k.key); },
            values: k.values,
            settings: settingsOf(k.settings),
            face: k.face,
            render: k.render,
            update: update,
        });
    });
})();
