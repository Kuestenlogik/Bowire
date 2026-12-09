// #995 — streaming and channel calls of the classic freeform form.
//
// The form offered a method type for every protocol but always called
// unary invoke, so a server-streaming or duplex call typed in by hand ran
// as unary. These pin the call mode per method type, the calls the form
// makes, and the lifecycle of a stream (InvokeStream over fetch) and a
// channel (the Channel rpc's WebSocket form) against fakes.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const appended = `
    var config = { prefix: '/bowire' };
    var _renders = 0;
    function render() { _renders++; }
    var _toasts = [];
    function toast(msg, kind) { _toasts.push([msg, kind]); }
    var fetch = opts.fetch;
    var WebSocket = opts.WebSocket;
    var location = { protocol: 'http:', host: 'localhost:5180' };
    function el(tag, props) {
        var node = { tag: tag, props: props || {}, children: [] };
        node.appendChild = function (c) { node.children.push(c); };
        return node;
    }
    function highlightJsonInteractive(s) { return String(s); }
    return {
        freeformCall: freeformCall,
        freeformCallMode: freeformCallMode,
        buildFreeformCall: buildFreeformCall,
        startFreeformStream: startFreeformStream,
        openFreeformChannel: openFreeformChannel,
        sendFreeformChannel: sendFreeformChannel,
        stopFreeformCall: stopFreeformCall,
        freeformCallActive: freeformCallActive,
        freeformExecuteLabel: freeformExecuteLabel,
        renderFreeformFrames: renderFreeformFrames,
        toasts: function () { return _toasts; }
    };
