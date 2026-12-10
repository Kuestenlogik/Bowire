// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1185 — the control rail: where the bindings come from (saved, a plugin
// preset, empty), saving them, and arming the drive. Nothing is sent until
// the panel is armed. The deck (control-deck.js) draws the elements and sends
// their values; control-config.js edits elements and bindings.

var bowireControl = {
    presets: null,
    presetId: '',
    protocol: '',
    revision: 0,
    bindings: [],
    // The named controls on the deck; bindings read them.
    elements: [],
    serverUrl: '',
    drive: null,
    armed: false,
    opening: false,
    // Per element: {x, y} for a stick, a number for a lever or stepper, true/false for a toggle.
    values: {},
    // Springing elements a pointer holds right now, by name.
    held: {},
    sent: {},
    refusals: {},
    note: '',
    error: '',
    loaded: false,
    // Bumped whenever the bindings are replaced, added to or removed from: it keys the
    // binding fields, so morphdom swaps them instead of keeping handlers bound to old objects.
    gen: 0,
    // Where the bindings on screen came from: '__saved' (this workspace's saved bindings),
    // '<plugin>/<preset>', '__empty', or '' before anything was picked.
    source: '',
};

function bowireControlScope() {
    var query = typeof workspaceParam === 'function' ? workspaceParam(false) : '';
    var params = new URLSearchParams(query.charAt(0) === '?' ? query.slice(1) : query);
    return { workspaceId: params.get('workspaceId') || '', storageRoot: params.get('storageRoot') || '' };
}

function bowireControlCount(bindingId) {
    var cell = document.getElementById('bowire-control-sent-' + bindingId);
    if (cell) cell.textContent = String(bowireControl.sent[bindingId] || 0);
}

function bowireControlCopy(list) {
    return (list || []).map(function (item) { return Object.assign({}, item); });
}

/** Put bindings and elements on screen, fresh: no values, counters or refusals carried over. */
function bowireControlShow(bindings, elements, presetId) {
    var s = bowireControl;
    s.bindings = bowireControlCopy(bindings);
    s.elements = bowireControlCopy(elements);
    s.presetId = presetId || '';
    s.protocol = s.presetId.indexOf('/') > 0 ? s.presetId.split('/')[0] : '';
    s.values = {};
    s.held = {};
    s.sent = {};
    s.refusals = {};
    s.gen++;
}

function bowireControlUsePreset(preset) {
    bowireControlShow(preset.bindings, preset.elements, preset.pluginId + '/' + preset.id);
}

/** The bindings to start from: the workspace's saved ones (once saved), each plugin preset, or empty. */
function bowireControlChoices() {
    var s = bowireControl;
    var list = [s.revision
        ? { value: '__saved', label: t('control.source.saved') }
        : { value: '', label: t('control.pickPreset') }];
    (s.presets || []).forEach(function (p) {
        list.push({ value: p.pluginId + '/' + p.id, label: t('control.source.preset', { name: p.displayName, plugin: p.pluginId }) });
    });
    list.push({ value: '__empty', label: t('control.source.empty') });
    return list;
}

/** Start from a choice. Nothing is saved until 'Save bindings'. */
async function bowireControlPick(value) {
    var s = bowireControl;
    if (value === '__saved') {
        await bowireControlLoad();
        return;
    }
    if (value === '__empty') {
        bowireControlShow([], [], '');
        s.source = '__empty';
        return;
    }
    var preset = (s.presets || []).find(function (p) { return p.pluginId + '/' + p.id === value; });
    if (!preset) return;
    bowireControlUsePreset(preset);
    s.source = value;
}

async function bowireControlLoad() {
    var s = bowireControl;
    s.loaded = true;
    s.error = '';
    try {
        var presets = await fetch(config.prefix + '/api/v1/control/presets?pageSize=200');
        if (!presets.ok) throw new Error(presets.status + '');
        s.presets = (await presets.json()).presets || [];
        var saved = await fetch(config.prefix + '/api/v1/control/bindings' + (typeof workspaceParam === 'function' ? workspaceParam(false) : ''));
        if (!saved.ok) throw new Error(saved.status + '');
        var doc = await saved.json();
        s.revision = Number(doc.revision) || 0;
        if (s.revision > 0) {
            bowireControlShow(doc.bindings, doc.elements, doc.presetId);
            s.source = '__saved';
        }
    } catch (e) {
        s.error = t('control.loadFailed', { message: e && e.message ? e.message : String(e) });
    }
    render();
}

