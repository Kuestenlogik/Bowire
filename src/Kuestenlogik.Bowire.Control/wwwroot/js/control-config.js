// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1185 — the panel's configuration: the elements on the deck and the
// bindings that read them. Edits stay on screen until 'Save bindings'; while
// an operation is open the tables are locked, because the server holds the
// bindings it was opened with.

var BOWIRE_CONTROL_ELEMENT_KINDS = ['stick_spring', 'stick_hold', 'lever', 'stepper', 'toggle', 'button',
    'readout', 'gauge', 'dial', 'lamp'];

// What a new binding starts with, by the kind of element it reads.
var BOWIRE_CONTROL_BINDING_DEFAULTS = {
    stick_spring: { min: -1, max: 1, deadMan: true, deadZone: BOWIRE_CONTROL_DEFAULT_DEAD_ZONE },
    stick_hold: { min: -1, max: 1, deadMan: false, deadZone: BOWIRE_CONTROL_DEFAULT_DEAD_ZONE },
    lever: { min: 0, max: 1, deadMan: false, deadZone: 0 },
    stepper: { min: 0, max: 10, deadMan: false, deadZone: 0 },
    toggle: { min: 0, max: 1, deadMan: false, deadZone: 0 },
    button: { min: 0, max: 1, deadMan: true, deadZone: 0 },
};

/** 'stick_spring' -> 'stickSpring', for translation keys. */
function bowireControlCamel(value) {
    return String(value).replace(/_([a-z])/g, function (_, c) { return c.toUpperCase(); });
}

function bowireControlFreeId(base, taken) {
    var n = 1;
    while (taken(base + n)) n++;
    return base + n;
}

/**
 * Add an element of a kind. The first two sticks are 'left' and 'right', the
 * usual two-stick layout; every other element is '<kind><n>'.
 */
function bowireControlAddElement(kind) {
    var s = bowireControl;
    var has = function (id) { return s.elements.some(function (e) { return e.id === id; }); };
    var id;
    if (bowireControlIsStick(kind) && !has('left')) id = 'left';
    else if (bowireControlIsStick(kind) && !has('right')) id = 'right';
    // An extension's kind is named with a dot, which an element name may not hold: 'vendor.attitude' -> 'attitude1'.
    else id = bowireControlFreeId(bowireControlIsStick(kind) ? 'stick' : kind.slice(kind.lastIndexOf('.') + 1), has);
    s.elements.push({ id: id, kind: kind, label: id, orientation: kind === 'lever' ? 'vertical' : 'horizontal' });
    s.gen++;
    return id;
}

/** Remove an element and the bindings that read it. */
function bowireControlRemoveElement(id) {
    var s = bowireControl;
    var element = s.elements.find(function (e) { return e.id === id; });
    if (!element) return;
    var inputs = bowireControlElementInputs(element);
    s.bindings = s.bindings.filter(function (b) { return inputs.indexOf(b.input) < 0; });
    s.elements = s.elements.filter(function (e) { return e.id !== id; });
    // #1290: what lay over it goes back into the layout.
    if (typeof bowireControlLiftOverlaysOf === 'function') bowireControlLiftOverlaysOf(id);
    s.feeds = s.feeds.filter(function (f) { return f.element !== id; });
    s.gamepad = (s.gamepad || []).filter(function (m) { return inputs.indexOf(m.input) < 0; });
    delete s.values[id];
    delete s.held[id];
    s.gen++;
}

/** Rename an element; its bindings, feeds and controller mappings follow. False when the name is taken or not a name. */
function bowireControlRenameElement(oldId, newId) {
    var s = bowireControl;
    if (!/^[A-Za-z0-9_-]+$/.test(newId)) return false;
    if (newId === oldId) return true;
    if (s.elements.some(function (e) { return e.id === newId; })) return false;
    var element = s.elements.find(function (e) { return e.id === oldId; });
    if (!element) return false;
    s.bindings.forEach(function (b) {
        var parts = String(b.input || '').split('.');
        if (parts[0] === oldId) b.input = [newId].concat(parts.slice(1)).join('.');
    });
    s.feeds.forEach(function (f) { if (f.element === oldId) f.element = newId; });
    // #1290: what lies over it follows the new name.
    s.elements.forEach(function (e) { if (e.overlay && e.overlay.over === oldId) e.overlay = Object.assign({}, e.overlay, { over: newId }); });
    (s.gamepad || []).forEach(function (m) {
        var parts = String(m.input || '').split('.');
        if (parts[0] === oldId) m.input = [newId].concat(parts.slice(1)).join('.');
    });
    if (element.label === oldId) element.label = newId;
    element.id = newId;
    s.gen++;
    return true;
}

