// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1185 — the deck: the panel's named elements and what each one sends. A
// binding reads an element: '<element>.x' / '<element>.y' for a stick,
// '<element>' for a lever, stepper, toggle or button. Letting go of a
// springing element sends its neutral values; letting go of the last one held
// releases the operation, and the server's dead man covers a frozen or closed tab.
// Sticks update their own DOM while a pointer drags, so a re-render never
// lands mid-gesture.

var BOWIRE_CONTROL_DEFAULT_DEAD_ZONE = 0.05;
var BOWIRE_CONTROL_KEY_STEP = 0.25;

function bowireControlIsStick(kind) {
    return kind === 'stick_spring' || kind === 'stick_hold';
}

/** An element that goes back to rest when let go: a springing stick or lever, or a button. */
function bowireControlSprings(element) {
    return element.kind === 'stick_spring' || element.kind === 'button' || (element.kind === 'lever' && !!element.springs);
}

/** The inputs an element offers to bindings. */
function bowireControlElementInputs(element) {
    // #1246: an extension's element takes input when its registration says so.
    if (bowireControlIsInstrument(element.kind)) {
        var def = bowireControlExtensionKind(element.kind);
        return def && def.takesInput ? [element.id] : [];
    }
    if (typeof bowireControlIsDisplay === 'function' && bowireControlIsDisplay(element.kind)) return [];
    return bowireControlIsStick(element.kind) ? [element.id + '.x', element.id + '.y'] : [element.id];
}

/** The element an input belongs to; element names hold no dot. */
function bowireControlElementOf(input) {
    var id = String(input || '').split('.')[0];
    return bowireControl.elements.find(function (e) { return e.id === id; }) || null;
}

function bowireControlBindingsOf(element) {
    var inputs = bowireControlElementInputs(element);
    return bowireControl.bindings.filter(function (b) { return inputs.indexOf(b.input) >= 0; });
}

/** A pointer over a pad as -1..1 on each axis; up is positive. */
function bowireControlPadValue(rect, clientX, clientY) {
    var x = ((clientX - rect.left) / rect.width) * 2 - 1;
    var y = 1 - ((clientY - rect.top) / rect.height) * 2;
    return { x: Math.max(-1, Math.min(1, x)), y: Math.max(-1, Math.min(1, y)) };
}

/**
 * What one binding sends for a raw value of its element: a stick or a centred
 * lever -1..1, a one-way lever 0..1, a stepper a whole step, a toggle or
 * button true/false.
 */
function bowireControlValueFor(binding, raw, kind, element) {
    if (kind === 'toggle' || kind === 'button') return raw ? binding.max : binding.min;
    // #1246: an extension's element sends whole steps, as a stepper: with choices, the index of one.
    // #1338: one whose choices a feed reports has no fixed top: the server holds the index to the list.
    if (bowireControlIsInstrument(kind) && binding.choicesFeed && !(binding.choices && binding.choices.length)) return Math.max(binding.min, Math.round(raw));
    if (kind === 'stepper' || bowireControlIsInstrument(kind)) return Math.max(binding.min, Math.min(binding.max, Math.round(raw)));
    if (kind === 'lever' && !(element && element.centered)) {
        return bowireControlScaleUnit(binding.invert ? 1 - raw : raw, binding.min, binding.max);
    }
    var v = bowireControlDeadZone(raw, binding.deadZone || 0);
    if (binding.invert) v = -v;
    return bowireControlScale(v, binding.min, binding.max);
}

/**
 * Send a raw value on every binding of an input; nothing without control.
 * #1215: nothing to a service without a connection; #1217: a release
 * (`release`) is sent all the same, so a button let go after
 * its service went away is not left pressed at the target.
 */
function bowireControlInput(input, raw, release) {
    var s = bowireControl;
    if (!s.inControl || !s.operation) return;
    var element = bowireControlElementOf(input);
    if (!element) return;
    for (var i = 0; i < s.bindings.length; i++) {
        var b = s.bindings[i];
        // #1215: nothing to a service without a connection.
        if (b.input === input && !release && !bowireControlServiceAvailable(b.service)) continue;
        if (b.input === input) s.operation.input(b.id, bowireControlValueFor(b, raw, element.kind, element));
    }
}

