// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1185, #1186 — the control rail: which cockpit is open (a saved one, a
// plugin preset, empty), saving, renaming and deleting cockpits, the default
// the rail opens with, and taking control. Nothing is sent until control
// is taken. #1209 — the rail is in one of three states: prepare (picking,
// checking, designing; no deck), watch (the deck, nothing sent) and operate
// (in control). Every way out of operate lands in watch. The deck (control-deck.js) draws the elements and sends their
// values; control-config.js edits elements and bindings.

var bowireControl = {
    presets: null,
    // The workspace's saved cockpits: {name, revision}, ordered by name.
    cockpits: [],
    // What the rail opens with: {cockpit} or {preset}, or {} for nothing.
    defaultChoice: {},
    // The saved cockpit on screen and its revision; '' and 0 for a preset or an empty panel.
    cockpit: '',
    revision: 0,
    // The name in the name field: saving under another one makes a copy.
    name: '',
    presetId: '',
    protocol: '',
    bindings: [],
    // The named controls on the deck; bindings read them.
    elements: [],
    // #1188 — what the display elements show, the watch that feeds them,
    // the last reading per display element, and which feeds the running streams serve.
    feeds: [],
    // The running watch (an AbortController), or null.
    watch: null,
    readings: {},
    feedsKey: '',
    // #1189 — which controller axes and buttons move the elements; and the
    // controller in use (null: the first connected one), the running frame
    // request, and per element what was last read and whether it holds it.
    gamepad: [],
    pad: { index: null, frame: 0, seen: false, last: {}, down: {}, held: {}, base: {}, gate: {}, hadControl: false },
    serverUrl: '',
    operation: null,
    inControl: false,
    // #1207 — per element, how its flown route goes: {state, active, distanceM, reason}.
    routes: {},
    opening: false,
    // #1215 — whether the target and its services are there: {target, reason, services}; null: nobody can say yet.
    reach: null,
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
    // What is on screen: 'cockpit:<name>', '<plugin>/<preset>', '__empty', or '' before anything was picked.
    source: '',
    // #1197 — counts the choices made: an answer that arrives for an older
    // one (the default loading late, a slow cockpit) is not shown.
    choice: 0,
    // #1202 — operating shows the deck; designing adds the configuration in a
    // side panel, one tab at a time: 'elements', 'bindings', 'feeds' or 'gamepad'.
    designing: false,
    designTab: 'elements',
    // #1209 — 'prepare' or 'watch'; in control, the rail operates whatever this says.
    mode: 'prepare',
    // The screen wake lock while operating: a lock, 'pending' while asked for, or null.
    wake: null,
    // Whether the rail listens for its emergency key.
    keys: false,
};

var BOWIRE_CONTROL_WATCHING_KEY = 'bowire.control.watching'; // i18n-exempt: a storage key

/** #1209 — the state the rail is in: 'prepare', 'watch' or 'operate'. */
function bowireControlStage() {
    var s = bowireControl;
    return s.inControl ? 'operate' : s.mode === 'watch' ? 'watch' : 'prepare';
}

/** Remember the cockpit being watched or flown, so a reload opens it in watch; '' forgets it. */
function bowireControlRemember(source) {
    try {
        if (typeof sessionStorage === 'undefined' || !sessionStorage) return;
        if (source) sessionStorage.setItem(BOWIRE_CONTROL_WATCHING_KEY, source);
        else sessionStorage.removeItem(BOWIRE_CONTROL_WATCHING_KEY);
    } catch (e) { /* storage refused: a reload opens prepare */ }
}

function bowireControlRemembered() {
    try {
        return typeof sessionStorage !== 'undefined' && sessionStorage ? sessionStorage.getItem(BOWIRE_CONTROL_WATCHING_KEY) : null;
    } catch (e) {
        return null;
    }
}

function bowireControlWatch() {
    var s = bowireControl;
    s.mode = 'watch';
    s.designing = false;
    bowireControlRemember(s.source);
    render();
}

function bowireControlBack() {
    var s = bowireControl;
    if (s.inControl || s.opening) return;
    s.mode = 'prepare';
    bowireControlRemember('');
    render();
}

