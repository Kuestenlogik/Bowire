// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1207 — flying an element's route. The server flies it in the drive
// session (bowire.control.v1 DriveFly): the panel sends the element's
// waypoints, its guidance and the feeds that say where the vehicle is, and
// keeps the progress the drive reports per element. While designing, the
// route tab sets an element's guidance. #1208 — an element with a mission
// is flown by the target itself: the drive hands the route over instead.

// The guidance's stick inputs and its numbers, in the order the tab shows them.
var BOWIRE_CONTROL_GUIDE_AXES = ['forward', 'lateral', 'yaw', 'vertical'];
var BOWIRE_CONTROL_GUIDE_NUMBERS = ['fullSpeedMps', 'fullYawDegPerS', 'fullClimbMps', 'speedLimitMps',
    'arrivalToleranceM', 'slowdownM', 'yawFullAtDeg'];

function bowireControlRouteElement(id) {
    return (bowireControl.elements || []).find(function (e) { return e.id === id; }) || null;
}

function bowireControlSameCall(a, b) {
    return a.service === b.service && a.method === b.method && (a.request || '{}') === (b.request || '{}');
}

/**
 * Where the vehicle is, as the element's feeds read it: its own latitude and
 * longitude; the altitude its own, else the panel's altitude feed on the same
 * call (an altimeter beside the map).
 */
function bowireControlRouteFeeds(element) {
    var feeds = bowireControl.feeds || [];
    function own(value) {
        return feeds.find(function (f) { return f.element === element.id && f.value === value && !f.derive; }) || null;
    }
    var latitude = own('latitude');
    var longitude = own('longitude');
    var altitude = own('altitude');
    if (!altitude && latitude) {
        altitude = feeds.find(function (f) { return f.value === 'altitude' && !f.derive && bowireControlSameCall(f, latitude); }) || null;
    }
    return { latitude: latitude, longitude: longitude, altitude: altitude };
}

/** Why the element's route cannot be flown now; '' when it can. */
function bowireControlRouteProblem(element) {
    if (!element || !(element.waypoints || []).length) return t('control.route.noWaypoints');
    if (!element.mission) {
        if (!element.guidance) return t('control.route.noGuidance');
        var feeds = bowireControlRouteFeeds(element);
        if (!feeds.latitude || !feeds.longitude) return t('control.route.noPosition');
    }
    if (!bowireControl.inControl || !bowireControl.drive) return t('control.route.takeFirst');
    return '';
}

/** Fly the element's route on the drive in control. */
function bowireControlFly(id) {
    var s = bowireControl;
    var element = bowireControlRouteElement(id);
    if (bowireControlRouteProblem(element)) return;
    var fly = {
        element: id,
        waypoints: element.waypoints.map(function (w) {
            var point = { latitude: w.latitude, longitude: w.longitude };
            if (typeof w.altitude === 'number') point.altitude = w.altitude;
            return point;
        }),
    };
    if (element.mission) {
        fly.mission = element.mission;
    } else {
        var feeds = bowireControlRouteFeeds(element);
        fly.guidance = element.guidance;
        fly.latitude = feeds.latitude;
        fly.longitude = feeds.longitude;
        if (feeds.altitude) fly.altitude = feeds.altitude;
    }
    s.drive.fly(fly);
}

/** Pause, resume or abort the route the drive flies. */
function bowireControlRouteCommand(command) {
    var drive = bowireControl.drive;
    if (drive && typeof drive[command] === 'function') drive[command]();
}

/** #1209 — the state bar's line on a route being flown, or '' when none is. */
function bowireControlRouteSummary() {
    var routes = bowireControl.routes || {};
    var id = Object.keys(routes).find(function (k) {
        return routes[k] && (routes[k].state === 'flying' || routes[k].state === 'paused' || routes[k].state === 'autonomous');
    });
    return id ? bowireControlRouteText(routes[id]) : '';
}