function bowireControlKnob(element) {
    var knob = document.getElementById('bowire-control-knob-' + element.id);
    if (!knob) return;
    var v = bowireControl.values[element.id] || { x: 0, y: 0 };
    knob.style.left = ((v.x + 1) / 2 * 100) + '%';
    knob.style.top = ((1 - v.y) / 2 * 100) + '%';
}

function bowireControlMoveStick(element, x, y) {
    bowireControl.values[element.id] = { x: x, y: y };
    if (element.kind === 'stick_spring') bowireControl.held[element.id] = true;
    bowireControlKnob(element);
    bowireControlInput(element.id + '.x', x);
    bowireControlInput(element.id + '.y', y);
}

/**
 * Let go of a springing element. Its bindings go to neutral; once nothing is
 * held, the operation is released, which sends neutral on every dead-man binding.
 */
function bowireControlLetGo(element) {
    var s = bowireControl;
    delete s.held[element.id];
    if (element.kind === 'button') {
        bowireControlInput(element.id, false, true);
        return;
    }
    if (!bowireControlSprings(element)) return;
    if (element.kind === 'lever') {
        s.values[element.id] = 0;
        var slider = document.getElementById(bowireControlElementKey(element, element.orientation === 'vertical' ? 'v' : 'h'));
        if (slider) slider.value = '0';
    } else {
        s.values[element.id] = { x: 0, y: 0 };
        bowireControlKnob(element);
    }
    if (!s.inControl || !s.operation) return;
    if (Object.keys(s.held).length === 0) {
        s.operation.release();
        return;
    }
    bowireControlBindingsOf(element).forEach(function (b) { s.operation.input(b.id, b.neutral); });
}

/** The raw position of an element at which a binding sends its neutral: the inverse of bowireControlValueFor. */
function bowireControlNeutralRaw(binding, element) {
    var unit = binding.max > binding.min ? (binding.neutral - binding.min) / (binding.max - binding.min) : 0;
    if (element.kind === 'lever' && !element.centered) return binding.invert ? 1 - unit : unit;
    var v = unit * 2 - 1;
    return binding.invert ? -v : v;
}

/**
 * #1209 — taking control: every stick and lever stands at the neutral of its bindings,
 * latching ones too, so the next value sent starts from there. Steppers and
 * toggles mirror the target's state and keep it.
 */
function bowireControlTakeNeutral() {
    var s = bowireControl;
    s.elements.forEach(function (e) {
        var bindings = bowireControlBindingsOf(e);
        if (bowireControlIsStick(e.kind)) {
            var at = { x: 0, y: 0 };
            bindings.forEach(function (b) {
                var axis = b.input.slice(e.id.length + 1);
                if (axis === 'x' || axis === 'y') at[axis] = bowireControlNeutralRaw(b, e);
            });
            s.values[e.id] = at;
            bowireControlKnob(e);
        } else if (e.kind === 'lever') {
            s.values[e.id] = bindings.length ? bowireControlNeutralRaw(bindings[0], e) : 0;
            var slider = document.getElementById(bowireControlElementKey(e, e.orientation === 'vertical' ? 'v' : 'h'));
            if (slider) slider.value = String(s.values[e.id]);
        }
    });
}

/**
 * After a neutral: every element with a dead-man binding shows what the target
 * now holds, so the panel never claims a position the target does not have.
 */
function bowireControlShowNeutral() {
    var s = bowireControl;
    s.elements.forEach(function (e) {
        var dead = bowireControlBindingsOf(e).filter(function (b) { return b.deadMan; });
        if (!dead.length) return;
        delete s.held[e.id];
        if (bowireControlIsStick(e.kind)) {
            var at = { x: 0, y: 0 };
            dead.forEach(function (b) { at[b.input.slice(e.id.length + 1)] = bowireControlNeutralRaw(b, e); });
            s.values[e.id] = at;
            bowireControlKnob(e);
        } else if (e.kind === 'lever') {
            s.values[e.id] = bowireControlNeutralRaw(dead[0], e);
            var slider = document.getElementById(bowireControlElementKey(e, e.orientation === 'vertical' ? 'v' : 'h'));
            if (slider) slider.value = String(s.values[e.id]);
        } else if (e.kind === 'stepper') {
            s.values[e.id] = bowireControlStepRange(e).start;
        } else {
            s.values[e.id] = false;
        }
    });
}

function bowireControlElementKey(element, part) {
    return 'bowire-control-el-' + bowireControl.gen + '-' + element.id + (part ? '-' + part : '');
}