/** Operating keeps the screen awake where the browser can; anything else lets go of it. */
function bowireControlWake(on) {
    var s = bowireControl;
    if (!on) {
        var lock = s.wake;
        s.wake = null;
        if (lock && lock !== 'pending' && typeof lock.release === 'function') lock.release().catch(function () {});
        return;
    }
    if (s.wake || typeof navigator === 'undefined' || !navigator || !navigator.wakeLock) return;
    s.wake = 'pending';
    navigator.wakeLock.request('screen').then(function (got) {
        if (s.wake === 'pending' && s.inControl) s.wake = got;
        else got.release().catch(function () {});
    }, function () {
        if (s.wake === 'pending') s.wake = null;
    });
}

/** #1212 — whether Esc is this panel's to act on: armed, it disarms before focus mode may leave. */
function bowireControlHoldsEscape() {
    var s = bowireControl;
    return !!(s.inControl || s.operation);
}

/** Esc releases control wherever the focus is: stopping comes before anything else the key does. */
function bowireControlKey(ev) {
    if (ev.key !== 'Escape' || !bowireControlHoldsEscape()) return;
    ev.preventDefault();
    bowireControlRelease();
}

/** In control: every stick and lever stands at its neutral, the controller held where it is not. */
function bowireControlTaken() {
    var s = bowireControl;
    s.inControl = true;
    s.mode = 'watch';
    s.held = {};
    bowireControlTakeNeutral();
    bowireControlRemember(s.source);
    bowireControlWake(true);
}

var BOWIRE_CONTROL_DESIGN_TABS = ['elements', 'bindings', 'feeds', 'gamepad', 'route', 'check'];

var BOWIRE_CONTROL_API = '/api/v1/control';
// Marks a saved cockpit among the choices, ahead of its name.
var BOWIRE_COCKPIT_PREFIX = 'cockpit:'; // i18n-exempt: an internal choice key, never shown

function bowireControlScope() {
    var query = typeof workspaceParam === 'function' ? workspaceParam(false) : '';
    var params = new URLSearchParams(query.charAt(0) === '?' ? query.slice(1) : query);
    return { workspaceId: params.get('workspaceId') || '', storageRoot: params.get('storageRoot') || '' };
}

// The workspace goes in the query, unless the request has a body that carries it.
function bowireControlUrl(path, extra, inBody) {
    var query = !inBody && typeof workspaceParam === 'function' ? workspaceParam(false) : '';
    if (extra) query += (query ? '&' : '?') + extra;
    return config.prefix + BOWIRE_CONTROL_API + path + query;
}

async function bowireControlFetch(path, init, extra) {
    var resp = await fetch(bowireControlUrl(path, extra, !!(init && init.body)), init);
    if (!resp.ok) throw new Error((await resp.json().catch(function () { return {}; })).message || String(resp.status));
    return resp.json();
}

function bowireControlSend(method, path, body, extra) {
    return bowireControlFetch(path, body === undefined
        ? { method: method }
        : { method: method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(Object.assign(bowireControlScope(), body)) }, extra);
}

function bowireControlCockpitPath(name) {
    return '/cockpits/' + encodeURIComponent(name);
}

function bowireControlCount(bindingId) {
    var cell = document.getElementById('bowire-control-sent-' + bindingId);
    if (cell) cell.textContent = String(bowireControl.sent[bindingId] || 0);
}

function bowireControlCopy(list) {
    return (list || []).map(function (item) { return Object.assign({}, item); });
}

function bowireControlFail(key, e) {
    bowireControl.error = t(key, { message: e && e.message ? e.message : String(e) });
}

/** Put bindings and elements on screen, fresh: no values, counters or refusals carried over. */
function bowireControlShow(bindings, elements, presetId, feeds, gamepad) {
    var s = bowireControl;
    s.bindings = bowireControlCopy(bindings);
    s.elements = bowireControlCopy(elements);
    s.feeds = bowireControlCopy(feeds);
    s.gamepad = bowireControlCopy(gamepad);
    s.readings = {};
    s.presetId = presetId || '';
    s.protocol = s.presetId.indexOf('/') > 0 ? s.presetId.split('/')[0] : '';
    s.values = {};
    s.held = {};
    s.sent = {};
    s.refusals = {};
    s.gen++;
    // #1197 — the feeds of the panel before stop now, not at the next
    // render: a message still on its way would be read as a feed of this
    // panel with the same id, and its derivation would start from the old
    // panel's samples.
    bowireControlStopFeeds();
    s.derived = {};
    s.sampleAt = {};
    s.placeheld = {};
}

function bowireControlUsePreset(preset) {
    var s = bowireControl;
    bowireControlShow(preset.bindings, preset.elements, preset.pluginId + '/' + preset.id, preset.feeds, preset.gamepad);
    s.source = preset.pluginId + '/' + preset.id;
    s.cockpit = '';
    s.revision = 0;
    if (!s.name) s.name = preset.displayName || preset.id;
}

