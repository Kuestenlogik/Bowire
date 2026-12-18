// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1188 — instruments: readouts, gauges, dials and lamps, each fed by a
// server-streaming method of the connection. bowire.control.v1 Watch opens
// them through the invocation pipeline (same rights, audit and errors as any
// call) and carries them all over one stream, while the control rail is
// shown, in control or not; leaving the rail ends it. Each message moves its
// instruments in place, without a full render.

var BOWIRE_CONTROL_DISPLAYS = ['readout', 'gauge', 'dial', 'lamp'];
// Schemes the workbench shares between protocols; any other names the protocol.
var BOWIRE_CONTROL_SHARED_SCHEMES = ['http', 'https', 'ws', 'wss'];
var BOWIRE_CONTROL_NO_VALUE = '–'; // i18n-exempt: a dash for no value yet

function bowireControlIsDisplay(kind) {
    return BOWIRE_CONTROL_DISPLAYS.indexOf(kind) >= 0;
}

/** Whether a feed can go to an element of this kind: a display, or an extension's instrument (#1193). */
function bowireControlShowsFeeds(kind) {
    return bowireControlIsDisplay(kind) || bowireControlIsInstrument(kind);
}

/** The protocol an address names by its scheme, as the operation takes it: '' for http(s) and ws(s). */
function bowireControlProtocolOf(url) {
    var end = String(url || '').indexOf('://');
    if (end <= 0) return '';
    var scheme = url.slice(0, end).toLowerCase();
    return BOWIRE_CONTROL_SHARED_SCHEMES.indexOf(scheme) >= 0 ? '' : scheme;
}

/**
 * A value out of a message by a dotted path; undefined when it is not there.
 * A list entry is picked by position, [0], or by a field of it, [AxisId=Yaw],
 * since a report need not keep its entries in one order. A dot inside a pick
 * belongs to its value: [Name=WhepUri.Daylight].
 * #1245 — a pick's value may name another value of the element in braces,
 * [Name=WhepUri.{channel}]: `values` fills it; one not known yet matches any text.
 */
function bowireControlReadPath(obj, path, values) {
    var current = obj;
    var parts = bowireControlPathParts(path);
    for (var i = 0; i < parts.length; i++) {
        var m = /^([^[\]]*)((?:\[[^\]]+\])*)$/.exec(parts[i]);
        if (!m) return undefined;
        if (m[1]) {
            if (current == null || typeof current !== 'object' || !(m[1] in current)) return undefined;
            current = current[m[1]];
        }
        var picks = m[2] ? m[2].slice(1, -1).split('][') : [];
        for (var j = 0; j < picks.length; j++) {
            if (!Array.isArray(current)) return undefined;
            current = bowireControlPickEntry(current, picks[j], values);
            if (current === undefined) return undefined;
        }
    }
    return current;
}

/** #1245 — a path's parts: split at its dots, but not at a dot inside a pick. */
function bowireControlPathParts(path) {
    var text = String(path || '');
    var parts = [];
    var current = '';
    var depth = 0;
    for (var i = 0; i < text.length; i++) {
        var c = text.charAt(i);
        if (c === '[') depth++;
        else if (c === ']') depth = Math.max(0, depth - 1);
        if (c === '.' && depth === 0) { parts.push(current); current = ''; } else current += c;
    }
    parts.push(current);
    return parts;
}

/** #1245 — the names of the values a path's placeholders refer to. */
function bowireControlPlaceholders(path) {
    var names = [];
    String(path || '').replace(/\{([A-Za-z0-9_-]+)\}/g, function (all, name) {
        if (names.indexOf(name) < 0) names.push(name);
        return all;
    });
    return names;
}

function bowireControlPickEntry(list, pick, values) {
    if (/^\d+$/.test(pick)) return Number(pick) < list.length ? list[Number(pick)] : undefined;
    var eq = pick.indexOf('=');
    if (eq <= 0) return undefined;
    var field = pick.slice(0, eq);
    var wanted = bowireControlWanted(pick.slice(eq + 1), values);
    return list.find(function (entry) { return wanted(String(bowireControlReadPath(entry, field, values))); });
}

