// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1189 — a game controller or joystick moves the panel's elements. Each
// mapping reads one axis or button, as the browser's Gamepad API numbers
// them, and moves one element input the way the on-screen element would, so
// dead zone, scaling, rate limit and dead man apply alike. The controller is
// read once an animation frame, only while the panel has control and the tab is
// visible. A springing element at rest lets go; the controller in use
// disconnecting, a hidden tab or releasing control lets go of everything it held.
// #1191: a push-button mapped from several controls is down while any is.
// Where each control stands when polling starts is its rest (a trigger
// reported as an axis rests at -1): taking control never sends a control that has
// not moved.

// A button or axis past this counts as pressed: a stepper steps, a toggle flips.
var BOWIRE_CONTROL_PAD_PRESS = 0.5;
var BOWIRE_CONTROL_PAD_SOURCES = ['axis', 'button']; // i18n-exempt: wire values of GamepadMapping.source

function bowireControlPads() {
    if (typeof navigator === 'undefined' || !navigator.getGamepads) return [];
    return Array.prototype.slice.call(navigator.getGamepads() || [])
        .filter(function (p) { return p && p.connected !== false; });
}

function bowireControlPadInUse() {
    var pads = bowireControlPads();
    var want = bowireControl.pad.index;
    return pads.find(function (p) { return want === null || p.index === want; }) || null;
}

/** A mapping's value: an axis -1..1, a button 0..1, turned around by invert. */
function bowireControlPadRaw(pad, mapping) {
    var v;
    if (mapping.source === 'button') {
        var b = pad.buttons[mapping.index];
        v = b === undefined ? 0 : (typeof b === 'object' ? b.value : Number(b));
        v = Math.max(0, Math.min(1, v || 0));
        return mapping.invert ? 1 - v : v;
    }
    v = Number(pad.axes[mapping.index]) || 0;
    v = Math.max(-1, Math.min(1, v));
    return mapping.invert ? -v : v;
}

/** Below this an element counts as at rest: the larger of the default and its bindings' dead zones. */
function bowireControlPadRest(element) {
    return bowireControlBindingsOf(element).reduce(function (zone, b) {
        return Math.max(zone, Number(b.deadZone) || 0);
    }, BOWIRE_CONTROL_DEFAULT_DEAD_ZONE);
}

/** The mappings grouped by the element they move, in panel order. */
function bowireControlPadGroups() {
    var s = bowireControl;
    var groups = [];
    s.elements.forEach(function (element) {
        var inputs = bowireControlElementInputs(element);
        var maps = s.gamepad.filter(function (m) { return inputs.indexOf(m.input) >= 0; });
        if (maps.length) groups.push({ element: element, maps: maps });
    });
    return groups;
}

function bowireControlPadSlider(element, value) {
    var slider = document.getElementById(bowireControlElementKey(element, element.orientation === 'vertical' ? 'v' : 'h'));
    if (slider) slider.value = String(value);
}

/** #1209 — where a latching element's bindings send their neutral, per axis of the controller's value. */
function bowireControlPadNeutral(e) {
    var bindings = bowireControlBindingsOf(e);
    if (!bowireControlIsStick(e.kind)) return { v: bindings.length ? bowireControlNeutralRaw(bindings[0], e) : 0 };
    var at = { x: 0, y: 0 };
    bindings.forEach(function (b) {
        var axis = b.input.slice(e.id.length + 1);
        if (axis === 'x' || axis === 'y') at[axis] = bowireControlNeutralRaw(b, e);
    });
    return at;
}

/**
 * #1209 — whether a held latching element has now passed through its neutral:
 * every axis at it, or across it since the last reading (a fast move can skip
 * the frame at neutral).
 */
function bowireControlPadThrough(e, value, gate) {
    var neutral = bowireControlPadNeutral(e);
    var v = bowireControlIsStick(e.kind) ? value : { v: value };
    var rest = bowireControlPadRest(e);
    var through = true;
    Object.keys(neutral).forEach(function (axis) {
        if (gate.done[axis]) return;
        var d = v[axis] - neutral[axis];
        var below = d < 0;
        if (Math.abs(d) <= rest || (gate.side[axis] !== undefined && below !== gate.side[axis])) gate.done[axis] = true;
        else {
            gate.side[axis] = below;
            through = false;
        }
    });
    return through;
}