function bowireControlShowCockpit(cockpit) {
    var s = bowireControl;
    bowireControlShow(cockpit.bindings, cockpit.elements, cockpit.presetId, cockpit.feeds, cockpit.gamepad);
    s.check = null; // #1223: the last check was of another cockpit
    s.cockpit = cockpit.name;
    s.name = cockpit.name;
    s.revision = Number(cockpit.revision) || 0;
    s.source = BOWIRE_COCKPIT_PREFIX + cockpit.name;
}

/** Keep the list of saved cockpits in step: put (or replace) one, or drop one by name. */
function bowireControlListed(name, revision) {
    var s = bowireControl;
    s.cockpits = s.cockpits.filter(function (c) { return c.name.toLowerCase() !== name.toLowerCase(); });
    if (revision) s.cockpits.push({ name: name, revision: revision });
    s.cockpits.sort(function (a, b) { return a.name.toLowerCase() < b.name.toLowerCase() ? -1 : a.name.toLowerCase() > b.name.toLowerCase() ? 1 : 0; });
}

/** What to open: a saved cockpit, a plugin preset, or empty. */
function bowireControlChoices() {
    var s = bowireControl;
    var list = [{ value: '', label: t('control.pickPreset') }];
    s.cockpits.forEach(function (c) {
        list.push({ value: BOWIRE_COCKPIT_PREFIX + c.name, label: t('control.source.cockpit', { name: c.name }) });
    });
    (s.presets || []).forEach(function (p) {
        list.push({ value: p.pluginId + '/' + p.id, label: t('control.source.preset', { name: p.displayName, plugin: p.pluginId }) });
    });
    list.push({ value: '__empty', label: t('control.source.empty') });
    return list;
}

/** Open a saved cockpit; `ticket` is the choice it answers (a new one when not given). */
async function bowireControlOpen(name, ticket) {
    var s = bowireControl;
    if (ticket === undefined) ticket = ++s.choice;
    try {
        var cockpit = await bowireControlFetch(bowireControlCockpitPath(name));
        if (ticket !== s.choice) return; // something else was picked meanwhile
        bowireControlShowCockpit(cockpit);
        bowireControl.error = '';
    } catch (e) {
        bowireControlFail('control.loadFailed', e);
    }
}

/** Open a choice. Nothing is saved until 'Save'. */
async function bowireControlPick(value) {
    var s = bowireControl;
    var ticket = ++s.choice;
    if (value.indexOf(BOWIRE_COCKPIT_PREFIX) === 0) {
        await bowireControlOpen(value.slice(BOWIRE_COCKPIT_PREFIX.length), ticket);
        return;
    }
    if (value === '__empty') {
        bowireControlShow([], [], '', []);
        s.source = '__empty';
        s.cockpit = '';
        s.revision = 0;
        return;
    }
    var preset = (s.presets || []).find(function (p) { return p.pluginId + '/' + p.id === value; });
    if (preset) bowireControlUsePreset(preset);
}

async function bowireControlLoad() {
    var s = bowireControl;
    s.loaded = true;
    s.error = '';
    // #1197 — the default opens only if nothing was picked while it loaded.
    var ticket = s.choice;
    try {
        s.presets = (await bowireControlFetch('/presets', undefined, 'pageSize=200')).presets || []; // i18n-exempt: a query parameter
        var cockpits = [];
        var token = '';
        do {
            var page = await bowireControlFetch('/cockpits', undefined, 'pageSize=200' + (token ? '&pageToken=' + encodeURIComponent(token) : ''));
            cockpits = cockpits.concat((page.cockpits || []).map(function (c) { return { name: c.name, revision: Number(c.revision) || 0 }; }));
            token = page.nextPageToken || '';
        } while (token);
        s.cockpits = cockpits;
        var chosen = await bowireControlFetch('/default');
        s.defaultChoice = chosen.cockpit ? { cockpit: chosen.cockpit } : chosen.preset ? { preset: chosen.preset } : {};
        // #1209 — a reload of a page that watched or flew a cockpit opens it in watch, never in control.
        var remembered = bowireControlRemembered();
        if (ticket !== s.choice) { /* the user picked something first */ }
        else if (remembered && bowireControlChoices().some(function (c) { return c.value === remembered; })) {
            await bowireControlPick(remembered);
            s.mode = 'watch';
        }
        else if (s.defaultChoice.cockpit) await bowireControlOpen(s.defaultChoice.cockpit, ticket);
        else if (s.defaultChoice.preset) await bowireControlPick(s.defaultChoice.preset);
    } catch (e) {
        bowireControlFail('control.loadFailed', e);
    }
    render();
}