function bowireControlRenderPad(element) {
    var dragging = null;
    var v = bowireControl.values[element.id] || { x: 0, y: 0 };
    function move(ev) {
        var p = bowireControlPadValue(ev.currentTarget.getBoundingClientRect(), ev.clientX, ev.clientY);
        bowireControlMoveStick(element, p.x, p.y);
    }
    function letGo() {
        dragging = null;
        bowireControlLetGo(element);
    }
    return el('div', {
        id: bowireControlElementKey(element, 'pad'),
        className: 'bowire-control-pad',
        tabindex: '0',
        role: 'application',
        'aria-label': (element.label || element.id) + ': ' + t('control.stickHint'),
        title: t('control.stickHint'),
        onPointerdown: function (ev) {
            dragging = ev.pointerId;
            // Capture keeps the drag when the pointer leaves the pad; a pointer the browser
            // no longer tracks cannot be captured, and that must not stop the stick.
            try { ev.currentTarget.setPointerCapture(ev.pointerId); } catch { /* not capturable */ }
            move(ev);
        },
        onPointermove: function (ev) { if (dragging === ev.pointerId) move(ev); },
        onPointerup: letGo,
        onPointercancel: letGo,
        onLostpointercapture: letGo,
        onKeydown: function (ev) {
            var now = bowireControl.values[element.id] || { x: 0, y: 0 };
            var x = now.x, y = now.y;
            if (ev.key === ' ' || ev.key === 'Escape') {
                ev.preventDefault();
                if (element.kind === 'stick_spring') bowireControlLetGo(element);
                else bowireControlMoveStick(element, 0, 0);
                return;
            }
            if (ev.key === 'ArrowLeft') x -= BOWIRE_CONTROL_KEY_STEP;
            else if (ev.key === 'ArrowRight') x += BOWIRE_CONTROL_KEY_STEP;
            else if (ev.key === 'ArrowUp') y += BOWIRE_CONTROL_KEY_STEP;
            else if (ev.key === 'ArrowDown') y -= BOWIRE_CONTROL_KEY_STEP;
            else return;
            ev.preventDefault();
            bowireControlMoveStick(element, Math.max(-1, Math.min(1, x)), Math.max(-1, Math.min(1, y)));
        },
    }, el('div', {
        id: 'bowire-control-knob-' + element.id,
        className: 'bowire-control-knob',
        style: 'left:' + ((v.x + 1) / 2 * 100) + '%;top:' + ((1 - v.y) / 2 * 100) + '%',
    }));
}

function bowireControlMoveLever(element, value) {
    bowireControl.values[element.id] = value;
    if (bowireControlSprings(element)) bowireControl.held[element.id] = true;
    bowireControlInput(element.id, value);
}

/** A one-way lever runs 0..1; a centred one -1..1 with its rest in the middle. */
function bowireControlRenderLever(element) {
    var vertical = element.orientation === 'vertical';
    function letGo() { if (bowireControl.held[element.id]) bowireControlLetGo(element); }
    return el('input', {
        id: bowireControlElementKey(element, vertical ? 'v' : 'h'),
        type: 'range', min: element.centered ? '-1' : '0', max: '1', step: '0.01',
        value: String(bowireControl.values[element.id] || 0),
        className: 'bowire-control-lever' + (vertical ? ' bowire-control-vertical' : '')
            + (element.centered ? ' bowire-control-centered' : ''),
        'aria-label': element.label || element.id, 'aria-orientation': vertical ? 'vertical' : null,
        onInput: function (ev) { bowireControlMoveLever(element, Number(ev.target.value)); },
        onPointerup: letGo,
        onPointercancel: letGo,
        onKeyup: letGo,
        onChange: letGo,
    });
}

/** A stepper's range and start come from its first binding. */
function bowireControlStepRange(element) {
    var b = bowireControlBindingsOf(element)[0];
    var min = b ? Math.ceil(b.min) : 0;
    var max = b ? Math.floor(b.max) : 0;
    var start = b ? Math.max(min, Math.min(max, Math.round(b.neutral))) : 0;
    return { min: min, max: max, start: start };
}

function bowireControlStep(element, delta) {
    var range = bowireControlStepRange(element);
    var now = bowireControl.values[element.id];
    if (typeof now !== 'number') now = range.start;
    // #1217: a greyed stepper sends nothing, so it does not move on screen either.
    if (bowireControlElementUnavailable(element)) return now;
    var next = Math.max(range.min, Math.min(range.max, now + delta));
    bowireControl.values[element.id] = next;
    bowireControlInput(element.id, next);
    return next;
}