/** #1209 — inControl: every latching stick and lever the controller moves is held until it passes through neutral. */
function bowireControlPadGate() {
    var s = bowireControl;
    var p = s.pad;
    p.gate = {};
    bowireControlPadGroups().forEach(function (group) {
        var e = group.element;
        if ((bowireControlIsStick(e.kind) || e.kind === 'lever') && !bowireControlSprings(e)) p.gate[e.id] = { side: {}, done: {} };
    });
}

/** #1209 — the labels of the controls still to be centred before the controller moves them. */
function bowireControlPadHeldLabels() {
    var s = bowireControl;
    var gate = s.pad.gate || {};
    if (!s.inControl) return [];
    return s.elements.filter(function (e) { return gate[e.id]; }).map(function (e) { return e.label || e.id; });
}

/** A stick or a lever: where the controller puts it, or nothing while a springing one rests. */
function bowireControlPadMove(group, pad, first) {
    var s = bowireControl;
    var p = s.pad;
    var e = group.element;
    var value;
    if (bowireControlIsStick(e.kind)) {
        value = { x: 0, y: 0 };
        group.maps.forEach(function (m) { value[m.input.slice(e.id.length + 1)] = bowireControlPadRaw(pad, m); });
    } else {
        var m = group.maps[0];
        value = bowireControlPadRaw(pad, m);
        // A one-way lever runs 0..1: an axis spans its whole travel.
        if (!e.centered && m.source === 'axis') value = (value + 1) / 2;
    }
    var key = JSON.stringify(value);
    var changed = p.last[e.id] !== key;
    p.last[e.id] = key;
    // Where it stood when reading started is its rest: a trigger reported as an axis rests at -1.
    if (first) p.base[e.id] = value;
    if (!bowireControlSprings(e)) {
        var gate = p.gate && p.gate[e.id];
        if (gate && s.inControl) {
            if (!bowireControlPadThrough(e, value, gate)) return;
            // Taken over at neutral: from the next move on, it sends where it stands.
            delete p.gate[e.id];
            render();
            return;
        }
        if (first || !changed) return;
        if (bowireControlIsStick(e.kind)) bowireControlMoveStick(e, value.x, value.y);
        else { bowireControlMoveLever(e, value); bowireControlPadSlider(e, value); }
        return;
    }
    var base = p.base[e.id];
    var size = bowireControlIsStick(e.kind) ? Math.max(Math.abs(value.x), Math.abs(value.y)) : Math.abs(value);
    var moved = base === undefined ? size
        : bowireControlIsStick(e.kind) ? Math.max(Math.abs(value.x - base.x), Math.abs(value.y - base.y)) : Math.abs(value - base);
    var rest = bowireControlPadRest(e);
    if (size <= rest || moved <= rest) {
        if (p.held[e.id]) {
            delete p.held[e.id];
            bowireControlLetGo(e);
        }
        return;
    }
    if (!changed && p.held[e.id]) return;
    p.held[e.id] = true;
    if (bowireControlIsStick(e.kind)) bowireControlMoveStick(e, value.x, value.y);
    else { bowireControlMoveLever(e, value); bowireControlPadSlider(e, value); }
}

/** A stepper, toggle or button: acts on a press, a button also on its release. */
function bowireControlPadPress(group, pad, first) {
    var s = bowireControl;
    var p = s.pad;
    var e = group.element;
    var redraw = false;
    if (e.kind === 'button') {
        // #1191 — a push-button is down while any control mapped onto it is.
        var any = group.maps.some(function (m) { return Math.abs(bowireControlPadRaw(pad, m)) > BOWIRE_CONTROL_PAD_PRESS; });
        var anyKey = e.id + '#any';
        var wasAny = p.down[anyKey];
        p.down[anyKey] = any;
        if (first) return false;
        if (any && !wasAny) {
            p.held[e.id] = true;
            s.held[e.id] = true;
            bowireControlInput(e.id, true);
        } else if (!any && wasAny && p.held[e.id]) {
            delete p.held[e.id];
            bowireControlLetGo(e);
        }
        return false;
    }
    group.maps.forEach(function (m, i) {
        var raw = bowireControlPadRaw(pad, m);
        var down = Math.abs(raw) > BOWIRE_CONTROL_PAD_PRESS;
        var key = e.id + '#' + i;
        var was = p.down[key];
        p.down[key] = down;
        if (first) return;
        if (!down || was) return;
        if (e.kind === 'stepper') bowireControlStep(e, m.step || (raw < 0 ? -1 : 1));
        else if (e.kind === 'toggle') bowireControlFlip(e);
        redraw = true;
    });
    return redraw;
}