/** Save under the name in the name field: the open cockpit when it is that name, else a new one (a copy). */
async function bowireControlSave() {
    var s = bowireControl;
    var name = (s.name || '').trim();
    if (!name) {
        s.error = t('control.nameNeeded');
        render();
        return false;
    }
    var same = s.cockpit && s.cockpit.toLowerCase() === name.toLowerCase();
    try {
        var saved = await bowireControlSend('PUT', bowireControlCockpitPath(name), {
            expectedRevision: same ? s.revision : 0,
            cockpit: { name: name, presetId: s.presetId, elements: s.elements, bindings: s.bindings, feeds: s.feeds, gamepad: s.gamepad },
        });
        s.cockpit = saved.name || name;
        s.name = s.cockpit;
        s.revision = Number(saved.revision) || s.revision;
        s.source = BOWIRE_COCKPIT_PREFIX + s.cockpit;
        bowireControlListed(s.cockpit, s.revision);
        s.note = t('control.saved', { name: s.cockpit });
        s.error = '';
        render();
        return true;
    } catch (e) {
        bowireControlFail('control.saveFailed', e);
        render();
        return false;
    }
}

/** Save the open cockpit under the new name, delete the old one; a default follows it. */
async function bowireControlRename() {
    var s = bowireControl;
    var old = s.cockpit;
    var oldRevision = s.revision;
    if (!old || old === (s.name || '').trim()) return;
    var wasDefault = s.defaultChoice.cockpit && s.defaultChoice.cockpit.toLowerCase() === old.toLowerCase();
    if (!(await bowireControlSave())) return;
    try {
        await bowireControlSend('DELETE', bowireControlCockpitPath(old), undefined, 'expectedRevision=' + oldRevision);
        bowireControlListed(old, 0);
        if (wasDefault) await bowireControlSetDefault(true);
        s.note = t('control.renamed', { from: old, name: s.cockpit });
    } catch (e) {
        bowireControlFail('control.deleteFailed', e);
    }
    render();
}

async function bowireControlDelete() {
    var s = bowireControl;
    if (!s.cockpit) return;
    var name = s.cockpit;
    try {
        await bowireControlSend('DELETE', bowireControlCockpitPath(name), undefined, 'expectedRevision=' + s.revision);
        bowireControlListed(name, 0);
        if (s.defaultChoice.cockpit && s.defaultChoice.cockpit.toLowerCase() === name.toLowerCase()) s.defaultChoice = {};
        await bowireControlPick('__empty'); // i18n-exempt: an internal choice key
        s.name = '';
        s.note = t('control.deleted', { name: name });
        s.error = '';
    } catch (e) {
        bowireControlFail('control.deleteFailed', e);
    }
    render();
}

/** Whether what is open is the default. */
function bowireControlIsDefault() {
    var s = bowireControl;
    return !!((s.cockpit && s.defaultChoice.cockpit === s.cockpit)
        || (!s.cockpit && s.presetId && s.source === s.presetId && s.defaultChoice.preset === s.presetId));
}

/** Make what is open the default (a saved cockpit or a preset), or clear the default. */
async function bowireControlSetDefault(on) {
    var s = bowireControl;
    var value = !on ? {} : s.cockpit ? { cockpit: s.cockpit } : s.presetId && s.source === s.presetId ? { preset: s.presetId } : null;
    if (!value) return;
    try {
        var set = await bowireControlSend('PUT', '/default', { default: value });
        s.defaultChoice = set && set.cockpit ? { cockpit: set.cockpit } : set && set.preset ? { preset: set.preset } : value;
        s.error = '';
    } catch (e) {
        bowireControlFail('control.defaultFailed', e);
    }
    render();
}

/** #1211: an administrator takes the target from the session holding it. */
function bowireControlTakeOver() {
    bowireControl.takeOver = true;
    bowireControlTake();
}

/** #1211: Take over, after a take refused because another session holds the target, for an administrator. */
function bowireControlTakeOverButton() {
    var s = bowireControl;
    if (!s.held || s.opening || typeof bowireCanAdminister !== 'function' || !bowireCanAdminister()) return null;
    return el('button', { id: 'bowire-control-take-over', type: 'button', className: 'bowire-settings-action-btn',
        title: t('control.takeOverHint'), onClick: bowireControlTakeOver }, t('control.takeOver'));
}

