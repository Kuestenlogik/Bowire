// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1185 — the operation client: one WebSocket to bowire.control.v1.Control/Operate.
// The server sends to the target; this side streams input values and a
// heartbeat. Missing heartbeats, a dropped socket or a closed tab end in the
// server's dead man; a page sent to the background closes the operation itself.

/**
 * Open an operation. handlers: onOpened(opened), onSent({bindingId, sequence}),
 * onRejected({bindingId, code, reason, message}), onNeutralised(cause, by),
 * onRoute({element, state, active, distanceM, reason}) (#1207), onTaken(),
 * onTakeRefused({reason, held}), onReachability({target, reason, services}) (#1215), onDone(),
 * onError(BowireCallError), onLost(). opts: { protocol, cockpit }.
 * Returns { input(bindingId, value), take({ takeOver }), release(), fly(route), pause(),
 * resume(), abort(mission), close() }. abort's mission ({element, mission})
 * names a mission the device flies on its own (#1214); without it, abort stops
 * the route the operation flies.
 */
function bowireOpenOperate(serverUrl, bindings, handlers, opts) {
    handlers = handlers || {};
    opts = opts || {};
    var scheme = location.protocol === 'https:' ? 'wss://' : 'ws://';
    var socket = new WebSocket(scheme + location.host + config.prefix + '/api/v1/control/operate');
    var open = { serverUrl: serverUrl, bindings: bindings };
    if (opts.protocol) open.protocol = opts.protocol;
    // #1211: the cockpit flown, for the audit log.
    if (opts.cockpit) open.cockpit = opts.cockpit;
    // #1338: the feeds the bindings' choices come from.
    if (opts.feeds && opts.feeds.length) open.feeds = opts.feeds;
    var queue = [{ open: open }];
    var isOpen = false;
    var ended = false;
    var finished = false;
    var status = null;
    var heartbeat = null;
    var intervalMs = 50;
    var limiters = {};
    var timers = {};

    function post(message) {
        if (ended) return;
        if (isOpen) socket.send(JSON.stringify(message));
        else queue.push(message);
    }

    function stop() {
        if (heartbeat !== null) { clearInterval(heartbeat); heartbeat = null; }
        for (var id in timers) clearTimeout(timers[id]);
        timers = {};
        document.removeEventListener('visibilitychange', onVisibility);
    }

    function onVisibility() {
        if (document.visibilityState === 'hidden') close();
    }

    function close() {
        post({ close: {} });
        stop();
    }

    function limiterFor(bindingId) {
        if (!limiters[bindingId]) limiters[bindingId] = bowireControlLimiter(intervalMs, function () { return Date.now(); });
        return limiters[bindingId];
    }

    function sendInput(bindingId, value) {
        post({ input: { bindingId: bindingId, value: value } });
    }

    // After a neutral the target holds the neutral: every value is new again.
    function forget() {
        for (var id in timers) clearTimeout(timers[id]);
        timers = {};
        for (var key in limiters) limiters[key].reset();
    }

    document.addEventListener('visibilitychange', onVisibility);

    socket.onopen = function () {
        isOpen = true;
        for (var i = 0; i < queue.length; i++) socket.send(JSON.stringify(queue[i]));
        queue = [];
    };

    socket.onmessage = function (event) {
        var obj;
        try { obj = JSON.parse(event.data); } catch (e) { return; }
        if (_invokeIsStatus(obj)) { status = obj; return; }
        if (obj.opened) {
            intervalMs = Number(obj.opened.sendIntervalMs) || intervalMs;
            var beatMs = Number(obj.opened.heartbeatMs) || 0;
            if (beatMs > 0 && heartbeat === null && !ended) {
                heartbeat = setInterval(function () { post({ heartbeat: {} }); }, beatMs);
            }
            if (handlers.onOpened) handlers.onOpened(obj.opened);
        } else if (obj.sent) {
            if (handlers.onSent) handlers.onSent({ bindingId: obj.sent.bindingId, sequence: Number(obj.sent.sequence) || 0 });
        } else if (obj.rejected) {
            var r = obj.rejected;
            if (handlers.onRejected) handlers.onRejected({ bindingId: r.bindingId, code: r.code, reason: r.reason || r.code, message: r.message || '' });
        } else if (obj.neutralised) {
            forget();
            if (handlers.onNeutralised) handlers.onNeutralised(obj.neutralised.cause, obj.neutralised.by || '');
        } else if (obj.route) {
            if (handlers.onRoute) handlers.onRoute(obj.route);
        } else if (obj.taken) {
            if (handlers.onTaken) handlers.onTaken();
        } else if (obj.takeRefused) {
            if (handlers.onTakeRefused) handlers.onTakeRefused({ reason: obj.takeRefused.reason || '', held: !!obj.takeRefused.held });
        } else if (obj.reachability) {
            if (handlers.onReachability) handlers.onReachability(obj.reachability);
        } else if (obj.done) {
            finished = true;
            if (handlers.onDone) handlers.onDone();
        }
    };

    socket.onclose = function (event) {
        isOpen = false;
        ended = true;
        stop();
        if (event.code >= 4000) {
            if (handlers.onError) handlers.onError(status
                ? _invokeErrorFromStatus(status, null)
                : new BowireCallError(event.code - 4000, event.reason || '', null, {}, null));
        } else if (!finished) {
            if (handlers.onLost) handlers.onLost();
        }
    };

    return {
        input: function (bindingId, value) {
            var limiter = limiterFor(bindingId);
            var now = limiter.offer(value);
            if (now !== null) { sendInput(bindingId, now); return; }
            if (timers[bindingId] === undefined) {
                timers[bindingId] = setTimeout(function () {
                    delete timers[bindingId];
                    var held = limiter.flush();
                    if (held !== null) sendInput(bindingId, held);
                }, intervalMs);
            }
        },
        // #1211: { takeOver: true } takes the target from the sessions holding it (administrators only).
        take: function (o) { post({ take: o && o.takeOver ? { takeOver: true } : {} }); },
        // A release neutralises the dead-man bindings only: what another binding
        // still holds back is sent first, or the target would never get it.
        release: function () {
            for (var id in timers) clearTimeout(timers[id]);
            timers = {};
            (bindings || []).forEach(function (b) {
                var limiter = limiters[b.id];
                if (!limiter || b.deadMan) return;
                var held = limiter.flush();
                if (held !== null) sendInput(b.id, held);
            });
            for (var key in limiters) limiters[key].reset();
            post({ release: {} });
        },
        // #1207: fly an element's route (a OperateFly), and hold, go on or stop it.
        fly: function (route) { post({ fly: route }); },
        pause: function () { post({ pause: {} }); },
        resume: function () { post({ resume: {} }); },
        abort: function (mission) { post({ abort: mission || {} }); },
        close: close,
    };
}
