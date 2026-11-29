// #1048 — the sequence view: who sent what to whom, in time. These hold the
// view's model (parties, request/reply pairing, the rows it draws) and the
// framework pieces it stands on (pairing.optional, ctx.method).

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const VIEW = '../../../src/Kuestenlogik.Bowire.Sequence/wwwroot/js/sequence.js';

function loadView() {
    const registered = [];
    const window = { __bowireExtFramework: { register: (d) => registered.push(d) } };
    compileFragment(VIEW, ['window', 'console'], '')({ window, console: { warn() {}, error() {} } });
    return { api: window.__bowireSequence, registered };
}

const PATHS = {
    'message.sender': '$.Sender',
    'message.recipient': '$.Recipient',
    'message.correlation': '$.CorrelationId',
    'message.role': '$.Role',
    'timeseries.timestamp': '$.Timestamp',
};

function frame(n, body) {
    return { id: 'Tap/MonitorMessages#' + n, data: JSON.stringify(body), _clientReceivedAtMs: 1000 + n };
}

describe('sequence view (#1048)', () => {
    it('registers for the message kinds, the optional ones beside the two it needs', () => {
        const { registered } = loadView();
        const [d] = registered;
        assert.equal(d.id, 'kuestenlogik.sequence');
        assert.equal(d.kind, 'message.exchange');
        assert.deepEqual(d.pairing.required, ['message.sender', 'message.recipient']);
        assert.deepEqual(d.pairing.optional, ['message.correlation', 'message.role', 'timeseries.timestamp']);
        assert.equal(d.viewer.defaultLayout, 'split-horizontal');
    });

    it('takes the parties in order of appearance and labels a message by its type', () => {
        const { api } = loadView();
        const model = api.createModel(PATHS);
        model.add(frame(0, { Sender: 'akka://H/user/master', Recipient: 'akka://H/user/dock-1', MessageType: 'Harbor.Messages.PortCall' }));
        model.add(frame(1, { Sender: 'akka://H/user/dock-1', Recipient: 'akka://H/user/crane', MessageType: 'Harbor+StartUnload' }));
        assert.deepEqual(model.parties(), ['akka://H/user/master', 'akka://H/user/dock-1', 'akka://H/user/crane']);
        assert.deepEqual(model.events().map(e => e.label), ['PortCall', 'StartUnload']);
    });

    it('pairs a reply with its request and measures the time between them from the frames', () => {
        const { api } = loadView();
        const model = api.createModel(PATHS);
        model.add(frame(0, { Sender: 'a', Recipient: 'b', CorrelationId: 'c1', Role: 'ask', Timestamp: '2026-11-29T10:00:00.0000000Z' }));
        model.add(frame(1, { Sender: 'x', Recipient: 'y' }));
        const reply = model.add(frame(2, { Sender: 'b', Recipient: 'a', CorrelationId: 'c1', Role: 'reply', Timestamp: '2026-11-29T10:00:00.0125000Z' }));
        assert.equal(reply.role, 'reply');
        assert.equal(reply.replyTo, model.events()[0]);
        assert.ok(Math.abs(reply.latencyMs - 12.5) < 0.01, `latency ${reply.latencyMs}`);
    });

    it('without a role, the first frame of a correlation is the request and a later one the reply', () => {
        const { api } = loadView();
        const { 'message.role': _, ...paths } = PATHS;
        const model = api.createModel(paths);
        const request = model.add(frame(0, { Sender: 'a', Recipient: 'b', CorrelationId: 'c1' }));
        const reply = model.add(frame(5, { Sender: 'b', Recipient: 'a', CorrelationId: 'c1' }));
        assert.equal(request.role, 'request');
        assert.equal(reply.role, 'reply');
        assert.equal(reply.latencyMs, 5);   // arrival times, no timestamp field
    });

    it('leaves out frames without both parties, and hidden parties with their messages', () => {
        const { api } = loadView();
        const model = api.createModel(PATHS);
        assert.equal(model.add(frame(0, { Sender: 'a' })), null);
        assert.equal(model.add({ id: 'x#1', data: 'not json' }), null);
        model.add(frame(1, { Sender: 'a', Recipient: 'b' }));
        model.add(frame(2, { Sender: 'b', Recipient: 'c' }));
        model.setHidden('c', true);
        assert.deepEqual(model.visibleParties(), ['a', 'b']);
        assert.equal(model.visibleEvents().length, 1);
    });

    it('keeps at most maxEvents, dropping the oldest', () => {
        const { api } = loadView();
        const model = api.createModel(PATHS, { maxEvents: 3 });
        for (let i = 0; i < 5; i++) model.add(frame(i, { Sender: 'a', Recipient: 'b', MessageType: 'M' + i }));
        assert.deepEqual(model.events().map(e => e.label), ['M2', 'M3', 'M4']);
    });

    it('draws only the rows in sight, a few either side', () => {
        const { api } = loadView();
        assert.deepEqual(api.visibleRange(10000, 2400, 480, 24), { from: 92, to: 128 });
        assert.deepEqual(api.visibleRange(5, 0, 480, 24), { from: 0, to: 5 });
        assert.deepEqual(api.visibleRange(0, 0, 480, 24), { from: 0, to: 0 });
    });

    it('shows an actor by its path from the root, a long one by its last two segments', () => {
        const { api } = loadView();
        assert.equal(api.shortParty('akka://Harbor/user/dock-1'), '/user/dock-1');
        assert.equal(api.shortParty('akka://Harbor/user/dock-1/crane/hook'), '…/crane/hook');
        assert.equal(api.shortParty('client-7'), 'client-7');
    });

    it('resolves dotted and indexed paths, and nothing for a path that does not fit', () => {
        const { api } = loadView();
        const root = { a: { b: [{ c: 'x' }] } };
        assert.equal(api.resolvePath(root, '$.a.b[0].c'), 'x');
        assert.equal(api.resolvePath(root, '$.a.z.c'), undefined);
        assert.equal(api.resolvePath(root, '$.a..b'), undefined);
    });
});