function bowireControlTake() {
    var s = bowireControl;
    // #1215: a target that is not there is not taken; the bar says why.
    if (bowireControlTakeBlocked()) return;
    s.held = false;
    if (s.operation) {
        // #1215: in control once the server says taken.
        s.opening = true;
        s.note = '';
        s.operation.take(s.takeOver ? { takeOver: true } : undefined);
        s.takeOver = false;
        render();
        return;
    }
    if (!s.bindings.length || s.opening) return;
    // Taking control shows the deck at once; however it ends, the rail stays there.
    s.mode = 'watch';
    s.designing = false;
    s.opening = true;
    s.error = '';
    s.note = '';
    // An operation that was let go still reports its end: only the operation in use may change the panel.
    var operation = null;
    function mine() { return s.operation === operation; }
    operation = bowireOpenOperate(s.serverUrl || (typeof serverUrls !== 'undefined' && serverUrls[0]) || '', s.bindings, {
        // #1215: opened, then take; in control only once the server says taken.
        onOpened: function (opened) {
            if (!mine()) return;
            // #1211: Watch names the sessions in control; this one is left out of the notice.
            s.sessionId = (opened && opened.sessionId) || null;
            operation.take(s.takeOver ? { takeOver: true } : undefined);
            s.takeOver = false;
            render();
        },
        onTaken: function () {
            if (!mine()) return;
            s.opening = false;
            bowireControlTaken();
            render();
        },
        onTakeRefused: function (m) {
            if (!mine()) return;
            operation.close();
            if (typeof bowireControlRoutesEnded === 'function') bowireControlRoutesEnded();
            s.operation = null;
            s.inControl = false;
            s.opening = false;
            s.mode = 'watch';
            s.error = t('control.reach.refused', { reason: m.reason || t('control.reach.unreachable') });
            // #1211: held by another session: an administrator is offered Take over.
            s.held = !!m.held;
            render();
        },
        onReachability: function (m) {
            if (!mine() || typeof bowireControlReachReported !== 'function') return;
            bowireControlReachReported(m);
            render();
        },
        onSent: function (m) {
            if (!mine()) return;
            s.sent[m.bindingId] = (s.sent[m.bindingId] || 0) + 1;
            bowireControlCount(m.bindingId);
        },
        onRejected: function (r) {
            if (!mine()) return;
            s.refusals[r.bindingId] = r.message || r.code;
            render();
        },
        onNeutralised: function (cause, by) {
            if (!mine()) return;
            if (cause !== 'release') {
                // A take the server ended this way is over too: no Taking control… without a way out.
                s.opening = false;
                s.inControl = false;
                bowireControlWake(false);
            }
            bowireControlShowNeutral();
            s.note = t('control.neutralised.' + bowireControlCamel(cause), { name: by || '' });
            render();
        },
        // #1207: how a flown route goes, per element.
        onRoute: function (route) {
            if (!mine() || typeof bowireControlRouteReported !== 'function') return;
            bowireControlRouteReported(route);
            render();
        },
        onDone: function () { if (mine()) bowireControlEnded(''); },
        onError: function (e) { if (mine()) bowireControlEnded(e && e.message ? e.message : String(e)); },
        onLost: function () { if (mine()) bowireControlEnded(t('control.lost')); },
    }, { protocol: s.protocol, cockpit: bowireControlOpenLabel(), feeds: bowireControlChoicesFeeds() });
    s.operation = operation;
}

function bowireControlEnded(error) {
    var s = bowireControl;
    if (typeof bowireControlRoutesEnded === 'function') bowireControlRoutesEnded();
    s.operation = null;
    s.inControl = false;
    s.opening = false;
    s.held = {};
    bowireControlWake(false);
    if (error) s.error = error;
    render();
}

/** Close the operation and forget it at once: taking control again opens a new one, never the closing one. */
function bowireControlRelease() {
    var s = bowireControl;
    if (s.operation) s.operation.close();
    if (typeof bowireControlRoutesEnded === 'function') bowireControlRoutesEnded();
    s.operation = null;
    s.inControl = false;
    s.opening = false;
    s.held = {};
    s.note = t('control.released');
    bowireControlWake(false);
    render();
}