/** Every input the elements offer, for the bindings' input choice. */
function bowireControlInputChoices() {
    var list = [];
    bowireControl.elements.forEach(function (e) {
        bowireControlElementInputs(e).forEach(function (input) { list.push(input); });
    });
    return list;
}

/** A new binding on an input, with the defaults of its element's kind. */
function bowireControlAddBinding(input) {
    var s = bowireControl;
    var element = bowireControlElementOf(input);
    if (!element) return null;
    var d = BOWIRE_CONTROL_BINDING_DEFAULTS[element.kind] || BOWIRE_CONTROL_BINDING_DEFAULTS.lever;
    if (element.kind === 'lever') {
        // A centred lever reads like a stick axis; a springing one is watched by the dead man.
        d = { min: element.centered ? -1 : 0, max: 1, deadMan: !!element.springs,
            deadZone: element.centered ? BOWIRE_CONTROL_DEFAULT_DEAD_ZONE : 0 };
    }
    var id = bowireControlFreeId(input.replace('.', '-') + '-', function (candidate) {
        return s.bindings.some(function (b) { return b.id === candidate; });
    });
    s.bindings.push({
        id: id, input: input, service: '', method: '', template: '{}', valuePath: 'value',
        min: d.min, max: d.max, neutral: 0, deadMan: d.deadMan, deadZone: d.deadZone, invert: false,
    });
    s.gen++;
    return id;
}

function bowireControlRemoveBinding(id) {
    var s = bowireControl;
    s.bindings = s.bindings.filter(function (b) { return b.id !== id; });
    s.gen++;
}

function bowireControlFieldId(table, index, field) {
    return 'bowire-control-' + table + '-' + bowireControl.gen + '-' + index + '-' + field;
}

function bowireControlLocked() {
    return bowireControl.operation ? 'disabled' : null;
}

function bowireControlSelect(id, label, value, options, onChange) {
    return el('select', {
        id: id, className: 'bowire-settings-select', 'aria-label': label, disabled: bowireControlLocked(),
        onChange: function (ev) { onChange(ev.target.value); render(); },
    }, options.map(function (o) {
        return el('option', { value: o.value, selected: o.value === value ? 'selected' : null }, o.label);
    }));
}

// table: 'b' for a binding (the default), 'f' for a feed: it keeps the two tables' ids apart.
function bowireControlFieldCell(binding, index, field, kind, table) {
    var attrs = { id: bowireControlFieldId(table || 'b', index, field), 'aria-label': binding.id + ' ' + field, disabled: bowireControlLocked() };
    if (kind === 'check') {
        attrs.type = 'checkbox';
        attrs.checked = binding[field] ? 'checked' : null;
        attrs.onChange = function (ev) { binding[field] = !!ev.target.checked; };
    } else if (kind === 'number') {
        attrs.type = 'number';
        attrs.step = field === 'deadZone' ? '0.01' : 'any';
        attrs.value = String(binding[field] ?? 0);
        attrs.className = 'bowire-settings-input bowire-control-number';
        attrs.onChange = function (ev) { binding[field] = Number(ev.target.value); };
    } else if (kind === 'list') {
        // #1246: a list of texts, one after the other with a comma: "Daylight, Infrared".
        attrs.type = 'text';
        attrs.value = (binding[field] || []).join(', ');
        attrs.className = 'bowire-settings-input bowire-control-text bowire-control-text-' + field;
        attrs.onChange = function (ev) {
            binding[field] = ev.target.value.split(',').map(function (v) { return v.trim(); }).filter(function (v) { return v; });
            render();
        };
    } else {
        attrs.type = 'text';
        attrs.value = binding[field] || '';
        attrs.className = 'bowire-settings-input bowire-control-text bowire-control-text-' + field;
        // A new id renames; a feed's new request is a new call, so the watch opens again.
        attrs.onChange = function (ev) {
            binding[field] = ev.target.value;
            if (field === 'id' || (table === 'f' && field === 'request')) render();
        };
    }
    return el('td', {}, el('input', attrs));
}