function bowireControlRenderStepper(element) {
    var range = bowireControlStepRange(element);
    var now = bowireControl.values[element.id];
    if (typeof now !== 'number') now = range.start;
    var vertical = element.orientation === 'vertical';
    var label = element.label || element.id;
    return el('div', {
        id: bowireControlElementKey(element, vertical ? 'v' : 'h'),
        className: 'bowire-control-stepper' + (vertical ? ' bowire-control-stepper-vertical' : ''),
        role: 'group', 'aria-label': label,
    }, [
        el('button', { type: 'button', className: 'bowire-control-step', 'aria-label': t('control.stepDown', { name: label }),
            onClick: function () { bowireControlStep(element, -1); render(); } }, '−'),
        el('output', { className: 'bowire-control-step-value', 'aria-live': 'polite' }, String(now)),
        el('button', { type: 'button', className: 'bowire-control-step', 'aria-label': t('control.stepUp', { name: label }),
            onClick: function () { bowireControlStep(element, 1); render(); } }, '+'),
    ]);
}

function bowireControlRenderToggle(element) {
    var on = !!bowireControl.values[element.id];
    return el('button', {
        id: bowireControlElementKey(element, on ? 'on' : 'off'),
        type: 'button', className: 'bowire-control-toggle' + (on ? ' bowire-control-toggle-on' : ''),
        'aria-pressed': on ? 'true' : 'false',
        onClick: function () {
            bowireControlFlip(element);
            render();
        },
    }, element.label || element.id);
}

/** Flip a toggle and send its new state; #1217: a greyed toggle keeps its state. */
function bowireControlFlip(element) {
    if (bowireControlElementUnavailable(element)) return;
    var on = !bowireControl.values[element.id];
    bowireControl.values[element.id] = on;
    bowireControlInput(element.id, on);
}

function bowireControlRenderButton(element) {
    function letGo() { if (bowireControl.held[element.id]) bowireControlLetGo(element); }
    return el('button', {
        id: bowireControlElementKey(element),
        type: 'button', className: 'bowire-control-button',
        onPointerdown: function () {
            bowireControl.held[element.id] = true;
            bowireControlInput(element.id, true);
        },
        onPointerup: letGo,
        onPointercancel: letGo,
        onPointerleave: letGo,
    }, element.label || element.id);
}

/** #1188 — an instrument: its reading as text, plus a bar, a needle or a lamp by kind. */
function bowireControlRenderDisplay(element) {
    var s = bowireControl;
    var reading = s.readings[element.id] || {};
    var parts = bowireControlDisplayParts(element, bowireControlFeedOf(element.id), reading);
    var text = el('span', {
        id: bowireControlElementKey(element, 'text'), role: 'status',
        className: 'bowire-control-reading' + (reading.error ? ' bowire-control-reading-error' : ''),
    }, reading.error || parts.text);
    var face = null;
    if (element.kind === 'gauge') {
        face = el('div', { className: 'bowire-control-gauge' }, el('div', {
            id: bowireControlElementKey(element, 'fill'), className: 'bowire-control-gauge-fill',
            style: 'width:' + Math.round(parts.fraction * 100) + '%',
        }));
    } else if (element.kind === 'dial') {
        face = el('div', { className: 'bowire-control-dial' }, el('div', {
            id: bowireControlElementKey(element, 'needle'), className: 'bowire-control-needle',
            style: 'transform:' + bowireControlRotation(parts.angle),
        }));
    } else if (element.kind === 'lamp') {
        face = el('div', { id: bowireControlElementKey(element, 'lamp'),
            className: 'bowire-control-lamp' + (parts.on ? ' bowire-control-lamp-on' : '') });
    }
    return el('div', { className: 'bowire-control-display' }, [face, text]);
}

// #1193 — element kinds a UI extension adds. Their names carry a dot, which
// no built-in kind has; the extension's bundle registers how to draw them
// through BowireExtensions.registerControlElement. An element whose
// extension is not loaded keeps its place and its feeds, and says so.

function bowireControlIsInstrument(kind) {
    return String(kind || '').indexOf('.') >= 0;
}

