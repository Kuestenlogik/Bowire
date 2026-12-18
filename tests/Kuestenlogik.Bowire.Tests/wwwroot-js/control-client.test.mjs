// #1185 — the operation client: one WebSocket to /api/v1/control/operate, a
// heartbeat at the server's heartbeat_ms, input through the rate limit,
// release and close, and a page sent to the background closes the operation.
// WebSocket, timers, clock and document are fakes handed in as host names.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const load = compileFragment(
    '../../../src/Kuestenlogik.Bowire.Control/wwwroot/js/control-client.js',
    ['config', 'WebSocket', 'location', 'setInterval', 'clearInterval', 'setTimeout', 'clearTimeout', 'document', 'Date'],
    `
    function bowireControlLimiter(intervalMs, now) {
        var last = null, pending = null, at = -Infinity;
        return {
            // Like the real one: an unchanged value is not sent again.
            offer: function (v) { if (pending === null && v === last) return null; if (now() - at >= intervalMs) { at = now(); last = v; pending = null; return v; } pending = v; return null; },
            flush: function () { if (pending === null) return null; var v = pending; pending = null; at = now(); last = v; return v; },
            reset: function () { last = null; pending = null; at = -Infinity; },
        };
    }
    return { open: bowireOpenOperate };
`);

function rig() {
    const sockets = [];
    class FakeWebSocket {
        constructor(url) { this.url = url; this.sent = []; this.readyState = 0; sockets.push(this); }
        send(text) { this.sent.push(JSON.parse(text)); }
        close(code) { this.closedWith = code; }
        serverOpen() { this.readyState = 1; this.onopen && this.onopen(); }
        serverSays(obj) { this.onmessage && this.onmessage({ data: JSON.stringify(obj) }); }
        serverCloses(code, reason) { this.onclose && this.onclose({ code, reason: reason || '' }); }
    }
    const intervals = [];
    const timeouts = [];
    const listeners = {};
    let now = 0;
    const doc = {
        visibilityState: 'visible',
        addEventListener(name, fn) { (listeners[name] ||= []).push(fn); },
        removeEventListener(name, fn) { listeners[name] = (listeners[name] || []).filter(f => f !== fn); },
    };
    const api = load({
        config: { prefix: '/bowire' },
        WebSocket: FakeWebSocket,
        location: { protocol: 'http:', host: 'localhost:5180' },
        setInterval: (fn, ms) => { intervals.push({ fn, ms, live: true }); return intervals.length - 1; },
        clearInterval: (id) => { if (intervals[id]) intervals[id].live = false; },
        setTimeout: (fn, ms) => { timeouts.push({ fn, ms, live: true }); return timeouts.length - 1; },
        clearTimeout: (id) => { if (timeouts[id]) timeouts[id].live = false; },
        document: doc,
        Date: { now: () => now },
    });
    return {
        api, sockets, intervals, timeouts, doc,
        advance(ms) { now += ms; },
        hide() { doc.visibilityState = 'hidden'; (listeners.visibilitychange || []).forEach(f => f()); },
        listenerCount: () => (listeners.visibilitychange || []).length,
    };
}

const bindings = [{ id: 'lift', input: 'axis.1', service: 'HidJoystick', method: 'ReportAxis',
    template: '{"Axis":{"KeyAxisIndex":3,"Value":0}}', valuePath: 'Axis.Value', min: -1, max: 1, neutral: 0, deadMan: true }];

function opened(r, handlers) {
    const operation = r.api.open('http://twin', bindings, handlers || {}, { protocol: 'onboardapi' });
    const socket = r.sockets[0];
    socket.serverOpen();
    socket.serverSays({ opened: { deadManMs: 250, heartbeatMs: 80, sendIntervalMs: 50 } });
    return { operation, socket };
}

test('the first message opens the operation with the bindings, on the operation route', () => {
    const r = rig();
    const { socket } = opened(r);
    assert.equal(socket.url, 'ws://localhost:5180/bowire/api/v1/control/operate');
    assert.deepEqual(socket.sent[0], { open: { serverUrl: 'http://twin', bindings, protocol: 'onboardapi' } });
});

