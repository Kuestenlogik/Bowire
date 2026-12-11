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

    function update(node, ctx) { if (node && typeof node.__fi === 'function') node.__fi(ctx); }

    var kinds = [
        { kind: 'kuestenlogik.attitude', key: 'attitude', values: ['roll', 'pitch'], face: attitudeFace, render: drawAttitude },
        { kind: 'kuestenlogik.altimeter', key: 'altimeter', values: ['altitude'], face: altimeterFace, render: drawAltimeter },
        { kind: 'kuestenlogik.heading', key: 'heading', values: ['heading'], face: headingFace, render: drawHeading },
        { kind: 'kuestenlogik.speed', key: 'speed', values: ['speed'], face: speedFace,
          render: function (ctx) { return dial('speed', ctx, speedFace, speedScale); } },
        { kind: 'kuestenlogik.vertical-speed', key: 'verticalSpeed', values: ['climb'], face: climbFace,
          render: function (ctx) { return dial('vertical-speed', ctx, climbFace, climbScale); } },
    ];

    var api = window.BowireExtensions;
    if (!api || typeof api.registerControlElement !== 'function') return;
    kinds.forEach(function (k) {
        api.registerControlElement({
            kind: k.kind,
            // Read when the panel shows it, so it follows the language.
            get label() { return t('control.instrument.' + k.key); },
            values: k.values,
            face: k.face,
            render: k.render,
            update: update,
        });
    });
})();
