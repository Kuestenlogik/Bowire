// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1240 — what the control rail tells the assistant: the cockpit on screen, its
// target, who is in control, where the vehicle is and how its route goes, and how
// the bowire_control_* tools reach the same cockpit. Without it a small model asks
// where Bowire is, or opens the workspace's default cockpit instead of this one.
// i18n-exempt-file: every string here is part of the prompt sent to the model, not a surface

/** A reading as the prompt shows it: numbers to six decimals, text as it is. */
function bowireControlAssistantValue(value) {
    if (typeof value === 'number' && isFinite(value)) return String(Math.round(value * 1e6) / 1e6);
    return String(value);
}

/** The latest readings, one line per instrument that has one. */
function bowireControlAssistantReadings() {
    var s = bowireControl;
    var lines = [];
    (s.elements || []).forEach(function (element) {
        var r = s.readings && s.readings[element.id];
        if (!r) return;
        var parts = [];
        if (r.values) {
            Object.keys(r.values).forEach(function (key) {
                if (r.values[key] !== undefined && r.values[key] !== null) parts.push(key + ' ' + bowireControlAssistantValue(r.values[key]));
            });
        } else if (r.value !== undefined && r.value !== null) {
            parts.push(bowireControlAssistantValue(r.value));
        }
        if (parts.length) lines.push('  - ' + element.id + ': ' + parts.join(', '));
    });
    return lines;
}

/** The routes the rail knows of, one line each. */
function bowireControlAssistantRoutes() {
    var routes = bowireControl.routes || {};
    return Object.keys(routes).filter(function (id) { return routes[id].state; }).map(function (id) {
        var r = routes[id];
        var line = '  - ' + id + ': ' + r.state;
        if (r.state === 'flying' || r.state === 'paused') line += ', waypoint ' + (r.active + 1) + ', ' + Math.round(r.distanceM) + ' m to go';
        if (r.reason) line += ' (' + r.reason + ')';
        return line;
    });
}

/** The control rail's section of the assistant's workbench context, or null when no cockpit is on screen. */
function bowireControlAssistantContext() {
    var s = bowireControl;
    if (!s.source || s.source === '__empty') return null;
    var url = s.serverUrl || (typeof serverUrls !== 'undefined' && serverUrls && serverUrls[0]) || '';
    var cockpit = s.source.indexOf('cockpit:') === 0 ? s.source.slice('cockpit:'.length) : '';
    var which = cockpit ? 'cockpit "' + cockpit + '"' : 'preset "' + s.source + '"';
    var lines = [];
    lines.push('The control rail of this Bowire is open on the ' + which + ', operating the target ' + (url || '(no target set)') + '.');

    var stage = bowireControlStage();
    lines.push(stage === 'operate'
        ? 'This tab is in control of the target: the user operates it by hand.'
        : 'This tab is not in control; the user is ' + (stage === 'watch' ? 'watching the instruments.' : 'preparing the cockpit.'));
    var others = (s.operators || []).filter(function (o) { return o.sessionId !== s.sessionId; });
    if (others.length) {
        // #1241: the user sees the assistant's session as the assistant's and can take it over at any moment.
        lines.push(others.some(function (o) { return o.sameUser && o.assistant; })
            ? 'Your own session (opened with bowire_control_open) is in control; the panel shows its route and values. The user can take it over at any moment with Take control: your session then loses control, and its next call says the user took over.'
            : others.some(function (o) { return o.sameUser; })
                ? 'Another session of this user is in control, in another tab or from the CLI or MCP.'
                : 'Another operator is in control of the target.');
    }
    var reach = typeof bowireControlReach === 'function' ? bowireControlReach() : null;
    if (reach && reach.target === 'unreachable') lines.push('The target is not reachable' + (reach.reason ? ': ' + reach.reason : '') + '.');

    var readings = bowireControlAssistantReadings();
    if (readings.length) {
        lines.push('Latest readings of the instruments:');
        readings.forEach(function (line) { lines.push(line); });
    }
    var routes = bowireControlAssistantRoutes();
    if (routes.length) {
        lines.push('Routes:');
        routes.forEach(function (line) { lines.push(line); });
    }

    lines.push('');
    lines.push('You run inside this Bowire, next to this control rail: never ask the user to open Bowire, a cockpit or a URL.');
    lines.push('To operate the target, call the bowire_control_* tools with url "' + url + '" and '
        + (cockpit ? 'cockpit "' + cockpit + '"' : 'preset "' + s.source + '"') + ': check, then open a session, take control, then set or fly; read state to see the result; close the session when done.');
    lines.push('Your session is your own: while this tab is in control, taking control is refused, so ask the user to release control first. The user can take control back at any time.');
    lines.push('To fly to a coordinate, call bowire_control_fly with the waypoints. If it answers that the cockpit cannot fly a route, tell the user so instead of moving the sticks by guesswork.');
    return { title: 'Control rail', lines: lines };
}

if (typeof bowireRegisterAssistantContext === 'function') bowireRegisterAssistantContext(bowireControlAssistantContext);
