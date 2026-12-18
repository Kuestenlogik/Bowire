// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

/*
 * #1215 — whether the target application and its services are there, as the
 * target's plugin reports it: over the watch (at open and at each change), in
 * the operation, and on "Check again". An unreachable target disables Take
 * control; an element whose service has no connection is greyed and sends
 * nothing. Unknown — the plugin cannot tell — blocks nothing.
 */

/** Nobody can say yet. */
function bowireControlReachUnknown() {
    return { target: 'unknown', reason: '', services: {} };
}

/** The services the cockpit binds and feeds from, each once, in order. */
function bowireControlReachServices() {
    var s = bowireControl;
    var names = [];
    s.bindings.concat(s.feeds || []).forEach(function (x) {
        if (x && x.service && names.indexOf(x.service) < 0) names.push(x.service);
    });
    return names;
}

/**
 * Take what the server reports: { target, reason, services: [{ service, state, reason }] }.
 * A report names some services (the operation only the bound ones): the others keep what was known.
 */
function bowireControlReachReported(m) {
    var services = Object.assign({}, bowireControlReach().services);
    ((m && m.services) || []).forEach(function (x) {
        if (x && x.service) services[x.service] = { state: x.state || 'unknown', reason: x.reason || '' };
    });
    bowireControl.reach = { target: (m && m.target) || 'unknown', reason: (m && m.reason) || '', services: services };
}

/** Ask once: the "Check again" of an unreachable target. */
async function bowireControlReachCheck() {
    var s = bowireControl;
    try {
        var resp = await fetch(config.prefix + '/api/v1/control:reachability', {
            method: 'POST', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                serverUrl: s.serverUrl,
                protocol: s.protocol || bowireControlProtocolOf(s.serverUrl),
                services: bowireControlReachServices(),
            }),
        });
        if (resp.ok) bowireControlReachReported(await resp.json());
    } catch (e) {
        // No answer is no news: what was known stays.
    }
    render();
}

function bowireControlReach() {
    return bowireControl.reach || bowireControlReachUnknown();
}

/** False only for a service the plugin says has no connection. */
function bowireControlServiceAvailable(service) {
    var known = bowireControlReach().services[service];
    return !known || known.state !== 'unreachable';
}

/** Why Take control is disabled, or '' when it is not. */
function bowireControlTakeBlocked() {
    var r = bowireControlReach();
    return r.target === 'unreachable' ? (r.reason || t('control.reach.unreachable')) : '';
}

/** The first service an element needs and has no connection to, or ''. */
function bowireControlElementUnavailable(element) {
    var s = bowireControl;
    var needs = bowireControlBindingsOf(element).map(function (b) { return b.service; })
        .concat((s.feeds || []).filter(function (f) { return f.element === element.id; }).map(function (f) { return f.service; }));
    for (var i = 0; i < needs.length; i++) {
        if (needs[i] && !bowireControlServiceAvailable(needs[i])) return needs[i];
    }
    return '';
}

/** #1211: the sessions of this host in control of the target, as Watch reports them. */
function bowireControlOperatorsReported(report) {
    bowireControl.operators = (report && report.operators) || [];
}

/**
 * #1241: the session the user's assistant operates the target through, not in
 * this panel: its route and the values it holds are shown, and taking control
 * takes it over at once. Null when the assistant operates nothing here.
 */
function bowireControlAssistantOperator() {
    var s = bowireControl;
    if (s.inControl) return null;
    return (s.operators || []).find(function (o) { return o.sessionId !== s.sessionId && o.sameUser && o.assistant; }) || null;
}

/** #1241: the values the assistant's session holds, as 'left.y 0.4 · right.x -0.2'. */
function bowireControlAssistantValues(op) {
    return (op.values || []).map(function (v) {
        var value = Number(v.value) || 0;
        return (v.input || v.bindingId) + ' ' + (Math.round(value * 100) / 100);
    }).join(' · ');
}

/**
 * #1211: a line when another session operates the target: the user's own other
 * tab by name, anyone else as another session. The panel leaves out its own.
 * #1241: the user's assistant by name, with the values it holds.
 */
function bowireControlOperatorsLine() {
    var s = bowireControl;
    var others = (s.operators || []).filter(function (o) { return o.sessionId !== s.sessionId; });
    if (!others.length) return null;
    var assistant = bowireControlAssistantOperator();
    if (assistant) {
        var values = bowireControlAssistantValues(assistant);
        return el('span', { className: 'bowire-control-operators bowire-control-operators-assistant', role: 'status' },
            values ? t('control.operators.assistantValues', { values: values }) : t('control.operators.assistant'));
    }
    var you = others.some(function (o) { return o.sameUser; });
    return el('span', { className: 'bowire-control-operators', role: 'status' },
        t(you ? 'control.operators.you' : 'control.operators.other'));
}

/** The bar's connection line: what is known, the warning in control, Check again when it is gone. */
function bowireControlReachLine(stage) {
    var r = bowireControlReach();
    if (r.target === 'unreachable') {
        var text = stage === 'operate' ? t('control.reach.lost') : t('control.reach.unreachable');
        return el('span', { className: 'bowire-control-reach bowire-control-reach-unreachable', title: r.reason || null }, [
            el('span', {}, text),
            stage === 'operate' ? null : el('button', { id: 'bowire-control-reach-check', type: 'button', className: 'bowire-settings-action-btn',
                onClick: bowireControlReachCheck }, t('control.reach.checkAgain')),
        ]);
    }
    return el('span', { className: 'bowire-control-reach bowire-control-reach-' + r.target },
        r.target === 'reachable' ? t('control.reach.connected') : t('control.reach.unknown'));
}

/** The checklist's target line: ✓ connected, ✗ with why, ? unknown. */
function bowireControlReachCheckItem() {
    var r = bowireControlReach();
    if (r.target === 'reachable') return { ok: true, text: t('control.reach.connected') };
    if (r.target === 'unreachable') return { ok: false, text: t('control.check.notConnected', { reason: r.reason || t('control.reach.unreachable') }) };
    return { ok: null, text: t('control.reach.unknown') };
}
