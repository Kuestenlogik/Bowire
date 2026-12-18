// The workbench's client for bowire.invoke.v1: the transcoded Invoke,
// PrepareInvoke and InvokeStream over fetch, and the Channel rpc over its
// WebSocket form. Same compileFragment harness as the sibling suites (#367);
// fetch and WebSocket are fakes handed in as host names.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const _load = compileFragment(
    '../../../src/Kuestenlogik.Bowire/wwwroot/js/invoke-client.js',
    ['config', 'fetch', 'WebSocket', 'location'],
    `
    return {
        bowireInvoke: bowireInvoke,
        bowireInvokeStream: bowireInvokeStream,
        bowirePrepareInvoke: bowirePrepareInvoke,
        bowireOpenChannel: bowireOpenChannel,
        bowireStartStream: bowireStartStream,
        bowireCallProblem: bowireCallProblem,
        bowireInvokeOrProblem: bowireInvokeOrProblem,
        bowireDeadline: bowireDeadline,
        bowireScriptDeadline: bowireScriptDeadline,
        BowireCallError: BowireCallError
    };
`);

/** A Response-like object whose body arrives in the given text chunks. */
function response(status, chunks, opts) {
    const encoder = new TextEncoder();
    const list = Array.isArray(chunks) ? chunks : [chunks];
    return {
        ok: status >= 200 && status < 300,
        status,
        headers: { get: () => 'application/json' },
        text: async () => list.join(''),
        json: async () => JSON.parse(list.join('')),
        body: {
            getReader() {
                let i = 0;
                return {
                    async read() {
                        if (opts && opts.abortAt === i) {
                            const err = new Error('aborted');
                            err.name = 'AbortError';
                            throw err;
                        }
                        if (i >= list.length) return { done: true, value: undefined };
                        return { done: false, value: encoder.encode(list[i++]) };
                    },
                    releaseLock() {},
                    cancel: async () => {},
                };
            },
        },
    };
}

function load(fetchImpl, WebSocketImpl) {
    const calls = [];
    const fetch = async (url, init) => {
        calls.push({ url, init });
        return fetchImpl(url, init);
    };
    const api = _load({
        config: { prefix: '/bowire' },
        fetch,
        WebSocket: WebSocketImpl,
        location: { protocol: 'http:', host: 'localhost:5180' },
    });
    api.calls = calls;
    return api;
}

const call = { serverUrl: 'http://svc', service: 'pkg.Svc', method: 'Do', messages: ['{}'] };

test('invoke parses camelCase response', async () => {
    const api = load(() => response(200, JSON.stringify({ response: '{"ok":true}', durationMs: '7', status: 'OK', traceId: 't1' })));

    const result = await api.bowireInvoke(call, { workspaceQuery: '?workspaceId=w1' });

    assert.equal(result.response, '{"ok":true}');
    assert.equal(result.durationMs, 7); // proto JSON sends int64 as a string
    assert.equal(result.traceId, 't1');
    assert.equal(api.calls[0].url, '/bowire/api/v1/invoke?workspaceId=w1');
    assert.equal(api.calls[0].init.method, 'POST');
    assert.deepEqual(JSON.parse(api.calls[0].init.body), call);
});

// #1169 — InvokeRequest.deadline is a google.protobuf.Duration: proto JSON
// writes it as seconds with a fraction and an 's'.
test('bowireDeadline writes milliseconds as a proto JSON duration', () => {
    const api = load(() => response(200, '{}'));

    assert.equal(api.bowireDeadline(30000), '30s');
    assert.equal(api.bowireDeadline(1500), '1.5s');
    assert.equal(api.bowireDeadline(1), '0.001s');
});

test('bowireDeadline: no positive number of milliseconds is no deadline', () => {
    const api = load(() => response(200, '{}'));

    for (const ms of [0, -1, NaN, null, undefined, '']) assert.equal(api.bowireDeadline(ms), null, String(ms));
});