/**
 * A text field that suggests choices (#1187) but takes anything typed: the
 * service, method and value field of a binding, filled from discovery.
 */
function bowireControlSuggestCell(binding, index, field, choices, onPick, table) {
    var listId = bowireControlFieldId(table || 'b', index, field + '-choices');
    return el('td', {}, [
        el('input', {
            id: bowireControlFieldId(table || 'b', index, field), type: 'text', list: listId, value: binding[field] || '',
            className: 'bowire-settings-input bowire-control-text bowire-control-text-' + field,
            'aria-label': binding.id + ' ' + field, disabled: bowireControlLocked(),
            onChange: function (ev) { onPick(ev.target.value.trim()); render(); },
        }),
        el('datalist', { id: listId }, choices.map(function (c) { return el('option', { value: c }); })),
    ]);
}

function bowireControlRemoveCell(id, label, onRemove) {
    return el('td', {}, el('button', {
        id: id, type: 'button', className: 'bowire-control-remove', disabled: bowireControlLocked(),
        title: label, 'aria-label': label,
        onClick: function () { onRemove(); render(); },
    }, '×'));
}

/** A lever's 'both ways from the middle' and 'springs back' switches; other kinds leave the cell empty. */
function bowireControlElementCheck(element, index, field) {
    if (element.kind !== 'lever') return el('td', {});
    return el('td', {}, el('input', {
        id: bowireControlFieldId('e', index, field), type: 'checkbox', disabled: bowireControlLocked(),
        checked: element[field] ? 'checked' : null, 'aria-label': element.id + ' ' + field,
        onChange: function (ev) { element[field] = !!ev.target.checked; bowireControl.gen++; render(); },
    }));
}

/** Every kind the panel can add: the built-in ones, then those loaded extensions add (#1193). */
function bowireControlKindChoices() {
    return BOWIRE_CONTROL_ELEMENT_KINDS.map(function (k) { return { value: k, label: t('control.kind.' + bowireControlCamel(k)) }; })
        .concat(bowireControlExtensionKinds().map(function (d) { return { value: d.kind, label: d.label || d.kind }; }));
}

/**
 * The gallery 'Add control' opens: one card a kind, with a preview of the
 * control as the deck draws it, out of reach of the pointer and the
 * keyboard. Picking a card adds the control and closes the gallery.
 */
function bowireControlRenderGallery() {
    var s = bowireControl;
    var cards = bowireControlKindChoices().map(function (choice) {
        var sample = { id: 'gallery.' + choice.value, kind: choice.value, label: choice.label, orientation: 'horizontal', preview: true };
        return el('button', {
            id: 'bowire-control-gallery-' + choice.value, type: 'button', className: 'bowire-control-gallery-card',
            role: 'listitem', disabled: bowireControlLocked(),
            onClick: function () { bowireControlAddElement(choice.value); s.gallery = false; render(); },
        }, [
            el('div', { className: 'bowire-control-gallery-preview', inert: '', 'aria-hidden': 'true' }, bowireControlRenderElement(sample)),
            el('span', { className: 'bowire-control-gallery-name' }, choice.label),
        ]);
    });
    return el('div', { className: 'bowire-control-gallery', role: 'group', 'aria-label': t('control.gallery') }, [
        el('div', { className: 'bowire-control-gallery-head' }, [
            el('span', {}, t('control.gallery')),
            el('button', {
                id: 'bowire-control-gallery-close', type: 'button', className: 'bowire-settings-action-btn',
                onClick: function () { s.gallery = false; render(); },
            }, t('control.closeGallery')),
        ]),
        el('div', { className: 'bowire-control-gallery-cards', role: 'list' }, cards),
    ]);
}