/** Read the controller once and move what it maps. */
function bowireControlPadApply(pad) {
    var p = bowireControl.pad;
    var first = !p.seen;
    p.seen = true;
    var redraw = false;
    bowireControlPadGroups().forEach(function (group) {
        var kind = group.element.kind;
        if (bowireControlIsStick(kind) || kind === 'lever') bowireControlPadMove(group, pad, first);
        else if (bowireControlPadPress(group, pad, first)) redraw = true;
    });
    if (redraw) render();
}

/**
 * Let go of everything the controller holds, at once: once nothing is held
 * the operation is released, which sends neutral on every dead-man binding.
 * What it read is forgotten, so where the controls stand next counts as rest.
 */
function bowireControlPadLetGoAll() {
    var s = bowireControl;
    var p = s.pad;
    var ids = Object.keys(p.held);
    p.held = {};
    p.last = {};
    p.down = {};
    p.base = {};
    p.seen = false;
    p.hadControl = false;
    p.gate = {};
    if (!ids.length) return;
    var elements = ids.map(function (id) { return s.elements.find(function (e) { return e.id === id; }); }).filter(Boolean);
    elements.forEach(function (e) {
        delete s.held[e.id];
        if (e.kind === 'lever') { s.values[e.id] = 0; bowireControlPadSlider(e, 0); }
        else if (bowireControlIsStick(e.kind)) { s.values[e.id] = { x: 0, y: 0 }; bowireControlKnob(e); }
    });
    if (!s.inControl || !s.operation) return;
    // A button goes up on every binding: a release only neutralises the dead-man ones.
    elements.forEach(function (e) { if (e.kind === 'button') bowireControlInput(e.id, false); });
    if (Object.keys(s.held).length === 0) {
        s.operation.release();
        return;
    }
    elements.forEach(function (e) {
        if (e.kind !== 'button') bowireControlBindingsOf(e).forEach(function (b) { s.operation.input(b.id, b.neutral); });
    });
}

/** In control, the controller steers; watching (#1209), it moves the deck as a pre-flight check and sends nothing. */
function bowireControlPadShouldRun() {
    var s = bowireControl;
    var visible = typeof document === 'undefined' || document.visibilityState !== 'hidden';
    var live = s.inControl ? !!s.operation : s.mode === 'watch';
    return live && s.gamepad.length > 0 && visible;
}

function bowireControlPadTick() {
    var p = bowireControl.pad;
    p.frame = 0;
    if (!bowireControlPadShouldRun()) {
        bowireControlPadLetGoAll();
        return;
    }
    // The next frame is asked for first: a press that redraws the panel finds the loop running.
    p.frame = requestAnimationFrame(bowireControlPadTick);
    // #1209 — the moment the panel has control, latching controls away from neutral are held.
    var s = bowireControl;
    if (s.inControl && !p.hadControl) bowireControlPadGate();
    p.hadControl = s.inControl;
    var pad = bowireControlPadInUse();
    p.using = pad ? pad.index : null;
    if (pad) bowireControlPadApply(pad);
    else bowireControlPadLetGoAll();
}

/**
 * #1191 — a controller went away: let go at once when it is the one that
 * drives the panel; a spare one that leaves changes nothing but the list.
 */
function bowireControlPadDisconnected(ev) {
    var p = bowireControl.pad;
    var gone = ev && ev.gamepad;
    var spare = gone && typeof gone.index === 'number' && p.using !== undefined && p.using !== null && gone.index !== p.using;
    if (!spare) bowireControlPadLetGoAll();
    render();
}

/** Start reading the controller when the panel has control and something is mapped. */
function bowireControlStartPad() {
    var p = bowireControl.pad;
    if (p.frame || !bowireControlPadShouldRun()) return;
    p.seen = false;
    p.frame = requestAnimationFrame(bowireControlPadTick);
}

function bowireControlStopPad() {
    var p = bowireControl.pad;
    if (p.frame) cancelAnimationFrame(p.frame);
    p.frame = 0;
    bowireControlPadLetGoAll();
}

// A hidden tab gets no animation frames: let go now rather than when it comes back.
function bowireControlPadVisibility() {
    if (typeof document !== 'undefined' && document.visibilityState === 'hidden') bowireControlStopPad();
    else bowireControlStartPad();
}

/** A new mapping: the first input onto the first axis. */
function bowireControlAddMapping() {
    var s = bowireControl;
    var inputs = bowireControlInputChoices();
    if (!inputs.length) return;
    s.gamepad.push({ input: inputs[0], source: 'axis', index: 0, invert: false, step: 0 });
    s.gen++;
}