// #1176 — a pre-request script's ctx.deadline.setSeconds is the call's
// deadline; without one the call keeps the deadline it had.
test('bowireScriptDeadline: the script\'s seconds as the invoke deadline', () => {
    const api = load(() => response(200, '{}'));

    assert.equal(api.bowireScriptDeadline({ deadlineSeconds: 7 }, null), '7s');
    assert.equal(api.bowireScriptDeadline({ deadlineSeconds: 0.25 }, '30s'), '0.25s');
    assert.equal(api.bowireScriptDeadline({ deadlineSeconds: 2 }, '30s'), '2s');
});

test('bowireScriptDeadline: without a script deadline the call keeps its own', () => {
    const api = load(() => response(200, '{}'));

    for (const s of [undefined, 0, -1, NaN, 'x']) {
        assert.equal(api.bowireScriptDeadline({ deadlineSeconds: s }, '30s'), '30s', String(s));
        assert.equal(api.bowireScriptDeadline({ deadlineSeconds: s }, null), null, String(s));
    }
    assert.equal(api.bowireScriptDeadline(null, undefined), null);
});

test('invoke sends the deadline in the request body', async () => {
    const api = load(() => response(200, JSON.stringify({ status: 'OK' })));

    await api.bowireInvoke(Object.assign({}, call, { deadline: api.bowireDeadline(2000) }));

    assert.equal(JSON.parse(api.calls[0].init.body).deadline, '2s');
});

test('invoke maps DEADLINE_EXCEEDED (504) to BowireCallError with its reason', async () => {
    const api = load(() => response(504, JSON.stringify({
        code: 4,
        message: 'Deadline exceeded: pkg.Svc.Do did not finish within 2s.',
        details: [{ '@type': 'type.googleapis.com/google.rpc.ErrorInfo', reason: 'DEADLINE_EXCEEDED', domain: 'bowire.dev', metadata: { deadline: '2s' } }],
    })));

    await assert.rejects(api.bowireInvoke(call), (err) => {
        assert.equal(err.code, 4);
        assert.equal(err.reason, 'DEADLINE_EXCEEDED');
        assert.equal(err.httpStatus, 504);
        assert.equal(err.details.deadline, '2s');
        return true;
    });
});