/**
 * #1289 — the settings an extension's kind declares (`settings` of its
 * registration: name, label, type `number`, `text`, `check` or `choice`,
 * default, choices): a tape's scale, a dial's range, a compact variant. They
 * are kept as text in the element's `settings`; an empty field drops one, so
 * the extension falls back to its default. A kind that declares none, or whose
 * extension is not loaded, has no settings row.
 */
function bowireControlSettingsOf(element) {
    var def = typeof bowireControlExtensionKind === 'function' ? bowireControlExtensionKind(element.kind) : null;
    return def && Array.isArray(def.settings) ? def.settings.filter(function (d) { return d && d.name; }) : [];
}

function bowireControlSetSetting(element, name, value) {
    var text = value === null || value === undefined ? '' : String(value);
    var settings = Object.assign({}, element.settings || {});
    if (text === '') delete settings[name];
    else settings[name] = text;
    element.settings = settings;
    bowireControl.gen++;
}

function bowireControlSettingField(element, index, d) {
    var id = bowireControlFieldId('e', index, 'setting-' + d.name);
    var label = typeof d.label === 'string' && d.label ? d.label : d.name;
    var stored = element.settings && Object.prototype.hasOwnProperty.call(element.settings, d.name) ? element.settings[d.name] : '';
    var field;
    if (d.type === 'check') {
        field = el('input', {
            id: id, type: 'checkbox', disabled: bowireControlLocked(), 'aria-label': element.id + ' ' + label,
            checked: (stored === '' ? !!d.default : stored === 'true') ? 'checked' : null,
            onChange: function (ev) { bowireControlSetSetting(element, d.name, ev.target.checked ? 'true' : 'false'); render(); },
        });
    } else if (d.type === 'choice' && Array.isArray(d.choices)) {
        field = bowireControlSelect(id, element.id + ' ' + label, stored === '' ? String(d.default ?? '') : stored,
            d.choices.map(function (c) { return typeof c === 'object' ? c : { value: String(c), label: String(c) }; }),
            function (v) { bowireControlSetSetting(element, d.name, v); });
    } else {
        field = el('input', {
            id: id, type: d.type === 'number' ? 'number' : 'text', step: 'any', value: stored,
            placeholder: d.default === undefined || d.default === null ? '' : String(d.default),
            disabled: bowireControlLocked(), 'aria-label': element.id + ' ' + label,
            className: 'bowire-settings-input ' + (d.type === 'number' ? 'bowire-control-number' : 'bowire-control-text'),
            onChange: function (ev) { bowireControlSetSetting(element, d.name, ev.target.value.trim()); render(); },
        });
    }
    return el('label', { className: 'bowire-control-setting' }, [el('span', {}, label), field]);
}

/**
 * #1290 — how an element is drawn: without its background, at an opacity,
 * and over a video instead of in the layout, with its place in the picture.
 */