/** The registration of an extension's element kind; null when no loaded extension draws it. */
function bowireControlExtensionKind(kind) {
    var ext = typeof window !== 'undefined' ? window.BowireExtensions : null;
    return ext && typeof ext.controlElement === 'function' ? ext.controlElement(kind) : null;
}

/** Every element kind loaded extensions add, in the order they registered. */
function bowireControlExtensionKinds() {
    var ext = typeof window !== 'undefined' ? window.BowireExtensions : null;
    return ext && typeof ext.controlElements === 'function' ? ext.controlElements() : [];
}

/** What an extension draws an instrument from: its element, each value it shows, and the feed behind each. */
function bowireControlInstrumentContext(element, def) {
    var s = bowireControl;
    var reading = (s.readings && s.readings[element.id]) || {};
    var values = {};
    var feeds = {};
    (def.values || []).forEach(function (name) {
        values[name] = reading.values ? reading.values[name] : undefined;
        feeds[name] = (s.feeds || []).find(function (f) { return f.element === element.id && f.value === name; }) || null;
    });
    // preview: a gallery card, which an extension may draw as a sketch.
    // #1207 — route: how the element's route is flown (state, active
    // waypoint, distance, why it cannot be flown) and fly/pause/resume/abort.
    // #1206 — designing: whether the panel is being set up, so an element
    // can take edits (a route's waypoints); changed: the element was edited,
    // draw the panel again.
    // #1246 — an element that takes input: its bindings, whether the panel is in
    // control, and input(raw), which sends as a stepper's step does.
    var takes = !!def.takesInput && !element.preview;
    return { element: element, values: values, feeds: feeds, error: reading.error || '', ended: !!reading.ended, at: reading.at, preview: !!element.preview,
        designing: !!s.designing, changed: function () { render(); },
        route: typeof bowireControlRouteContext === 'function' ? bowireControlRouteContext(element) : null,
        bindings: takes ? bowireControlBindingsOf(element) : [],
        inControl: takes && !!s.inControl && !bowireControlElementUnavailable(element),
        input: function (raw) {
            if (!takes || bowireControlElementUnavailable(element)) return;
            s.values[element.id] = raw;
            bowireControlInput(element.id, raw);
        } };
}

function bowireControlRenderInstrument(element) {
    var def = bowireControlExtensionKind(element.kind);
    if (!def) {
        return el('div', { className: 'bowire-control-missing', role: 'status' },
            t('control.missingKind', { kind: element.kind }));
    }
    // #1290: a kind that hosts overlays gets the layer its overlays lie in, over its picture.
    var layer = def.hostsOverlays && typeof bowireControlRenderOverlayLayer === 'function' ? bowireControlRenderOverlayLayer(element) : null;
    return el('div', { id: bowireControlElementKey(element, 'instrument'),
        className: 'bowire-control-instrument' + (layer ? ' bowire-control-overlay-host' : '') },
        [def.render(bowireControlInstrumentContext(element, def)), layer]);
}

/** Move an extension's instrument to its readings in place; drawn again when it has no update of its own. */
function bowireControlShowInstrument(element) {
    var def = bowireControlExtensionKind(element.kind);
    if (!def) return;
    var node = document.getElementById(bowireControlElementKey(element, 'instrument'));
    if (!node) return;
    var ctx = bowireControlInstrumentContext(element, def);
    if (typeof def.update === 'function' && node.firstChild) def.update(node.firstChild, ctx);
    else if (typeof node.replaceChildren === 'function') node.replaceChildren(def.render(ctx));
}