test('invoke maps error JSON to BowireCallError with reason', async () => {
    const api = load(() => response(400, JSON.stringify({
        code: 9,
        message: "The requested protocol 'mqtt' isn't loaded.",
        details: [{ '@type': 'type.googleapis.com/google.rpc.ErrorInfo', reason: 'NO_PLUGIN', domain: 'bowire.dev', metadata: { loadedProtocols: 'grpc' } }],
    })));

    await assert.rejects(api.bowireInvoke(call), (err) => {
        assert.ok(err instanceof api.BowireCallError);
        assert.equal(err.code, 9);
        assert.equal(err.reason, 'NO_PLUGIN');
        assert.equal(err.details.loadedProtocols, 'grpc');
        assert.equal(err.httpStatus, 400);
        assert.match(err.message, /isn't loaded/);
        return true;
    });
});

test('invoke maps a non-JSON failure to BowireCallError', async () => {
    const api = load(() => ({ ok: false, status: 502, headers: { get: () => 'text/plain' }, text: async () => 'Bad gateway', json: async () => { throw new Error('not json'); } }));

    await assert.rejects(api.bowireInvoke(call), (err) => {
        assert.equal(err.httpStatus, 502);
        assert.equal(err.reason, null);
        assert.match(err.message, /Bad gateway/);
        return true;
    });
});

test('invokeOrProblem resolves a failed call as a problem object', async () => {
    const api = load(() => response(403, JSON.stringify({ code: 7, message: 'Refused', details: [{ reason: 'TARGET_NOT_ALLOWED' }] })));

    const result = await api.bowireInvokeOrProblem(call);

    assert.equal(result.title, 'Refused');
    assert.equal(result.reason, 'TARGET_NOT_ALLOWED');
    assert.equal(result.status, 403);
});

test('invoke leaves null fields out of the request', async () => {
    const api = load(() => response(200, '{}'));

    await api.bowireInvoke({ service: 'S', method: 'M', metadata: null, protocol: undefined });

    assert.deepEqual(JSON.parse(api.calls[0].init.body), { service: 'S', method: 'M' });
});

test('prepare posts to invoke:prepare', async () => {
    const api = load(() => response(200, JSON.stringify({ httpMethod: 'POST', url: 'http://svc/Do', headers: { a: 'b' }, body: '<x/>' })));

    const prepared = await api.bowirePrepareInvoke(call);

    assert.equal(prepared.httpMethod, 'POST');
    assert.equal(api.calls[0].url, '/bowire/api/v1/invoke:prepare');
});

test('stream delivers traceId then frames across chunk boundaries', async () => {
    const api = load(() => response(200, [
        '{"traceId":"t1"}\n{"frame":{"data":"{\\"n\\":0}"}}\n{"fra',
        'me":{"index":1,"data":"{\\"n\\":1}","timestampMs":"12"}}\n',
    ]));
    const seen = [];

    await api.bowireInvokeStream(call, {
        onTraceId: (id) => seen.push(['trace', id]),
        onFrame: (frame) => seen.push(['frame', frame.index, frame.data, frame.timestampMs]),
    });

    assert.deepEqual(seen, [
        ['trace', 't1'],
        ['frame', 0, '{"n":0}', 0],
        ['frame', 1, '{"n":1}', 12],
    ]);
    assert.equal(api.calls[0].url, '/bowire/api/v1/invoke:stream');
});

test('a frame without wire bytes carries responseBinary null, as a recording keeps it', async () => {
    // The transcoder writes an empty bytes field as ""; the recorder keeps
    // a frame's wire bytes only where there are some.
    const lines = JSON.stringify({ frame: { index: 0, data: '{}', responseBinary: '' } }) + '\n'
        + JSON.stringify({ frame: { index: 1, data: '{}', responseBinary: 'AQID' } }) + '\n';
    const api = load(() => response(200, lines));
    const seen = [];

    await api.bowireInvokeStream(call, { onFrame: (f) => seen.push(f.responseBinary) });

    assert.deepEqual(seen, [null, 'AQID']);
});

test('stream rejects on trailing error line', async () => {
    const api = load(() => response(200, [
        '{"traceId":"t1"}\n{"frame":{"data":"a"}}\n',
        '{"code":14,"message":"stream boom","details":[{"reason":"UPSTREAM_ERROR"}]}\n',
    ]));
    const frames = [];

    await assert.rejects(api.bowireInvokeStream(call, { onFrame: (f) => frames.push(f.data) }), (err) => {
        assert.equal(err.code, 14);
        assert.equal(err.reason, 'UPSTREAM_ERROR');
        assert.match(err.message, /stream boom/);
        return true;
    });
    assert.deepEqual(frames, ['a']);
});

test('stream abort via signal resolves without error', async () => {
    const controller = new AbortController();
    const api = load(() => response(200, ['{"traceId":"t1"}\n', '{"frame":{"data":"a"}}\n'], { abortAt: 1 }));

    await api.bowireInvokeStream(call, { signal: controller.signal });

    assert.equal(api.calls[0].init.signal, controller.signal);
});

test('stream rejects with BowireCallError when the rpc fails before the first frame', async () => {
    const api = load(() => response(403, JSON.stringify({ code: 7, message: 'Refused', details: [{ reason: 'TARGET_NOT_ALLOWED' }] })));

    await assert.rejects(api.bowireInvokeStream(call, {}), (err) => err.reason === 'TARGET_NOT_ALLOWED' && err.httpStatus === 403);
});

test('startStream reports frames and a clean end through handlers', async () => {
    const api = load(() => response(200, ['{"traceId":"t1"}\n{"frame":{"data":"a"}}\n']));
    const seen = [];

    const handle = api.bowireStartStream(call, {
        onTraceId: (id) => seen.push(['trace', id]),
        onFrame: (f) => seen.push(['frame', f.data]),
        onEnd: (err) => seen.push(['end', err]),
    });
    await handle.finished;

    assert.deepEqual(seen, [['trace', 't1'], ['frame', 'a'], ['end', null]]);
});

test('startStream reports a failure to onEnd', async () => {
    const api = load(() => response(200, ['{"code":14,"message":"boom"}\n']));
    let ended;

    await api.bowireStartStream(call, { onEnd: (err) => { ended = err; } }).finished;

    assert.ok(ended instanceof api.BowireCallError);
    assert.equal(ended.code, 14);
});

test('startStream close aborts the request and reports nothing more', async () => {
    let signal;
    const api = load((url, init) => { signal = init.signal; return new Promise(() => {}); });
    const seen = [];

    const handle = api.bowireStartStream(call, { onEnd: (err) => seen.push(err) });
    handle.close();
    await Promise.resolve();

    assert.equal(signal.aborted, true);
    assert.equal(handle.closed, true);
    assert.deepEqual(seen, []);
});

test('callProblem turns a BowireCallError into a renderable problem object', () => {
    const api = load(() => { throw new Error('no fetch'); });

    const problem = api.bowireCallProblem(new api.BowireCallError(7, 'Refused', 'TARGET_NOT_ALLOWED', { target: 'http://x' }, 403));

    assert.deepEqual(problem, { title: 'Refused', status: 403, reason: 'TARGET_NOT_ALLOWED', code: 7, target: 'http://x' });
    assert.equal(api.bowireCallProblem(new Error('plain')), 'plain');
});

/** A WebSocket fake: records what is sent, lets the test play the server. */
function fakeSocketClass() {
    const sockets = [];
    class FakeWebSocket {
        constructor(url) {
            this.url = url;
            this.sent = [];
            this.readyState = 0;
            sockets.push(this);
        }
        send(text) { this.sent.push(JSON.parse(text)); }
        close(code) { this.closedWith = code; this.readyState = 3; }
        // The server's side.
        serverOpen() { this.readyState = 1; this.onopen && this.onopen({}); }
        serverSend(obj) { this.onmessage && this.onmessage({ data: JSON.stringify(obj) }); }
        serverClose(code, reason) { this.readyState = 3; this.onclose && this.onclose({ code, reason: reason || '' }); }
    }
    FakeWebSocket.OPEN = 1;
    return { FakeWebSocket, sockets };
}

test('channel opens, sends, and reports frames, acks and done', () => {
    const { FakeWebSocket, sockets } = fakeSocketClass();
    const api = load(() => { throw new Error('no fetch'); }, FakeWebSocket);
    const seen = [];

    const channel = api.bowireOpenChannel(call, 'Duplex', {
        onOpened: (o) => seen.push(['opened', o.clientStreaming]),
        onFrame: (f) => seen.push(['frame', f.data]),
        onSent: (s) => seen.push(['sent', s.sequence]),
        onDone: (d) => seen.push(['done', d.sentCount]),
        onError: (e) => seen.push(['error', e.code]),
    }, { workspaceQuery: '?workspaceId=w1' });
    channel.send('{"text":"hi"}'); // queued until the socket is open
    const socket = sockets[0];
    socket.serverOpen();
    channel.close();
    socket.serverSend({ opened: { clientStreaming: true } });
    socket.serverSend({ sent: { sequence: 1 } });
    socket.serverSend({ frame: { data: '{"text":"hi"}' } });
    socket.serverSend({ done: { sentCount: 1 } });
    socket.serverClose(1000);

    assert.equal(socket.url, 'ws://localhost:5180/bowire/api/v1/channel?workspaceId=w1');
    assert.deepEqual(socket.sent, [
        { open: { call, methodType: 'Duplex' } },
        { send: '{"text":"hi"}' },
        { close: true },
    ]);
    assert.deepEqual(seen, [['opened', true], ['sent', 1], ['frame', '{"text":"hi"}'], ['done', 1]]);
});

test('a rejected send is reported with its reason and the channel goes on', () => {
    const { FakeWebSocket, sockets } = fakeSocketClass();
    const api = load(() => { throw new Error('no fetch'); }, FakeWebSocket);
    const rejected = [];
    const errors = [];

    api.bowireOpenChannel(call, 'Duplex', {
        onSendRejected: (e) => rejected.push(e),
        onError: (e) => errors.push(e),
    });
    sockets[0].serverOpen();
    sockets[0].serverSend({ sendRejected: { code: 3, message: "'n' is an invalid start", reason: 'INVALID_INPUT' } });

    assert.equal(rejected.length, 1);
    assert.ok(rejected[0] instanceof api.BowireCallError);
    assert.equal(rejected[0].code, 3);
    assert.equal(rejected[0].reason, 'INVALID_INPUT');
    assert.equal(rejected[0].message, "'n' is an invalid start");
    assert.equal(errors.length, 0);
});

test('channel close code 4003 reports InvalidArgument', () => {
    const { FakeWebSocket, sockets } = fakeSocketClass();
    const api = load(() => { throw new Error('no fetch'); }, FakeWebSocket);
    const errors = [];

    api.bowireOpenChannel(call, 'Duplex', { onError: (e) => errors.push(e) });
    sockets[0].serverOpen();
    sockets[0].serverClose(4003, 'The first channel message must be');

    assert.equal(errors.length, 1);
    assert.ok(errors[0] instanceof api.BowireCallError);
    assert.equal(errors[0].code, 3);
    assert.match(errors[0].message, /first channel message/);
});

test('channel error prefers the status frame over the truncated close reason', () => {
    const { FakeWebSocket, sockets } = fakeSocketClass();
    const api = load(() => { throw new Error('no fetch'); }, FakeWebSocket);
    const errors = [];

    api.bowireOpenChannel(call, 'Duplex', { onError: (e) => errors.push(e) });
    sockets[0].serverOpen();
    sockets[0].serverSend({ code: 7, message: 'Refused: http://x. Pass --allowed-server-url', details: [{ reason: 'TARGET_NOT_ALLOWED', metadata: { target: 'http://x' } }] });
    sockets[0].serverClose(4007, 'Refused: http://...');

    assert.equal(errors.length, 1);
    assert.equal(errors[0].code, 7);
    assert.equal(errors[0].reason, 'TARGET_NOT_ALLOWED');
    assert.match(errors[0].message, /--allowed-server-url/);
});

test('channel abort closes the socket without reporting an error', () => {
    const { FakeWebSocket, sockets } = fakeSocketClass();
    const api = load(() => { throw new Error('no fetch'); }, FakeWebSocket);
    const errors = [];

    const channel = api.bowireOpenChannel(call, 'Duplex', { onError: (e) => errors.push(e) });
    sockets[0].serverOpen();
    channel.abort();
    sockets[0].serverClose(1006);

    assert.equal(sockets[0].closedWith, 1000);
    assert.deepEqual(errors, []);
});

test('channel lost connection reports Unavailable', () => {
    const { FakeWebSocket, sockets } = fakeSocketClass();
    const api = load(() => { throw new Error('no fetch'); }, FakeWebSocket);
    const errors = [];

    api.bowireOpenChannel(call, 'Duplex', { onError: (e) => errors.push(e) });
    sockets[0].serverOpen();
    sockets[0].serverClose(1006);

    assert.equal(errors.length, 1);
    assert.equal(errors[0].code, 14);
});