function bowireControlRemoveMapping(index) {
    bowireControl.gamepad.splice(index, 1);
    bowireControl.gen++;
}

function bowireControlMappingCell(mapping, index, field, kind) {
    var attrs = { id: bowireControlFieldId('g', index, field), 'aria-label': mapping.input + ' ' + field, disabled: bowireControlLocked() };
    if (kind === 'check') {
        attrs.type = 'checkbox';
        attrs.checked = mapping[field] ? 'checked' : null;
        attrs.onChange = function (ev) { mapping[field] = !!ev.target.checked; };
    } else {
        attrs.type = 'number';
        attrs.step = '1';
        attrs.min = field === 'index' ? '0' : '-1';
        attrs.max = field === 'index' ? '63' : '1';
        attrs.value = String(mapping[field] || 0);
        attrs.className = 'bowire-settings-input bowire-control-number';
        attrs.onChange = function (ev) { mapping[field] = Math.round(Number(ev.target.value) || 0); };
    }
    return el('td', {}, el('input', attrs));
}

/** The controllers the browser shows, which one drives the panel, and the mappings. */
function bowireControlRenderGamepad() {
    var s = bowireControl;
    var pads = bowireControlPads();
    var inputs = bowireControlInputChoices().map(function (i) { return { value: i, label: i }; });
    var sources = BOWIRE_CONTROL_PAD_SOURCES.map(function (v) { return { value: v, label: t('control.padSource.' + v) }; });
    var head = el('tr', {}, ['input', 'source', 'index', 'invert', 'step', 'remove']
        .map(function (k) { return el('th', {}, k === 'remove' ? '' : t('control.col.' + k)); }));
    var rows = s.gamepad.map(function (m, i) {
        var known = inputs.some(function (o) { return o.value === m.input; });
        return el('tr', {}, [
            el('td', {}, bowireControlSelect(bowireControlFieldId('g', i, 'input'), m.input + ' input', m.input,
                known ? inputs : [{ value: m.input, label: t('control.unknownInput', { input: m.input }) }].concat(inputs),
                function (v) { m.input = v; })),
            el('td', {}, bowireControlSelect(bowireControlFieldId('g', i, 'source'), m.input + ' source', m.source, sources,
                function (v) { m.source = v; })),
            bowireControlMappingCell(m, i, 'index', 'number'),
            bowireControlMappingCell(m, i, 'invert', 'check'),
            bowireControlMappingCell(m, i, 'step', 'number'),
            bowireControlRemoveCell(bowireControlFieldId('g', i, 'remove'), t('control.removeMapping') + ' ' + m.input,
                function () { bowireControlRemoveMapping(i); }),
        ]);
    });
    var which = pads.length > 1
        ? el('label', {}, [t('control.gamepadUse'), el('select', {
            className: 'bowire-settings-select', 'aria-label': t('control.gamepadUse'),
            onChange: function (ev) { s.pad.index = Number(ev.target.value); bowireControlPadLetGoAll(); render(); },
        }, pads.map(function (p) {
            var mine = s.pad.index === null ? p === pads[0] : p.index === s.pad.index;
            return el('option', { value: String(p.index), selected: mine ? 'selected' : null }, p.id);
        }))])
        : el('span', { className: 'bowire-control-pad-name' }, pads.length ? pads[0].id : t('control.noGamepad'));
    return el('section', { className: 'bowire-control-section' }, [
        el('h3', { className: 'bowire-control-heading' }, t('control.gamepad')),
        el('div', { className: 'bowire-control-hint' }, t('control.gamepadHint')),
        el('div', { className: 'bowire-control-pads' }, which),
        s.gamepad.length
            ? el('div', { className: 'bowire-control-table-wrap' }, el('table', { className: 'bowire-control-bindings' }, [head].concat(rows)))
            : null,
        el('div', { className: 'bowire-control-add' }, el('button', {
            id: 'bowire-control-add-mapping', type: 'button', className: 'bowire-settings-action-btn',
            disabled: bowireControlLocked() || (inputs.length ? null : 'disabled'),
            onClick: function () { bowireControlAddMapping(); render(); },
        }, t('control.addMapping'))),
    ]);
}

if (typeof document !== 'undefined' && document.addEventListener) {
    document.addEventListener('visibilitychange', bowireControlPadVisibility);
}
if (typeof window !== 'undefined' && window.addEventListener) {
    // The list of controllers changes; the next frame finds a lost one gone and lets go.
    window.addEventListener('gamepadconnected', function () { render(); });
    window.addEventListener('gamepaddisconnected', bowireControlPadDisconnected);
}