`;
const loadFragment = compileFragment(
    '../../../src/Kuestenlogik.Bowire/wwwroot/js/freeform-calls.js', ['opts'], appended);
const load = (opts) => loadFragment({ opts });

/**
 * A fetch whose stream body the test feeds line by line; `end()` closes it.
 * Records every call.
 */
function fakeStreamFetch() {
    const calls = [];
    const encoder = new TextEncoder();
    const pending = [];
    let waiting = null;
    let aborted = false;
    function deliver(item) {
        if (waiting) { const w = waiting; waiting = null; w(item); } else pending.push(item);
    }
    const fn = async (url, init) => {
        calls.push({ url, body: JSON.parse(init.body) });
        if (init.signal) init.signal.addEventListener('abort', () => { aborted = true; deliver({ abort: true }); });
        return {
            ok: true,
            status: 200,
            body: {
                getReader() {
                    return {
                        async read() {
                            const item = pending.length ? pending.shift() : await new Promise((r) => { waiting = r; });
                            if (item.abort) { const e = new Error('aborted'); e.name = 'AbortError'; throw e; }
                            if (item.done) return { done: true, value: undefined };
                            return { done: false, value: encoder.encode(item.text) };
                        },
                        releaseLock() {},
                    };
                },
            },
        };
    };
    return {
        fn,
        calls,
        line: (obj) => deliver({ text: JSON.stringify(obj) + '\n' }),
        end: () => deliver({ done: true }),
        get aborted() { return aborted; },
    };
}

/** Let the stream's read loop take what was delivered. */
const settle = () => new Promise((r) => setImmediate(r));

function fakeSocketClass() {
    const sockets = [];
    class FakeWebSocket {
        constructor(url) {
            this.url = url;
            this.sent = [];
            sockets.push(this);
        }
        send(text) { this.sent.push(JSON.parse(text)); }
        close(code) { this.closedWith = code; }
        serverOpen() { this.onopen && this.onopen({}); }
        serverSend(obj) { this.onmessage && this.onmessage({ data: JSON.stringify(obj) }); }
        serverClose(code, reason) { this.onclose && this.onclose({ code, reason: reason || '' }); }
    }
    return { FakeWebSocket, sockets };
}

const nats = {
    protocol: 'nats', service: '', method: 'orders.created', methodType: 'ServerStreaming',
    serverUrl: 'nats://localhost:4222', body: '{}', metadata: { queue_group: 'workers' },
};

test('method types map to unary, stream and channel calls', () => {
    const m = load({});
    assert.equal(m.freeformCallMode('Unary'), 'unary');
    assert.equal(m.freeformCallMode('ServerStreaming'), 'stream');
    assert.equal(m.freeformCallMode('ClientStreaming'), 'channel');
    assert.equal(m.freeformCallMode('Duplex'), 'channel');
    assert.equal(m.freeformCallMode(undefined), 'unary');
});

test('the stream call carries service, method, body, protocol, metadata and server', async () => {
    const f = fakeStreamFetch();
    const m = load({ fetch: f.fn });
    m.startFreeformStream(nats);
    await settle();

    assert.equal(f.calls[0].url, '/bowire/api/v1/invoke:stream');
    assert.deepEqual(f.calls[0].body, {
        serverUrl: 'nats://localhost:4222', protocol: 'nats', service: '', method: 'orders.created',
        messages: ['{}'], metadata: { queue_group: 'workers' },
    });
    m.stopFreeformCall();
});

test('no metadata means no metadata field', () => {
    const m = load({});
    assert.equal(m.buildFreeformCall({ ...nats, metadata: {} }, true).metadata, undefined);
});

test('a stream collects its frames and ends with the stream', async () => {
    const f = fakeStreamFetch();
    const m = load({ fetch: f.fn });

    m.startFreeformStream(nats);
    assert.equal(m.freeformCall.mode, 'stream');
    assert.equal(m.freeformCallActive(), true);
    assert.equal(m.freeformExecuteLabel(nats), 'Stop');

    f.line({ traceId: 't1' });
    f.line({ frame: { index: 0, data: '{"id":1}' } });
    f.line({ frame: { index: 1, data: '{"id":2}' } });
    f.end();
    await m.freeformCall.source.finished;

    assert.deepEqual(m.freeformCall.frames.map((x) => x.data), ['{"id":1}', '{"id":2}']);
    assert.equal(m.freeformCall.state, 'done');
    assert.equal(m.freeformExecuteLabel(nats), 'Execute');
});

test('a stream that fails ends as an error, with the message', async () => {
    const f = fakeStreamFetch();
    const m = load({ fetch: f.fn });

    m.startFreeformStream(nats);
    const handle = m.freeformCall.source;
    f.line({ code: 14, message: 'no route to broker', details: [] });
    f.end();
    await handle.finished;

    assert.equal(m.freeformCall.state, 'error');
    assert.equal(m.freeformCall.error, 'no route to broker');
});

test('stopping a stream aborts it', async () => {
    const f = fakeStreamFetch();
    const m = load({ fetch: f.fn });

    m.startFreeformStream(nats);
    await settle();
    m.stopFreeformCall();
    await settle();

    assert.equal(f.aborted, true);
    assert.equal(m.freeformCallActive(), false);
});

const signalr = {
    protocol: 'signalr', service: '/chathub', method: 'Echo', methodType: 'Duplex',
    serverUrl: 'http://localhost:5000', body: '"hi"', metadata: { Authorization: 'Bearer x' },
};

test('a channel opens with service, method, protocol and metadata, then sends and closes', () => {
    const { FakeWebSocket, sockets } = fakeSocketClass();
    const m = load({ WebSocket: FakeWebSocket });

    assert.equal(m.freeformExecuteLabel(signalr), 'Connect');
    m.openFreeformChannel(signalr);
    const ws = sockets[0];
    assert.equal(ws.url, 'ws://localhost:5180/bowire/api/v1/channel');

    ws.serverOpen();
    assert.deepEqual(ws.sent[0], {
        open: {
            call: { serverUrl: 'http://localhost:5000', protocol: 'signalr', service: '/chathub', method: 'Echo', messages: [], metadata: { Authorization: 'Bearer x' } },
            methodType: 'Duplex',
        },
    });
    ws.serverSend({ opened: { clientStreaming: true, serverStreaming: true } });
    assert.equal(m.freeformCall.state, 'open');
    assert.equal(m.freeformExecuteLabel(signalr), 'Send');

    m.sendFreeformChannel('"hi"');
    assert.deepEqual(ws.sent[1], { send: '"hi"' });

    ws.serverSend({ frame: { index: 0, data: '"hi"' } });
    assert.deepEqual(m.freeformCall.frames.map((x) => [x.dir, x.data]), [['send', '"hi"'], ['recv', '"hi"']]);

    m.stopFreeformCall();
    assert.equal(ws.closedWith, 1000);
    assert.equal(m.freeformCall.state, 'done');
});

test('a channel the plugin refuses ends as an error and says why', () => {
    const { FakeWebSocket, sockets } = fakeSocketClass();
    const m = load({ WebSocket: FakeWebSocket });

    m.openFreeformChannel(signalr);
    const ws = sockets[0];
    ws.serverOpen();
    ws.serverSend({ code: 12, message: 'nats opens no channel', details: [{ reason: 'CHANNEL_UNSUPPORTED' }] });
    ws.serverClose(4012, 'nats opens no channel');

    assert.equal(m.freeformCall.state, 'error');
    assert.equal(m.freeformCall.error, 'nats opens no channel');
    assert.equal(m.toasts().length, 1);
});

test('REST keeps the unary label whatever method type is set', () => {
    const m = load({});
    assert.equal(m.freeformExecuteLabel({ protocol: 'rest', methodType: 'Duplex' }), 'Execute');
});

test('the frame list shows the state, the error and every frame', async () => {
    const f = fakeStreamFetch();
    const m = load({ fetch: f.fn });
    m.startFreeformStream(nats);
    f.line({ frame: { index: 0, data: '{"id":1}' } });
    await settle();

    const pane = m.renderFreeformFrames();

    assert.equal(pane.children[0].props.textContent, 'Receiving');
    assert.equal(pane.children.length, 2);
    assert.equal(pane.children[1].props.className, 'bowire-freeform-frame is-recv');
    m.stopFreeformCall();
});