/** #1209 — prepare: what is ready to fly, and why taking control is not. */
function bowireControlChecklist() {
    var s = bowireControl;
    var items = [];
    function item(ok, text) { items.push({ ok: ok, text: text }); }
    item(!!s.serverUrl, s.serverUrl ? t('control.check.connection', { url: s.serverUrl }) : t('control.check.noConnection'));
    var target = bowireControlReachCheckItem();
    item(target.ok, target.text);
    item(s.bindings.length > 0, s.bindings.length ? t('control.check.bindings', { n: s.bindings.length }) : t('control.check.noBindings'));
    function has(f) {
        var r = s.readings[f.element];
        return !!r && (f.value ? !!r.values && r.values[f.value] !== undefined : r.value !== undefined);
    }
    if (s.feeds.length) item(s.feeds.every(has), t('control.check.feeds', { n: s.feeds.filter(has).length, m: s.feeds.length }));
    var position = s.feeds.filter(function (f) { return f.value === 'latitude'; });
    if (position.length) item(position.some(has), position.some(has) ? t('control.check.position') : t('control.check.noPosition'));
    if (s.gamepad.length) {
        var pad = typeof bowireControlPadInUse === 'function' ? bowireControlPadInUse() : null;
        item(!!pad, pad ? t('control.check.controller', { name: pad.id }) : t('control.check.noController'));
    }
    return el('ul', { className: 'bowire-control-checklist', 'aria-label': t('control.check.title') }, items.map(function (i) {
        // ok null: nobody can say (#1215).
        return el('li', { className: i.ok === null ? 'bowire-control-check-unknown' : i.ok ? 'bowire-control-check-ok' : 'bowire-control-check-open' }, [
            el('span', { className: 'bowire-control-check-mark', 'aria-hidden': 'true' }, i.ok === null ? '?' : i.ok ? '\u2713' : '\u2717'),
            el('span', {}, i.text),
        ]);
    }));
}

/** #1338 — the feeds the bindings' choices feeds name: the server reads each for the list its binding sends from. */
function bowireControlChoicesFeeds() {
    var s = bowireControl;
    var named = s.bindings.map(function (b) { return b.choicesFeed; }).filter(function (id) { return id; });
    return (s.feeds || []).filter(function (f) { return named.indexOf(f.id) >= 0; });
}

/** #1209 — what is open: a saved cockpit by its name, a preset by its own; never the name field, which names a copy to save. */
function bowireControlOpenLabel() {
    var s = bowireControl;
    if (s.cockpit) return s.cockpit;
    var preset = (s.presets || []).find(function (p) { return p.pluginId + '/' + p.id === s.source; });
    return preset ? (preset.displayName || preset.id) : '';
}

/** #1209 — watch and operate: the state, the reason, and the one way on and back. */
function bowireControlStateBar(stage) {
    var s = bowireControl;
    var held = typeof bowireControlPadHeldLabels === 'function' ? bowireControlPadHeldLabels() : [];
    var route = typeof bowireControlRouteSummary === 'function' ? bowireControlRouteSummary() : '';
    var parts = [
        el('span', { className: 'bowire-control-state' }, stage === 'operate'
            ? ['\u25CF ', t('control.state.inControl')]
            : ['\u25C9 ', s.opening ? t('control.state.taking') : t('control.state.watching')]),
        el('span', { className: 'bowire-control-state-name' }, bowireControlOpenLabel()),
        bowireControlReachLine(stage),
        bowireControlOperatorsLine(),
    ];
    var blocked = bowireControlTakeBlocked();
    if (s.error) parts.push(el('span', { className: 'bowire-control-state-reason bowire-control-error' }, s.error), bowireControlTakeOverButton());
    else if (s.note) parts.push(el('span', { className: 'bowire-control-state-reason' }, s.note));
    if (stage === 'operate' && held.length) parts.push(el('span', { className: 'bowire-control-state-hold' }, t('control.centre', { names: held.join(', ') })));
    if (route) parts.push(el('span', { className: 'bowire-control-state-route' }, route));
    // #1214: aborting is an intervention; Watch says how to get there instead of offering it.
    var autonomous = stage !== 'operate' && typeof bowireControlAutonomous === 'function' ? bowireControlAutonomous() : null;
    if (autonomous) parts.push(el('span', { id: 'bowire-control-autonomous-hint', className: 'bowire-control-state-reason' }, t('control.route.takeToAbort')));
    parts.push(el('span', { className: 'bowire-control-state-actions' }, stage === 'operate'
        ? [el('button', { id: 'bowire-control-release', type: 'button', className: 'bowire-control-take bowire-control-in-control', title: t('control.releaseHint'),
            onClick: bowireControlRelease }, t('control.release'))]
        : [
            el('button', { id: 'bowire-control-take', type: 'button', className: 'bowire-control-take', title: blocked || null,
                disabled: s.bindings.length && !s.opening && !blocked ? null : 'disabled', onClick: bowireControlTake }, t('control.take')),
            el('button', { id: 'bowire-control-back', type: 'button', className: 'bowire-settings-action-btn',
                disabled: s.opening ? 'disabled' : null, onClick: bowireControlBack }, t('control.back')),
        ]));
    return el('div', { className: 'bowire-control-statebar bowire-control-statebar-' + stage, role: 'status', 'aria-live': 'polite' }, parts);
}