/** #1245 — what a pick's value accepts: the text itself, or with its placeholders filled; an unknown one matches anything. */
function bowireControlWanted(wanted, values) {
    if (wanted.indexOf('{') < 0) return function (text) { return text === wanted; };
    var escape = function (part) { return part.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'); };
    var pattern = '';
    var last = 0;
    var re = /\{([A-Za-z0-9_-]+)\}/g;
    var m;
    while ((m = re.exec(wanted))) {
        pattern += escape(wanted.slice(last, m.index));
        var known = values ? values[m[1]] : undefined;
        pattern += known === undefined || known === null ? '[\\s\\S]*' : escape(String(known));
        last = re.lastIndex;
    }
    var rx = new RegExp('^' + pattern + escape(wanted.slice(last)) + '$');
    return function (text) { return rx.test(text); };
}

/** Whether a message is one a feed reads: its filter 'KeyId=Drone_1', or every message without one. */
function bowireControlMatches(feed, message) {
    var filter = String(feed.match || '').trim();
    if (!filter) return true;
    var eq = filter.indexOf('=');
    if (eq <= 0) return true;
    return String(bowireControlReadPath(message, filter.slice(0, eq).trim())) === filter.slice(eq + 1).trim();
}

/** What a display shows for a reading: its text, how full a gauge is, a dial's angle, a lamp. */
function bowireControlDisplayParts(element, feed, reading) {
    var value = reading ? reading.value : undefined;
    var unit = (feed && feed.unit) || '';
    var text;
    if (value === undefined || value === null) text = BOWIRE_CONTROL_NO_VALUE;
    else if (typeof value === 'number') text = String(Number(value.toFixed(3))) + (unit ? (unit === '°' || unit === '%' ? '' : ' ') + unit : '');
    else text = String(value);
    var n = typeof value === 'number' ? value : value === true ? 1 : 0;
    var min = Number(feed && feed.min) || 0;
    var max = Number(feed && feed.max);
    var fraction = max > min ? Math.min(1, Math.max(0, (n - min) / (max - min))) : 0;
    var angle = element.kind === 'dial' ? ((n % 360) + 360) % 360 : 0;
    return { text: text, fraction: fraction, angle: angle, on: value === true || n > 0 };
}

function bowireControlRotation(angle) {
    return 'rotate(' + angle + 'deg)'; // i18n-exempt: a CSS transform
}

function bowireControlFeedOf(elementId) {
    return bowireControl.feeds.find(function (f) { return f.element === elementId; }) || null;
}

/** Move an instrument to its reading in place: frames come faster than the app renders. */
function bowireControlShowReading(elementId) {
    var s = bowireControl;
    var element = s.elements.find(function (e) { return e.id === elementId; });
    if (!element) return;
    if (bowireControlIsInstrument(element.kind)) {
        bowireControlShowInstrument(element);
        return;
    }
    var reading = s.readings[elementId] || {};
    var parts = bowireControlDisplayParts(element, bowireControlFeedOf(elementId), reading);
    var text = document.getElementById(bowireControlElementKey(element, 'text'));
    if (text) text.textContent = reading.error ? reading.error : parts.text;
    var fill = document.getElementById(bowireControlElementKey(element, 'fill'));
    if (fill) fill.style.width = Math.round(parts.fraction * 100) + '%';
    var needle = document.getElementById(bowireControlElementKey(element, 'needle'));
    if (needle) needle.style.transform = bowireControlRotation(parts.angle);
    var lamp = document.getElementById(bowireControlElementKey(element, 'lamp'));
    if (lamp) lamp.className = 'bowire-control-lamp' + (parts.on ? ' bowire-control-lamp-on' : '');
}

function bowireControlReading(feed, frame) {
    var s = bowireControl;
    if (frame && frame.error && frame.error.message) {
        s.readings[feed.element] = { error: frame.error.message };
    } else {
        var data = frame ? frame.data : null;
        var message = data;
        if (typeof data === 'string') {
            try { message = JSON.parse(data); } catch (e) { message = null; }
        }
        if (!bowireControlMatches(feed, message)) return;
        // #1245 — a path that names another value of the element is read again when that value changes.
        if (bowireControlPlaceholders(feed.valuePath).length) {
            s.placeheld = s.placeheld || {};
            s.placeheld[feed.id] = { message: message, receivedAt: frame.receivedAt };
        }
        if (!bowireControlTakeSample(feed, message, frame.receivedAt)) return;
    }
    bowireControlShowReading(feed.element);
}

/**
 * Fold one message into the reading of a feed's element; false when it is
 * older than the last one the feed used and so changes nothing.
 */
function bowireControlTakeSample(feed, message, receivedAt) {
    var s = bowireControl;
    var known = (s.readings[feed.element] || {}).values;
    var sample = bowireControlSample(feed, message, receivedAt, known);
    if (!sample) {
        s.readings[feed.element] = Object.assign({}, s.readings[feed.element], { missing: true });
        return true;
    }
    // #1200 — a replayed or out-of-order message never moves an instrument back.
    s.sampleAt = s.sampleAt || {};
    if (sample.at < s.sampleAt[feed.id]) return false;
    s.sampleAt[feed.id] = sample.at;
    s.derived = s.derived || {};
    var out = bowireControlDerive(feed.derive || '', s.derived[feed.id] || null, sample);
    s.derived[feed.id] = out.state;
    var prior = s.readings[feed.element] || {};
    var next = { value: prior.value, values: Object.assign({}, prior.values), at: sample.at };
    // #1227: first is the value becoming known. A derived value may stay
    // unknown for long (no course while hovering); counting each of
    // those messages as the first redrew the workbench on every one.
    var had = feed.value ? prior.values !== undefined && prior.values[feed.value] !== undefined : prior.value !== undefined;
    var first = !had && out.value !== undefined;
    var changed = feed.value && (!prior.values || prior.values[feed.value] !== out.value);
    if (feed.value) next.values[feed.value] = out.value;
    else next.value = out.value;
    s.readings[feed.element] = next;
    // #1245 — the element's other feeds whose path names this value read their last message again.
    if (changed && s.placeheld) {
        s.feeds.forEach(function (other) {
            var held = s.placeheld[other.id];
            if (other === feed || other.element !== feed.element || !held) return;
            if (bowireControlPlaceholders(other.valuePath).indexOf(feed.value) >= 0) bowireControlTakeSample(other, held.message, held.receivedAt);
        });
    }
    // #1209 — preparing, the checklist counts the feeds that deliver: their first value redraws it.
    if (first && typeof bowireControlStage === 'function' && bowireControlStage() === 'prepare') render();
    return true;
}

/**
 * #1200 — when a message says it was taken (ms), from what a feed's time
 * path reads: ISO text, or seconds and nanoseconds in any letter case.
 * NaN when it says nothing usable.
 */
function bowireControlTakenAt(value) {
    if (typeof value === 'string') return Date.parse(value);
    if (!value || typeof value !== 'object') return NaN;
    var seconds, nanos = 0;
    Object.keys(value).forEach(function (k) {
        var key = k.toLowerCase();
        if (key === 'seconds') seconds = Number(value[k]);
        else if (key === 'nanos' || key === 'nanoseconds') nanos = Number(value[k]) || 0;
    });
    return bowireControlIsNumber(seconds) ? seconds * 1000 + nanos / 1e6 : NaN;
}

/**
 * What a feed reads out of a message: its value, or for a ground speed or a
 * course the latitude and the longitude; null when the message lacks it.
 * Its time is when the message says it was taken, where the feed names a
 * time path, else when the host received it. #1245: `values`, the element's
 * values so far, fill the placeholders of the value path.
 */
function bowireControlSample(feed, message, receivedAt, values) {
    var parsed = feed.timePath ? bowireControlTakenAt(bowireControlReadPath(message, feed.timePath)) : NaN;
    if (isNaN(parsed)) parsed = receivedAt ? Date.parse(receivedAt) : NaN;
    var at = isNaN(parsed) ? Date.now() : parsed;
    if (feed.derive === 'ground_speed' || feed.derive === 'course') {
        var lat = bowireControlReadPath(message, feed.valuePath);
        var lon = bowireControlReadPath(message, feed.longitudePath);
        return lat === undefined || lon === undefined ? null : { at: at, lat: lat, lon: lon };
    }
    var value = bowireControlReadPath(message, feed.valuePath, values);
    return value === undefined ? null : { at: at, value: value };
}

/**
 * What the watch was opened for: the calls, nothing more. What a message is
 * read for (value path, filter, range, unit) is looked up when it arrives.
 */
function bowireControlFeedsKey() {
    return bowireControlReadingsKey() + '|' + bowireControlReachServices().join(',');
}

/** #1217: what the instruments read from; the readings hold while it stays the same. */
function bowireControlReadingsKey() {
    var s = bowireControl;
    return s.serverUrl + '|' + JSON.stringify(s.feeds.map(function (f) {
        return [f.id, f.service, f.method, f.request];
    }));
}

function bowireControlStopFeeds() {
    var s = bowireControl;
    if (s.watch) s.watch.abort();
    s.watch = null;
    s.feedsKey = '';
}

function bowireControlFeedById(id) {
    return bowireControl.feeds.find(function (f) { return f.id === id; }) || null;
}

/** One event of the watch: a message for its feeds, a stream that ended, or the server's refusal. */
function bowireControlWatchEvent(event) {
    var s = bowireControl;
    // A gRPC status in the stream (transcoding writes one when the call fails): its message is text.
    if (typeof event.code === 'number') {
        if (event.code !== 0) bowireControlWatchFailed(event.message || String(event.code));
    } else if (event.message) {
        (event.message.feedIds || []).forEach(function (id) {
            var feed = bowireControlFeedById(id);
            if (!feed) return;
            bowireControlReading(feed, { data: event.message.data, receivedAt: event.message.receivedAt,
                error: event.message.error ? { message: event.message.error } : null });
        });
    } else if (event.operators) {
        bowireControlOperatorsReported(event.operators);
        render();
    } else if (event.reachability) {
        // #1215: whether the target and its services are there, now and at each change.
        bowireControlReachReported(event.reachability);
        render();
    } else if (event.ended) {
        (event.ended.feedIds || []).forEach(function (id) {
            var feed = bowireControlFeedById(id);
            if (!feed) return;
            s.readings[feed.element] = Object.assign({}, s.readings[feed.element],
                event.ended.message ? { error: event.ended.message } : { ended: true });
            bowireControlShowReading(feed.element);
        });
    }
}

function bowireControlWatchFailed(reason) {
    var s = bowireControl;
    s.feeds.forEach(function (feed) {
        s.readings[feed.element] = Object.assign({}, s.readings[feed.element], { error: reason });
        bowireControlShowReading(feed.element);
    });
}

/** Read the watch's response: one JSON event a line, until it ends or is aborted. */
async function bowireControlReadWatch(request, controller) {
    var resp;
    try {
        resp = await fetch(config.prefix + '/api/v1/control:watch', {
            method: 'POST', signal: controller.signal,
            headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(request),
        });
        if (!resp.ok) {
            var problem = await resp.json().catch(function () { return {}; });
            bowireControlWatchFailed(problem.message || String(resp.status));
            return;
        }
        var reader = resp.body.getReader();
        var decoder = new TextDecoder();
        var buffered = '';
        while (true) {
            var chunk = await reader.read();
            if (chunk.done || controller.signal.aborted) break;
            buffered += decoder.decode(chunk.value, { stream: true });
            var newline;
            while ((newline = buffered.indexOf('\n')) >= 0) {
                var line = buffered.slice(0, newline).trim();
                buffered = buffered.slice(newline + 1);
                if (line && !controller.signal.aborted) bowireControlWatchEvent(JSON.parse(line));
            }
        }
    } catch (e) {
        if (!controller.signal.aborted) bowireControlWatchFailed(e && e.message ? e.message : String(e));
    }
}

/**
 * Open the watch for the feeds on screen, unless the one running already serves them.
 * Every feed goes over this one stream: a browser keeps only six connections to a host.
 */
function bowireControlStartFeeds() {
    var s = bowireControl;
    var key = bowireControlFeedsKey();
    if (key === s.feedsKey) return;
    bowireControlStopFeeds();
    s.feedsKey = key;
    // #1217: a watch opened again for other bound services keeps what the instruments read.
    var readingsKey = bowireControlReadingsKey();
    if (s.readingsKey !== readingsKey) {
        s.readings = {};
        s.derived = {};
        s.sampleAt = {};
        s.placeheld = {};
    }
    s.readingsKey = readingsKey;
    var feeds = s.feeds.filter(function (f) { return f.service && f.method; });
    // #1215: the watch also reports whether the target is there, so it runs for the bound services alone.
    // What is known about the target holds until the target or its services change.
    var services = bowireControlReachServices();
    var reachKey = s.serverUrl + '|' + services.join(',');
    if (s.reachKey !== undefined && s.reachKey !== reachKey) s.reach = null;
    s.reachKey = reachKey;
    if (!feeds.length && !services.length) return;
    var controller = new AbortController();
    s.watch = controller;
    bowireControlReadWatch({
        serverUrl: s.serverUrl,
        protocol: s.protocol || bowireControlProtocolOf(s.serverUrl),
        feeds: feeds,
        services: services,
        // #1211: who else on this host is in control of the target; the watch then runs until the panel leaves.
        operators: true,
    }, controller);
}

/** The values an element shows: an extension's instrument those its kind names, a display one without a name. */
function bowireControlValuesOf(element) {
    if (!element || !bowireControlIsInstrument(element.kind)) return [''];
    var def = bowireControlExtensionKind(element.kind);
    return def && def.values && def.values.length ? def.values.slice() : [''];
}

/** A new feed into the first element that shows one, filling its first value. */
function bowireControlAddFeed() {
    var s = bowireControl;
    var display = s.elements.find(function (e) { return bowireControlShowsFeeds(e.kind); });
    if (!display) return null;
    var id = bowireControlFreeId('feed', function (c) { return s.feeds.some(function (f) { return f.id === c; }); });
    s.feeds.push({ id: id, element: display.id, service: '', method: '', request: '{}', match: '', valuePath: '', min: 0, max: 100, unit: '',
        value: bowireControlValuesOf(display)[0], derive: '', longitudePath: '', timePath: '' });
    s.gen++;
    return id;
}

function bowireControlRemoveFeed(id) {
    var s = bowireControl;
    s.feeds = s.feeds.filter(function (f) { return f.id !== id; });
    s.gen++;
}

/** The feeds table: which stream feeds which instrument, and where in its messages the value is. */
function bowireControlRenderFeeds() {
    var s = bowireControl;
    var displays = s.elements.filter(function (e) { return bowireControlShowsFeeds(e.kind); })
        .map(function (e) { return { value: e.id, label: e.label && e.label !== e.id ? e.id + ' (' + e.label + ')' : e.id }; });
    if (!displays.length && !s.feeds.length) return null;
    var derivations = ['', 'rate', 'ground_speed', 'course'].map(function (d) {
        return { value: d, label: t('control.derive.' + (d ? bowireControlCamel(d) : 'none')) };
    });
    var head = el('tr', {}, ['feed', 'element', 'value', 'service', 'method', 'request', 'match', 'valuePath', 'derive', 'longitudePath',
        'timePath', 'min', 'max', 'unit', 'reading', 'remove']
        .map(function (k) { return el('th', {}, k === 'remove' ? '' : t('control.col.' + k)); }));
    var rows = s.feeds.map(function (f, i) {
        var reading = s.readings[f.element] || {};
        var target = s.elements.find(function (e) { return e.id === f.element; });
        var values = bowireControlValuesOf(target);
        var position = f.derive === 'ground_speed' || f.derive === 'course';
        return el('tr', {}, [
            bowireControlFieldCell(f, i, 'id', 'text', 'f'),
            el('td', {}, bowireControlSelect(bowireControlFieldId('f', i, 'element'), f.id + ' element', f.element, displays,
                function (v) {
                    f.element = v;
                    f.value = bowireControlValuesOf(s.elements.find(function (e) { return e.id === v; }))[0];
                })),
            el('td', {}, values.length > 1 || values[0]
                ? bowireControlSelect(bowireControlFieldId('f', i, 'value'), f.id + ' value', f.value || '',
                    values.map(function (v) { return { value: v, label: v }; }), function (v) { f.value = v; })
                : null),
            bowireControlSuggestCell(f, i, 'service', bowireControlServiceChoices(), function (v) { f.service = v; }, 'f'),
            bowireControlSuggestCell(f, i, 'method', bowireControlStreamChoices(f.service),
                function (v) { bowireControlPickFeedMethod(f, f.service, v); }, 'f'),
            bowireControlFieldCell(f, i, 'request', 'text', 'f'),
            bowireControlFieldCell(f, i, 'match', 'text', 'f'),
            bowireControlSuggestCell(f, i, 'valuePath', bowireControlFeedPaths(f).map(function (c) { return c.path; }),
                function (v) { f.valuePath = v; }, 'f'),
            el('td', {}, bowireControlSelect(bowireControlFieldId('f', i, 'derive'), f.id + ' derive', f.derive || '', derivations,
                function (v) {
                    f.derive = v;
                    if (v !== 'ground_speed' && v !== 'course') f.longitudePath = '';
                })),
            position
                ? bowireControlSuggestCell(f, i, 'longitudePath', bowireControlFeedPaths(f).map(function (c) { return c.path; }),
                    function (v) { f.longitudePath = v; }, 'f')
                : el('td', {}),
            // #1200 — where the message says when it was taken; empty: when the host received it.
            bowireControlSuggestCell(f, i, 'timePath', bowireControlFeedPaths(f).map(function (c) { return c.path; }),
                function (v) { f.timePath = v; }, 'f'),
            bowireControlFieldCell(f, i, 'min', 'number', 'f'),
            bowireControlFieldCell(f, i, 'max', 'number', 'f'),
            bowireControlFieldCell(f, i, 'unit', 'text', 'f'),
            el('td', { className: 'bowire-control-refusal' }, reading.error || (reading.missing ? t('control.feedMissing') : '')),
            bowireControlRemoveCell(bowireControlFieldId('f', i, 'remove'), t('control.remove') + ' ' + f.id,
                function () { bowireControlRemoveFeed(f.id); }),
        ]);
    });
    return el('section', { className: 'bowire-control-section' }, [
        el('h3', { className: 'bowire-control-heading' }, t('control.feeds')),
        s.feeds.length
            ? el('div', { className: 'bowire-control-table-wrap' }, el('table', { className: 'bowire-control-bindings' }, [head].concat(rows)))
            : el('div', { className: 'bowire-control-hint' }, t('control.noFeeds')),
        el('div', { className: 'bowire-control-add' }, el('button', {
            id: 'bowire-control-add-feed', type: 'button', className: 'bowire-settings-action-btn',
            onClick: function () { bowireControlAddFeed(); render(); },
        }, t('control.addFeed'))),
    ]);
}

/** Leaving the rail: the instruments stop, and control is released, its sticks out of sight. */
function bowireControlLeaveRail() {
    var s = bowireControl;
    bowireControlStopFeeds();
    if (s.operation) s.operation.close();
    s.operation = null;
    s.inControl = false;
    s.opening = false;
    s.held = {};
    if (typeof bowireControlWake === 'function') bowireControlWake(false);
}

if (typeof window !== 'undefined') {
    window.__bowireRailLeave = window.__bowireRailLeave || {};
    window.__bowireRailLeave.control = bowireControlLeaveRail;
}