function bowireControlRenderElement(element) {
    var body;
    // #1245: what shows a reading stays clear while the controls are dimmed out of control.
    var reading = bowireControlIsInstrument(element.kind)
        || (typeof bowireControlIsDisplay === 'function' && bowireControlIsDisplay(element.kind));
    if (bowireControlIsInstrument(element.kind)) body = bowireControlRenderInstrument(element);
    else if (typeof bowireControlIsDisplay === 'function' && bowireControlIsDisplay(element.kind)) body = bowireControlRenderDisplay(element);
    else if (bowireControlIsStick(element.kind)) body = bowireControlRenderPad(element);
    else if (element.kind === 'lever') body = bowireControlRenderLever(element);
    else if (element.kind === 'stepper') body = bowireControlRenderStepper(element);
    else if (element.kind === 'toggle') body = bowireControlRenderToggle(element);
    else body = bowireControlRenderButton(element);
    // A toggle and a button carry their name on their face.
    var caption = element.kind === 'toggle' || element.kind === 'button'
        ? null
        : el('span', { className: 'bowire-control-caption' }, element.label || element.id);
    // #1215: greyed with why when a service it needs has no connection.
    var gone = bowireControlElementUnavailable(element);
    // #1223: while designing, outlined with why when the last check found a problem with it.
    var problem = bowireControl.designing && typeof bowireControlCheckProblem === 'function' ? bowireControlCheckProblem(element.id) : null;
    // #1290: drawn without its background, with an outline, and at its opacity.
    var opacity = Number(element.opacity);
    var faded = isFinite(opacity) && opacity > 0 && opacity < 1;
    return el('div', {
        className: 'bowire-control-element bowire-control-element-' + element.kind.replace(/\./g, '-')
            + (element.orientation === 'vertical' ? ' bowire-control-element-vertical' : '')
            + (reading ? ' bowire-control-reading' : '')
            + (gone ? ' bowire-control-unavailable' : '')
            + (problem ? ' bowire-control-check-problem' : '')
            + (element.transparent ? ' bowire-control-transparent' : '')
            + (element.overlay && typeof bowireControlOverlayHost === 'function' && bowireControlOverlayHost(element) ? ' bowire-control-overlaid' : ''),
        style: faded ? 'opacity:' + opacity + ';' : undefined, // i18n-exempt: a CSS declaration
        'data-element': element.id,
        'aria-disabled': gone ? 'true' : undefined,
        title: problem || (gone ? t('control.reach.noConnection', { service: gone }) : undefined),
    }, [body, caption]);
}

/**
 * #1203 — the deck's sections: one per group, in the order groups first
 * appear (no group is a group too, drawn without a frame); in each, the
 * placed rows by row number, each by column (0 after the placed ones), then
 * one row of the unplaced elements in list order.
 */
function bowireControlLayout(elements) {
    var groups = [];
    var byName = {};
    elements.forEach(function (e, i) {
        // #1290: an element over a video is drawn on its picture, not in the layout.
        if (e.overlay && typeof bowireControlOverlayHost === 'function' && bowireControlOverlayHost(e)) return;
        var name = (e.group || '').trim();
        if (!byName.hasOwnProperty(name)) { byName[name] = { name: name, items: [] }; groups.push(byName[name]); }
        byName[name].items.push({ element: e, index: i });
    });
    return groups.map(function (g) {
        var rows = {};
        var numbers = [];
        var rest = [];
        g.items.forEach(function (it) {
            var row = it.element.row > 0 ? Math.floor(it.element.row) : 0;
            if (!row) { rest.push(it); return; }
            if (!rows[row]) { rows[row] = []; numbers.push(row); }
            rows[row].push(it);
        });
        var place = function (it) { return it.element.column > 0 ? it.element.column : Infinity; };
        var ordered = numbers.sort(function (a, b) { return a - b; }).map(function (n) {
            return rows[n].sort(function (a, b) { return place(a) - place(b) || a.index - b.index; });
        });
        if (rest.length) ordered.push(rest);
        return { name: g.name, rows: ordered.map(function (r) { return r.map(function (it) { return it.element; }); }) };
    });
}

function bowireControlRenderDeck() {
    var s = bowireControl;
    return el('div', { className: 'bowire-control-deck' + (s.inControl ? ' bowire-control-live' : '') },
        bowireControlLayout(s.elements).map(function (g) {
            // #1204 — while designing, rows and groups take drops and elements carry a handle.
            var arrange = typeof bowireControlPlaceable === 'function';
            var rows = g.rows.map(function (r, i) {
                var attrs = { className: 'bowire-control-row' };
                return el('div', arrange ? bowireControlDropTarget(attrs, g.name, i + 1) : attrs, r.map(function (e) {
                    var node = bowireControlRenderElement(e);
                    return arrange ? bowireControlPlaceable(e, node) : node;
                }));
            });
            var attrs = { className: 'bowire-control-group' + (g.name ? '' : ' bowire-control-group-plain') };
            if (arrange) bowireControlDropTarget(attrs, g.name, 0);
            return g.name
                ? el('fieldset', attrs, [el('legend', { className: 'bowire-control-group-title' }, g.name)].concat(rows))
                : el('div', attrs, rows);
        }));
}