function renderControlMain() {
    var s = bowireControl;
    if (!s.loaded) bowireControlLoad();
    if (!s.serverUrl && typeof serverUrls !== 'undefined' && serverUrls[0]) s.serverUrl = serverUrls[0];
    if (typeof bowireControlStartFeeds === 'function') bowireControlStartFeeds();
    if (typeof bowireControlStartPad === 'function') bowireControlStartPad();
    if (!s.keys && typeof document !== 'undefined' && document && typeof document.addEventListener === 'function') {
        s.keys = true;
        document.addEventListener('keydown', bowireControlKey);
    }

    var stage = bowireControlStage();
    var deck = (!s.elements.length && !s.bindings.length)
        ? el('div', { className: 'bowire-empty-state' }, (s.presets && !s.presets.length) ? t('control.noPresets') : t('control.empty'))
        : null;
    if (stage !== 'prepare') {
        return el('div', { className: 'bowire-control-main bowire-control-' + stage }, [
            bowireControlStateBar(stage),
            deck || bowireControlRenderDeck(),
        ]);
    }

    var options = bowireControlChoices().map(function (c) {
        return el('option', { value: c.value, selected: c.value === s.source ? 'selected' : null }, c.label);
    });

    var toolbar = el('div', { className: 'bowire-control-toolbar' }, [
        el('label', {}, [t('control.connection'), el('input', {
            type: 'text', value: s.serverUrl, className: 'bowire-settings-input bowire-control-server', disabled: s.operation ? 'disabled' : null,
            onChange: function (ev) { s.serverUrl = ev.target.value; },
        })]),
        el('label', {}, [t('control.preset'), el('select', {
            className: 'bowire-settings-select bowire-control-preset',
            disabled: s.operation ? 'disabled' : null,
            onChange: function (ev) { bowireControlPick(ev.target.value).then(render); },
        }, options)]),
        el('button', {
            id: 'bowire-control-design', type: 'button', className: 'bowire-settings-action-btn' + (s.designing ? ' bowire-control-designing' : ''),
            'aria-pressed': s.designing ? 'true' : 'false', disabled: s.operation ? 'disabled' : null, title: t('control.designHint'),
            onClick: function () { s.designing = !s.designing; render(); },
        }, s.designing ? t('control.designDone') : t('control.design')),
        el('button', { id: 'bowire-control-watch', type: 'button', className: 'bowire-settings-action-btn', title: t('control.watchHint'),
            disabled: s.designing || (!s.elements.length && !s.bindings.length) ? 'disabled' : null,
            onClick: bowireControlWatch }, t('control.watch')),
        el('button', { id: 'bowire-control-take', type: 'button', className: 'bowire-control-take', title: bowireControlTakeBlocked() || null,
            disabled: s.bindings.length && !s.opening && !s.designing && !bowireControlTakeBlocked() ? null : 'disabled',
            onClick: bowireControlTake }, t('control.take')),
    ]);

    var body = [toolbar];
    if (s.error) body.push(el('div', { className: 'bowire-control-error', role: 'alert' }, [s.error, bowireControlTakeOverButton()]));
    if (s.note) body.push(el('div', { className: 'bowire-control-note' }, s.note));
    body.push(s.designing
        ? el('div', { className: 'bowire-control-designer' }, [el('div', { className: 'bowire-control-designer-deck' }, [deck || bowireControlRenderDeck()]), bowireControlRenderDesignPanel()])
        : deck || el('div', { className: 'bowire-control-prepare' }, [
            bowireControlChecklist(),
            // The checklist says how the target stands; the line adds Check again when it is gone (#1215).
            bowireControlTakeBlocked() ? bowireControlReachLine('prepare') : null,
            bowireControlOperatorsLine(),
            el('div', { className: 'bowire-control-hint' }, t('control.takeHint')),
        ]));
    return el('div', { className: 'bowire-control-main bowire-control-prepare-main' }, body);
}