// #1211: the audit names the cockpit an operation flies.
test('the open names the cockpit when the panel gives one', () => {
    const r = rig();
    r.api.open('http://twin', bindings, {}, { protocol: 'onboardapi', cockpit: 'Drone, gimbal and zoom' });
    r.sockets[0].serverOpen();
    assert.equal(r.sockets[0].sent[0].open.cockpit, 'Drone, gimbal and zoom');
});

// #1211: an administrator's take over, and who took a session over.
test('take can ask to take over, and a neutral names who took over', () => {
    const r = rig();
    const seen = [];
    const { operation, socket } = opened(r, { onNeutralised: (cause, by) => seen.push([cause, by]) });
    operation.take({ takeOver: true });
    socket.serverSays({ neutralised: { cause: 'taken_over', by: 'Alice' } });
    assert.deepEqual(socket.sent.find(m => m.take), { take: { takeOver: true } });
    assert.deepEqual(seen, [['taken_over', 'Alice']]);
});

test('a refusal says whether another session holds the target (#1211)', () => {
    const r = rig();
    const seen = [];
    const { socket } = opened(r, { onTakeRefused: (m) => seen.push(m) });
    socket.serverSays({ takeRefused: { reason: 'held', held: true } });
    socket.serverSays({ takeRefused: { reason: 'gone' } });
    assert.deepEqual(seen, [{ reason: 'held', held: true }, { reason: 'gone', held: false }]);
});

test('heartbeats run at the heartbeat the server named', () => {
    const r = rig();
    const { socket } = opened(r);
    const beat = r.intervals.find(i => i.live);
    assert.equal(beat.ms, 80);
    beat.fn();
    beat.fn();
    assert.deepEqual(socket.sent.filter(m => m.heartbeat), [{ heartbeat: {} }, { heartbeat: {} }]);
});

test('input goes through the rate limit; the held-back value leaves on the timer', () => {
    const r = rig();
    const { operation, socket } = opened(r);
    operation.take();
    operation.input('lift', 0.2);
    r.advance(10);
    operation.input('lift', 0.4);
    assert.deepEqual(socket.sent.filter(m => m.input).map(m => m.input.value), [0.2]);
    const timer = r.timeouts.find(t => t.live);
    assert.equal(timer.ms, 50);
    r.advance(50);
    timer.fn();
    assert.deepEqual(socket.sent.filter(m => m.input).map(m => m.input.value), [0.2, 0.4]);
});

test('release sends release and forgets the held-back value', () => {
    const r = rig();
    const { operation, socket } = opened(r);
    operation.take();
    operation.input('lift', 0.2);
    operation.input('lift', 0.4);
    operation.release();
    r.timeouts.filter(t => t.live).forEach(t => t.fn());
    assert.deepEqual(socket.sent.filter(m => m.input).map(m => m.input.value), [0.2]);
    assert.ok(socket.sent.some(m => m.release));
    assert.ok(socket.sent.some(m => m.take));
});

test('a page sent to the background closes the operation', () => {
    const r = rig();
    const { socket } = opened(r);
    r.hide();
    assert.ok(socket.sent.some(m => m.close));
    assert.equal(r.intervals.filter(i => i.live).length, 0);
    assert.equal(r.listenerCount(), 0);
});

test('a socket that drops before done reports the operation lost', () => {
    const r = rig();
    let lost = 0;
    const { socket } = opened(r, { onLost: () => { lost++; } });
    socket.serverCloses(1006);
    assert.equal(lost, 1);
    assert.equal(r.intervals.filter(i => i.live).length, 0);
});

test('a failure status ends the operation with that error, not as lost', () => {
    const r = rig();
    let error = null;
    let lost = 0;
    const operation = r.api.open('http://twin', bindings, { onError: (e) => { error = e; }, onLost: () => { lost++; } });
    const socket = r.sockets[0];
    socket.serverOpen();
    socket.serverSays({ code: 9, message: 'Another control panel is driving this target.',
        details: [{ '@type': 'type.googleapis.com/google.rpc.ErrorInfo', reason: 'CONTROL_TARGET_BUSY', domain: 'bowire.dev' }] });
    socket.serverCloses(4009, 'busy');
    assert.equal(error.reason, 'CONTROL_TARGET_BUSY');
    assert.equal(lost, 0);
    void operation;
});