/** #1210 — the element whose mission the target flies on its own, or null. */
function bowireControlAutonomous() {
    var routes = bowireControl.routes || {};
    return (bowireControl.elements || []).find(function (e) { return e.mission && routes[e.id] && routes[e.id].state === 'autonomous'; }) || null;
}

/** #1210 — stop a mission the target flies on its own: its abort, sent without a drive. */
async function bowireControlAbortMission(elementId) {
    var s = bowireControl;
    var element = (s.elements || []).find(function (e) { return e.id === elementId; });
    if (!element || !element.mission) return;
    try {
        await bowireControlFetch(':abortMission', { // i18n-exempt: an API path
            method: 'POST', headers: { 'Content-Type': 'application/json' }, // i18n-exempt: HTTP header
            body: JSON.stringify({ serverUrl: s.serverUrl || '', protocol: s.protocol || '', mission: element.mission }),
        });
        s.routes[elementId] = { state: 'stopped', active: 0, distanceM: 0, reason: 'abort' };
        s.error = '';
    } catch (e) {
        s.error = e && e.message ? e.message : String(e);
    }
    render();
}

/** What the drive last said of an element's route. */
function bowireControlRouteReported(route) {
    var s = bowireControl;
    if (!s.routes) s.routes = {};
    s.routes[route.element] = {
        state: route.state || '', active: Number(route.active) || 0, distanceM: Number(route.distanceM) || 0, reason: route.reason || '',
    };
}

/** The drive ended: a route it was flying is not flown any more. */
function bowireControlRoutesEnded() {
    var routes = bowireControl.routes || {};
    Object.keys(routes).forEach(function (id) {
        if (routes[id].state === 'flying' || routes[id].state === 'paused') {
            // #1210: a device that flies its mission on without the ground link keeps it.
            var element = (bowireControl.elements || []).find(function (e) { return e.id === id; });
            var onItsOwn = !!(element && element.mission && element.mission.continuesWithoutDrive);
            routes[id] = { state: onItsOwn ? 'autonomous' : 'stopped', active: routes[id].active, distanceM: 0, reason: 'close' };
        }
    });
}

/** An instrument's view of its route: the reported progress and how it reads, why it cannot be flown, and the commands. */
function bowireControlRouteContext(element) {
    var reported = (bowireControl.routes || {})[element.id] || {};
    var route = { state: reported.state || '', active: reported.active || 0, distanceM: reported.distanceM || 0, reason: reported.reason || '' };
    return {
        state: route.state, active: route.active, distanceM: route.distanceM, reason: route.reason,
        text: bowireControlRouteText(route),
        problem: bowireControlRouteProblem(element),
        // #1208: the target flies it; a mission is not held.
        mission: !!element.mission,
        fly: function () { bowireControlFly(element.id); },
        pause: function () { bowireControlRouteCommand('pause'); },
        resume: function () { bowireControlRouteCommand('resume'); },
        abort: function () {
            if (route.state === 'autonomous') bowireControlAbortMission(element.id);
            else bowireControlRouteCommand('abort');
        },
    };
}

/** What a route's state reads as: 'Flying to 2 · 35 m', 'Stopped: aborted'. */
function bowireControlRouteText(route) {
    var reason = route.reason === 'abort' ? t('control.route.reason.abort')
        : route.reason === 'taken_over' ? t('control.route.reason.takenOver')
        : route.reason;
    switch (route.state) {
        case 'flying': return t('control.route.flying', { n: route.active + 1, m: Math.round(route.distanceM) });
        case 'paused': return t('control.route.paused', { n: route.active + 1 });
        case 'done': return t('control.route.done');
        case 'stopped': return t('control.route.stopped', { reason: reason });
        case 'lost': return t('control.route.lost', { reason: reason });
        case 'refused': return t('control.route.refused', { reason: reason });
        case 'autonomous': return t('control.route.autonomous');
        default: return '';
    }
}

// ---- Designing: the route tab ----

function bowireControlGuideChanged(ev, apply) {
    var element = bowireControlRouteElement(ev.currentTarget.getAttribute('data-element'));
    if (!element || !element.guidance) return;
    apply(element.guidance, ev.currentTarget.getAttribute('data-field'));
    render();
}