/** #1202 — the side panel while designing: saving, then one configuration tab. */
function bowireControlRenderDesignPanel() {
    var s = bowireControl;
    var renaming = !!s.cockpit && !!(s.name || '').trim() && (s.name || '').trim() !== s.cockpit;
    var isDefault = bowireControlIsDefault();
    var saving = el('div', { className: 'bowire-control-toolbar bowire-control-design-save' }, [
        el('label', {}, [t('control.name'), el('input', {
            type: 'text', value: s.name, className: 'bowire-settings-input bowire-control-name', maxLength: 64,
            onInput: function (ev) { s.name = ev.target.value; },
            onChange: function () { render(); },
        })]),
        el('button', { id: 'bowire-control-save', type: 'button', className: 'bowire-settings-action-btn',
            disabled: s.bindings.length || s.elements.length ? null : 'disabled',
            title: t('control.saveHint'), onClick: function () { bowireControlSave(); } }, t('control.save')),
        // #1223: a dry run of what Take control would find.
        typeof bowireControlCheck === 'function'
            ? el('button', { id: 'bowire-control-check', type: 'button', className: 'bowire-settings-action-btn',
                disabled: s.bindings.length || (s.feeds || []).length ? null : 'disabled',
                title: t('control.dryRun.hint'), onClick: function () { bowireControlCheck(); } }, t('control.dryRun.run'))
            : null,
        renaming
            ? el('button', { id: 'bowire-control-rename', type: 'button', className: 'bowire-settings-action-btn',
                onClick: function () { bowireControlRename(); } }, t('control.rename', { from: s.cockpit }))
            : null,
        s.cockpit
            ? el('button', { id: 'bowire-control-delete', type: 'button', className: 'bowire-settings-action-btn', disabled: s.operation ? 'disabled' : null,
                onClick: function () { bowireControlDelete(); } }, t('control.delete'))
            : null,
        el('label', { className: 'bowire-control-default', title: t('control.defaultHint') }, [el('input', {
            id: 'bowire-control-default', type: 'checkbox', checked: isDefault ? 'checked' : null,
            disabled: s.cockpit || (s.presetId && s.source === s.presetId) ? null : 'disabled',
            onChange: function (ev) { bowireControlSetDefault(ev.target.checked); },
        }), t('control.makeDefault')]),
    ]);
    var current = BOWIRE_CONTROL_DESIGN_TABS.indexOf(s.designTab) < 0 ? 'elements' : s.designTab;
    var tabs = el('div', { className: 'bowire-control-design-tabs', role: 'tablist', 'aria-label': t('control.design') },
        BOWIRE_CONTROL_DESIGN_TABS.map(function (key) {
            return el('button', {
                id: 'bowire-control-tab-' + key, type: 'button', role: 'tab', className: 'bowire-control-design-tab',
                'aria-selected': key === current ? 'true' : 'false', 'aria-controls': 'bowire-control-tabpanel',
                tabIndex: key === current ? 0 : -1,
                onClick: function () { s.designTab = key; render(); },
            }, t('control.' + key));
        }));
    var content = current === 'elements' ? bowireControlRenderElements()
        : current === 'bindings' ? bowireControlRenderBindings()
        : current === 'feeds' ? (typeof bowireControlRenderFeeds === 'function' ? bowireControlRenderFeeds() : null)
        : current === 'route' ? (typeof bowireControlRenderGuidance === 'function' ? bowireControlRenderGuidance() : null)
        : current === 'check' ? (typeof bowireControlRenderCheck === 'function' ? bowireControlRenderCheck() : null)
        : (typeof bowireControlRenderGamepad === 'function' ? bowireControlRenderGamepad() : null);
    return el('aside', { className: 'bowire-control-design-panel', 'aria-label': t('control.design') }, [
        saving,
        el('div', { className: 'bowire-control-hint' }, t('control.storageHint')),
        tabs,
        el('div', { id: 'bowire-control-tabpanel', role: 'tabpanel', 'aria-labelledby': 'bowire-control-tab-' + current,
            className: 'bowire-control-design-body' }, [content]),
    ]);
}

if (typeof window !== 'undefined') {
    window.__bowireRailRenderers = window.__bowireRailRenderers || {};
    window.__bowireRailRenderers.controlMain = renderControlMain;
}