test('server messages reach their handlers', () => {
    const r = rig();
    const seen = [];
    const { socket } = opened(r, {
        onSent: (s) => seen.push(['sent', s.bindingId, s.sequence]),
        onRejected: (x) => seen.push(['rejected', x.bindingId, x.code]),
        onNeutralised: (cause) => seen.push(['neutralised', cause]),
        onDone: () => seen.push(['done']),
    });
    socket.serverSays({ sent: { bindingId: 'lift', sequence: '4' } });
    socket.serverSays({ rejected: { bindingId: 'lift', code: 'REFUSED', message: 'off' } });
    socket.serverSays({ neutralised: { cause: 'dead_man' } });
    socket.serverSays({ done: {} });
    socket.serverCloses(1000);
    assert.deepEqual(seen, [['sent', 'lift', 4], ['rejected', 'lift', 'REFUSED'], ['neutralised', 'dead_man'], ['done']]);
});

test('release sends what a binding without dead man still held back, and drops it for the dead-man ones', () => {
    const r = rig();
    const both = bindings.concat([{ id: 'thr', input: 'throttle', service: 'HidJoystick', method: 'ReportAxis',
        template: '{"Axis":{"KeyAxisIndex":4,"Value":0}}', valuePath: 'Axis.Value', min: 0, max: 1, neutral: 0, deadMan: false }]);
    const operation = r.api.open('http://twin', both, {}, {});
    const socket = r.sockets[0];
    socket.serverOpen();
    socket.serverSays({ opened: { deadManMs: 250, heartbeatMs: 80, sendIntervalMs: 50 } });
    operation.input('lift', 0.2);
    operation.input('lift', 0.4);
    operation.input('thr', 0.5);
    operation.input('thr', 0.7);
    operation.release();
    const sent = socket.sent.filter(m => m.input || m.release).map(m => m.release ? 'release' : m.input.bindingId + '=' + m.input.value);
    assert.deepEqual(sent, ['lift=0.2', 'thr=0.5', 'thr=0.7', 'release']);
});

test('after a neutral the same value is sent again: the target no longer holds it', () => {
    const r = rig();
    const { operation, socket } = opened(r);
    operation.input('lift', 0.5);
    socket.serverSays({ neutralised: { cause: 'dead_man' } });
    r.advance(100);
    operation.take();
    operation.input('lift', 0.5);
    assert.deepEqual(socket.sent.filter(m => m.input).map(m => m.input.value), [0.5, 0.5]);
});


// #1207 — a route: fly, pause, resume and abort are operation messages; its progress reaches onRoute.
test('a route is flown, held, continued and stopped over the operation, and its progress reaches onRoute', () => {
    const r = rig();
    const routes = [];
    const { operation, socket } = opened(r, { onRoute: (route) => routes.push([route.element, route.state, route.active]) });
    const fly = { element: 'map', waypoints: [{ latitude: 47.05, longitude: 8.31 }] };

    operation.fly(fly);
    operation.pause();
    operation.resume();
    operation.abort();
    socket.serverSays({ route: { element: 'map', state: 'flying', active: 1 } });

    assert.deepEqual(socket.sent.filter(m => m.fly || m.pause || m.resume || m.abort),
        [{ fly }, { pause: {} }, { resume: {} }, { abort: {} }]);
    assert.deepEqual(routes, [['map', 'flying', 1]]);
});

// #1215 — take is answered: taken, or refused with why; the target's reachability arrives as it changes.
test('the answer to take and the reachability reach their handlers', () => {
    const r = rig();
    const seen = [];
    const { socket } = opened(r, {
        onTaken: () => seen.push(['taken']),
        onTakeRefused: (m) => seen.push(['refused', m.reason]),
        onReachability: (m) => seen.push(['reach', m.target, m.services[0].service]),
    });

    socket.serverSays({ reachability: { target: 'unreachable', reason: 'twin gone', services: [{ service: 'HidJoystick', state: 'unreachable' }] } });
    socket.serverSays({ takeRefused: { reason: 'twin gone' } });
    socket.serverSays({ taken: {} });

    assert.deepEqual(seen, [['reach', 'unreachable', 'HidJoystick'], ['refused', 'twin gone'], ['taken']]);
});