function bowireControlRenderGuidance() {
    var routed = (bowireControl.elements || []).filter(function (e) { return (e.waypoints || []).length || e.guidance || e.mission; });
    if (!routed.length) return el('div', { className: 'bowire-control-hint' }, t('control.route.none'));
    var inputs = typeof bowireControlInputChoices === 'function' ? bowireControlInputChoices() : [];
    return el('div', { className: 'bowire-control-guides' }, routed.map(function (element) {
        if (element.mission) {
            return el('fieldset', { className: 'bowire-control-guide' }, [
                el('div', { className: 'bowire-control-guide-mission' }, t('control.route.mission', { name: element.label || element.id })),
            ]);
        }
        var g = element.guidance;
        var enable = el('label', { className: 'bowire-control-guide-enable' }, [el('input', {
            id: 'bowire-control-guide-' + element.id, type: 'checkbox', checked: g ? 'checked' : null, 'data-element': element.id,
            onChange: function (ev) {
                var target = bowireControlRouteElement(ev.currentTarget.getAttribute('data-element'));
                if (!target) return;
                if (ev.target.checked) target.guidance = target.guidance || {};
                else delete target.guidance;
                render();
            },
        }), t('control.route.guide', { name: element.label || element.id })]);
        if (!g) return el('fieldset', { className: 'bowire-control-guide' }, [enable]);
        var axes = BOWIRE_CONTROL_GUIDE_AXES.map(function (axis) {
            var current = (g[axis] && g[axis].input) || '';
            var id = 'bowire-control-guide-' + element.id + '-' + axis;
            return el('div', { className: 'bowire-control-guide-row' }, [
                el('label', { htmlFor: id }, t('control.route.axis.' + axis)),
                el('select', {
                    id: id, className: 'bowire-settings-select', 'data-element': element.id, 'data-field': axis,
                    onChange: function (ev) {
                        var value = ev.target.value;
                        bowireControlGuideChanged(ev, function (guidance, field) {
                            if (!value) delete guidance[field];
                            else guidance[field] = { input: value, invert: !!(guidance[field] && guidance[field].invert) };
                        });
                    },
                }, [el('option', { value: '', selected: current ? null : 'selected' }, t('control.route.axis.none'))].concat(inputs.map(function (input) {
                    return el('option', { value: input, selected: input === current ? 'selected' : null }, input);
                }))),
                el('label', { className: 'bowire-control-guide-invert' }, [el('input', {
                    id: id + '-invert', type: 'checkbox', checked: g[axis] && g[axis].invert ? 'checked' : null,
                    disabled: current ? null : 'disabled', 'data-element': element.id, 'data-field': axis,
                    onChange: function (ev) {
                        var on = !!ev.target.checked;
                        bowireControlGuideChanged(ev, function (guidance, field) {
                            if (guidance[field]) guidance[field].invert = on;
                        });
                    },
                }), t('control.route.invert')]),
            ]);
        });
        var numbers = BOWIRE_CONTROL_GUIDE_NUMBERS.map(function (field) {
            var id = 'bowire-control-guide-' + element.id + '-' + field;
            return el('div', { className: 'bowire-control-guide-row' }, [
                el('label', { htmlFor: id }, t('control.route.number.' + field)),
                el('input', {
                    id: id, type: 'number', min: '0', step: 'any', className: 'bowire-settings-input',
                    value: typeof g[field] === 'number' ? String(g[field]) : '', 'data-element': element.id, 'data-field': field,
                    onChange: function (ev) {
                        var n = Number(ev.target.value);
                        bowireControlGuideChanged(ev, function (guidance, name) {
                            if (ev.target.value === '' || !isFinite(n)) delete guidance[name];
                            else guidance[name] = n;
                        });
                    },
                }),
            ]);
        });
        return el('fieldset', { className: 'bowire-control-guide' }, [enable].concat(axes, numbers));
    }));
}