async function bowireControlSave() {
    var s = bowireControl;
    var scope = bowireControlScope();
    try {
        var resp = await fetch(config.prefix + '/api/v1/control/bindings', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                workspaceId: scope.workspaceId,
                storageRoot: scope.storageRoot,
                expectedRevision: s.revision,
                document: { presetId: s.presetId, elements: s.elements, bindings: s.bindings },
            }),
        });
        if (!resp.ok) throw new Error((await resp.json().catch(function () { return {}; })).message || String(resp.status));
        var doc = await resp.json();
        s.revision = Number(doc.revision) || s.revision;
        s.source = '__saved';
        s.note = t('control.saved');
        s.error = '';
    } catch (e) {
        s.error = t('control.saveFailed', { message: e && e.message ? e.message : String(e) });
    }
    render();
}

function bowireControlArm() {
    var s = bowireControl;
    if (s.drive) {
        s.drive.arm();
        s.armed = true;
        s.note = '';
        render();
        return;
    }
    if (!s.bindings.length || s.opening) return;
    s.opening = true;
    s.error = '';
    s.note = '';
    s.drive = bowireOpenDrive(s.serverUrl || (typeof serverUrls !== 'undefined' && serverUrls[0]) || '', s.bindings, {
        onOpened: function () {
            s.opening = false;
            s.drive.arm();
            s.armed = true;
            render();
        },
        onSent: function (m) {
            s.sent[m.bindingId] = (s.sent[m.bindingId] || 0) + 1;
            bowireControlCount(m.bindingId);
        },
        onRejected: function (r) {
            s.refusals[r.bindingId] = r.message || r.code;
            render();
        },
        onNeutralised: function (cause) {
            if (cause !== 'release') s.armed = false;
            s.note = t('control.neutralised.' + bowireControlCamel(cause));
            render();
        },
        onDone: function () { bowireControlEnded(''); },
        onError: function (e) { bowireControlEnded(e && e.message ? e.message : String(e)); },
        onLost: function () { bowireControlEnded(t('control.lost')); },
    }, { protocol: s.protocol });
}

function bowireControlEnded(error) {
    var s = bowireControl;
    s.drive = null;
    s.armed = false;
    s.opening = false;
    s.held = {};
    if (error) s.error = error;
    render();
}

function bowireControlDisarm() {
    var s = bowireControl;
    if (s.drive) s.drive.close();
    s.armed = false;
    render();
}

function renderControlMain() {
    var s = bowireControl;
    if (!s.loaded) bowireControlLoad();
    if (!s.serverUrl && typeof serverUrls !== 'undefined' && serverUrls[0]) s.serverUrl = serverUrls[0];

    var options = bowireControlChoices().map(function (c) {
        return el('option', { value: c.value, selected: c.value === s.source ? 'selected' : null }, c.label);
    });

    var toolbar = el('div', { className: 'bowire-control-toolbar' }, [
        el('label', {}, [t('control.connection'), el('input', {
            type: 'text', value: s.serverUrl, className: 'bowire-settings-input bowire-control-server', disabled: s.drive ? 'disabled' : null,
            onChange: function (ev) { s.serverUrl = ev.target.value; },
        })]),
        el('label', {}, [t('control.preset'), el('select', {
            className: 'bowire-settings-select bowire-control-preset',
            disabled: s.drive ? 'disabled' : null,
            onChange: function (ev) { bowireControlPick(ev.target.value).then(render); },
        }, options)]),
        el('button', { type: 'button', className: 'bowire-settings-action-btn', disabled: s.bindings.length ? null : 'disabled',
            onClick: function () { bowireControlSave(); } }, t('control.save')),
        s.armed
            ? el('button', { id: 'bowire-control-disarm', type: 'button', className: 'bowire-control-arm bowire-control-armed', onClick: bowireControlDisarm }, t('control.disarm'))
            : el('button', { id: 'bowire-control-arm', type: 'button', className: 'bowire-control-arm', disabled: s.bindings.length && !s.opening ? null : 'disabled',
                onClick: bowireControlArm }, t('control.arm')),
    ]);

    var body = [toolbar];
    body.push(el('div', { className: 'bowire-control-hint' }, t('control.storageHint')));
    if (s.error) body.push(el('div', { className: 'bowire-control-error', role: 'alert' }, s.error));
    body.push(el('div', { className: 'bowire-control-note' }, s.note || (s.armed ? '' : t('control.armHint'))));
    if (!s.elements.length && !s.bindings.length) {
        body.push(el('div', { className: 'bowire-empty-state' }, (s.presets && !s.presets.length) ? t('control.noPresets') : t('control.empty')));
    } else {
        body.push(bowireControlRenderDeck());
    }
    body.push(bowireControlRenderElements());
    body.push(bowireControlRenderBindings());
    return el('div', { className: 'bowire-control-main' }, body);
}

if (typeof window !== 'undefined') {
    window.__bowireRailRenderers = window.__bowireRailRenderers || {};
    window.__bowireRailRenderers.controlMain = renderControlMain;
}