function bowireControlAppearanceFields(element, index) {
    var s = bowireControl;
    var fields = [
        el('label', { className: 'bowire-control-setting' }, [el('span', {}, t('control.appearance.transparent')), el('input', {
            id: bowireControlFieldId('e', index, 'transparent'), type: 'checkbox', disabled: bowireControlLocked(),
            checked: element.transparent ? 'checked' : null, 'aria-label': element.id + ' ' + t('control.appearance.transparent'),
            onChange: function (ev) { element.transparent = !!ev.target.checked; s.gen++; render(); },
        })]),
        el('label', { className: 'bowire-control-setting' }, [el('span', {}, t('control.appearance.opacity')), el('input', {
            id: bowireControlFieldId('e', index, 'opacity'), type: 'number', min: '0.05', max: '1', step: '0.05',
            value: element.opacity > 0 && element.opacity < 1 ? String(element.opacity) : '', placeholder: '1',
            disabled: bowireControlLocked(), className: 'bowire-settings-input bowire-control-number',
            'aria-label': element.id + ' ' + t('control.appearance.opacity'),
            onChange: function (ev) {
                var v = Number(ev.target.value);
                if (ev.target.value.trim() === '' || !isFinite(v) || v >= 1) delete element.opacity;
                else element.opacity = Math.max(0.05, v);
                s.gen++; render();
            },
        })]),
    ];
    var hosts = (s.elements || []).filter(function (h) {
        return h.id !== element.id && !h.overlay && typeof bowireControlHostsOverlays === 'function' && bowireControlHostsOverlays(h);
    });
    if (!hosts.length || (typeof bowireControlHostsOverlays === 'function' && bowireControlHostsOverlays(element))) return fields;
    var over = element.overlay && element.overlay.over ? element.overlay.over : '';
    fields.push(el('label', { className: 'bowire-control-setting' }, [el('span', {}, t('control.overlay.over')),
        bowireControlSelect(bowireControlFieldId('e', index, 'over'), element.id + ' ' + t('control.overlay.over'), over,
            [{ value: '', label: t('control.overlay.inLayout') }].concat(hosts.map(function (h) { return { value: h.id, label: h.label || h.id }; })),
            function (v) {
                if (!v) bowireControlLiftOverlay(element);
                else if (element.overlay) element.overlay = Object.assign({}, element.overlay, { over: v });
                else bowireControlPutOverlay(element, v);
                render();
            })]));
    if (!element.overlay) return fields;
    ['x', 'y', 'width', 'height'].forEach(function (key) {
        fields.push(el('label', { className: 'bowire-control-setting' }, [el('span', {}, t('control.overlay.' + key)), el('input', {
            id: bowireControlFieldId('e', index, 'overlay-' + key), type: 'number', min: key === 'x' || key === 'y' ? '0' : '0.05', max: '1', step: '0.01',
            value: String(element.overlay[key] ?? ''), disabled: bowireControlLocked(), className: 'bowire-settings-input bowire-control-number',
            'aria-label': element.id + ' ' + t('control.overlay.' + key),
            onChange: function (ev) {
                var v = Number(ev.target.value);
                if (isFinite(v)) {
                    var lo = key === 'x' || key === 'y' ? 0 : 0.05;
                    var next = {};
                    next[key] = Math.max(lo, Math.min(1, v));
                    element.overlay = Object.assign({}, element.overlay, next);
                    s.gen++;
                }
                render();
            },
        })]));
    });
    fields.push(el('label', { className: 'bowire-control-setting' }, [el('span', {}, t('control.overlay.anchor')),
        bowireControlSelect(bowireControlFieldId('e', index, 'overlay-anchor'), element.id + ' ' + t('control.overlay.anchor'),
            element.overlay.anchor || 'top-left',
            BOWIRE_CONTROL_OVERLAY_ANCHORS.map(function (a) { return { value: a, label: t('control.overlay.anchor.' + a) }; }),
            function (v) { element.overlay = Object.assign({}, element.overlay, { anchor: v }); s.gen++; })]));
    fields.push(el('label', { className: 'bowire-control-setting' }, [el('span', {}, t('control.overlay.order')), el('input', {
        id: bowireControlFieldId('e', index, 'overlay-order'), type: 'number', step: '1', value: String(element.overlay.order || 0),
        disabled: bowireControlLocked(), className: 'bowire-settings-input bowire-control-number',
        'aria-label': element.id + ' ' + t('control.overlay.order'),
        onChange: function (ev) {
            var v = Math.round(Number(ev.target.value));
            if (isFinite(v)) { element.overlay = Object.assign({}, element.overlay, { order: v }); s.gen++; }
            render();
        },
    })]));
    return fields;
}

/** The row under an element: how it is drawn (#1290), then the settings its kind declares (#1289). */
function bowireControlElementSettingsRow(element, index, columns) {
    var declared = bowireControlSettingsOf(element);
    var fields = (typeof bowireControlAppearanceFields === 'function' ? bowireControlAppearanceFields(element, index) : [])
        .concat(declared.map(function (d) { return bowireControlSettingField(element, index, d); }));
    if (!fields.length) return null;
    return el('tr', { className: 'bowire-control-settings-row' }, el('td', { colSpan: String(columns) },
        el('div', { className: 'bowire-control-settings', role: 'group', 'aria-label': t('control.settingsOf', { name: element.id }) },
            fields)));
}

/** #1203 — a row or column number: from 1, or empty for list order (stored as 0). */
function bowireControlPlaceCell(e, i, key) {
    return el('td', {}, el('input', {
        id: bowireControlFieldId('e', i, key), type: 'number', min: '1', step: '1', value: e[key] > 0 ? String(e[key]) : '',
        disabled: bowireControlLocked(), className: 'bowire-settings-input bowire-control-number', 'aria-label': e.id + ' ' + key,
        onChange: function (ev) {
            var n = Math.floor(Number(ev.target.value));
            e[key] = isFinite(n) && n > 0 ? n : 0;
            render();
        },
    }));
}

function bowireControlRenderElements() {
    var s = bowireControl;
    var kinds = bowireControlKindChoices();
    var orientations = ['horizontal', 'vertical'].map(function (o) { return { value: o, label: t('control.orientation.' + o) }; });
    var head = el('tr', {}, ['name', 'kind', 'label', 'group', 'row', 'column', 'orientation', 'centered', 'springs', 'remove'].map(function (k) {
        return el('th', {}, k === 'remove' ? '' : t('control.col.' + k));
    }));
    var columns = 10;
    var rows = [];
    s.elements.forEach(function (e, i) {
        var laidOut = e.kind === 'lever' || e.kind === 'stepper';
        // A stored element whose extension is gone keeps its kind in the list, so the table does not change it.
        var own = kinds.some(function (k) { return k.value === e.kind; }) ? kinds : kinds.concat([{ value: e.kind, label: e.kind }]);
        rows.push(el('tr', {}, [
            el('td', {}, el('input', {
                id: bowireControlFieldId('e', i, 'id'), type: 'text', value: e.id, disabled: bowireControlLocked(),
                className: 'bowire-settings-input bowire-control-text', 'aria-label': e.id + ' name',
                onChange: function (ev) {
                    if (!bowireControlRenameElement(e.id, ev.target.value.trim())) s.error = t('control.badName', { name: ev.target.value });
                    else s.error = '';
                    render();
                },
            })),
            el('td', {}, bowireControlSelect(bowireControlFieldId('e', i, 'kind'), e.id + ' kind', e.kind, own, function (v) {
                e.kind = v;
                s.gen++;
            })),
            el('td', {}, el('input', {
                id: bowireControlFieldId('e', i, 'label'), type: 'text', value: e.label || '', disabled: bowireControlLocked(),
                className: 'bowire-settings-input bowire-control-text', 'aria-label': e.id + ' label',
                onChange: function (ev) { e.label = ev.target.value; render(); },
            })),
            el('td', {}, el('input', {
                id: bowireControlFieldId('e', i, 'group'), type: 'text', value: e.group || '', disabled: bowireControlLocked(),
                className: 'bowire-settings-input bowire-control-text', 'aria-label': e.id + ' group',
                onChange: function (ev) { e.group = ev.target.value.trim(); render(); },
            })),
            bowireControlPlaceCell(e, i, 'row'),
            bowireControlPlaceCell(e, i, 'column'),
            el('td', {}, laidOut
                ? bowireControlSelect(bowireControlFieldId('e', i, 'orientation'), e.id + ' orientation', e.orientation || 'horizontal',
                    orientations, function (v) { e.orientation = v; })
                : null),
            bowireControlElementCheck(e, i, 'centered'),
            bowireControlElementCheck(e, i, 'springs'),
            bowireControlRemoveCell(bowireControlFieldId('e', i, 'remove'), t('control.removeElement', { name: e.id }),
                function () { bowireControlRemoveElement(e.id); }),
        ]));
        var settings = bowireControlElementSettingsRow(e, i, columns);
        if (settings) rows.push(settings);
    });
    var add = el('div', { className: 'bowire-control-add' }, el('button', {
        id: 'bowire-control-add-element', type: 'button', className: 'bowire-settings-action-btn', disabled: bowireControlLocked(),
        'aria-expanded': s.gallery ? 'true' : 'false',
        onClick: function () { s.gallery = !s.gallery; render(); },
    }, t('control.addControl')));
    return el('section', { className: 'bowire-control-section' }, [
        el('h3', { className: 'bowire-control-heading' }, t('control.elements')),
        s.elements.length
            ? el('div', { className: 'bowire-control-table-wrap' }, el('table', { className: 'bowire-control-bindings' }, [head].concat(rows)))
            : el('div', { className: 'bowire-control-hint' }, t('control.noElements')),
        add,
        s.gallery ? bowireControlRenderGallery() : null,
    ]);
}

function bowireControlRenderBindings() {
    var s = bowireControl;
    var inputs = bowireControlInputChoices().map(function (i) { return { value: i, label: i }; });
    var head = el('tr', {}, ['binding', 'input', 'service', 'method', 'template', 'valuePath', 'choices', 'choicesFeed', 'min', 'max', 'neutral',
        'deadZone', 'invert', 'deadMan', 'sent', 'refusal', 'remove']
        .map(function (k) { return el('th', {}, k === 'remove' ? '' : t('control.col.' + k)); }));
    var rows = s.bindings.map(function (b, i) {
        var known = inputs.some(function (o) { return o.value === b.input; });
        return el('tr', {}, [
            bowireControlFieldCell(b, i, 'id', 'text'),
            el('td', {}, bowireControlSelect(bowireControlFieldId('b', i, 'input'), b.id + ' input', b.input,
                known ? inputs : [{ value: b.input, label: t('control.unknownInput', { input: b.input }) }].concat(inputs), function (v) { b.input = v; })),
            bowireControlSuggestCell(b, i, 'service', bowireControlServiceChoices(), function (v) { b.service = v; }),
            bowireControlSuggestCell(b, i, 'method', bowireControlMethodChoices(b.service),
                function (v) { bowireControlPickMethod(b, b.service, v); }),
            bowireControlFieldCell(b, i, 'template', 'text'),
            bowireControlSuggestCell(b, i, 'valuePath', bowireControlPathChoices(b).map(function (c) { return c.path; }),
                function (v) { bowireControlPickValuePath(b, v); }),
            bowireControlFieldCell(b, i, 'choices', 'list'),
            // #1338: or the feed whose list of texts they are, as the target reports them.
            bowireControlSuggestCell(b, i, 'choicesFeed', (s.feeds || []).map(function (f) { return f.id; }),
                function (v) { b.choicesFeed = v; }),
            bowireControlFieldCell(b, i, 'min', 'number'),
            bowireControlFieldCell(b, i, 'max', 'number'),
            bowireControlFieldCell(b, i, 'neutral', 'number'),
            bowireControlFieldCell(b, i, 'deadZone', 'number'),
            bowireControlFieldCell(b, i, 'invert', 'check'),
            bowireControlFieldCell(b, i, 'deadMan', 'check'),
            el('td', { id: 'bowire-control-sent-' + b.id }, String(s.sent[b.id] || 0)),
            el('td', { className: 'bowire-control-refusal' }, s.refusals[b.id] || ''),
            bowireControlRemoveCell(bowireControlFieldId('b', i, 'remove'), t('control.remove') + ' ' + b.id,
                function () { bowireControlRemoveBinding(b.id); }),
        ]);
    });
    return el('section', { className: 'bowire-control-section' }, [
        el('h3', { className: 'bowire-control-heading' }, t('control.bindings')),
        s.bindings.length
            ? el('div', { className: 'bowire-control-table-wrap' }, el('table', { className: 'bowire-control-bindings' }, [head].concat(rows)))
            : null,
        el('div', { className: 'bowire-control-add' }, el('button', {
            id: 'bowire-control-add-binding', type: 'button', className: 'bowire-settings-action-btn',
            disabled: bowireControlLocked() || (inputs.length ? null : 'disabled'),
            // Read the inputs at click time: morphdom keeps the handler of the first render.
            onClick: function () {
                var now = bowireControlInputChoices();
                if (now.length) bowireControlAddBinding(now[0]);
                render();
            },
        }, t('control.addBinding'))),
    ]);
}
