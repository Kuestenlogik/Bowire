// #1049 — the topology view: nodes of a cluster or broker and their
// connections. These hold the view's model (normalising a topology, health
// from status words, a layout that keeps nodes in place) and its
// registration.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const VIEW = '../../../src/Kuestenlogik.Bowire.Topology/wwwroot/js/topology.js';

function loadView() {
    const registered = [];
    const window = { __bowireExtFramework: { register: (d) => registered.push(d) } };
    compileFragment(VIEW, ['window', 'console'], '')({ window, console: { warn() {}, error() {} } });
    return { api: window.__bowireTopology, registered };
}

describe('topology view (#1049)', () => {
    it('registers as a viewer of the topology.graph kind', () => {
        const { registered } = loadView();
        const [d] = registered;
        assert.equal(d.id, 'kuestenlogik.topology');
        assert.equal(d.kind, 'topology.graph');
        assert.equal(d.pairing, undefined);
        assert.equal(typeof d.viewer.mount, 'function');
    });

    it('reads the health of the common status words in any case and spelling', () => {
        const { api } = loadView();
        assert.deepEqual(
            ['Up', 'WeaklyUp', 'weakly-up', 'Exiting', 'UNREACHABLE', 'Down', 'removed', 'leader-elected', '', null]
                .map(api.healthOf),
            ['ok', 'warn', 'warn', 'warn', 'bad', 'bad', 'bad', 'unknown', 'unknown', 'unknown']);
    });

    it('takes nodes once each, labels them by id without a label, and drops edges to unknown nodes', () => {
        const { api } = loadView();
        const topo = api.normalize({
            nodes: [{ id: 'a', label: 'node-a', status: 'up', roles: ['seed'] }, { id: 'b', status: 'unreachable' },
                { id: 'a', status: 'down' }, { name: 'no id' }],
            edges: [{ from: 'a', to: 'b', status: 'unreachable' }, { from: 'a', to: 'ghost' }]
        });
        assert.deepEqual(topo.nodes.map(n => [n.id, n.label, n.health, n.roles]),
            [['a', 'node-a', 'ok', ['seed']], ['b', 'b', 'bad', []]]);
        assert.deepEqual(topo.edges.map(e => [e.from, e.to, e.health]), [['a', 'b', 'bad']]);
        assert.deepEqual(api.summaryOf(topo), { nodes: 2, ok: 1, warn: 0, bad: 1, badEdges: 1 });
        assert.equal(api.normalize({ edges: [] }), null);
    });

    it('keeps the actions a plugin scoped to a node, and only complete ones', () => {
        const { api } = loadView();
        const topo = api.normalize({ nodes: [{ id: 'a', actions: [
            { label: 'Watch', service: 'Cluster', method: 'Events', protocol: 'akka', body: '{"node":"a"}' },
            { label: 'Broken', service: 'Cluster' }
        ] }] });
        assert.deepEqual(topo.nodes[0].actions.map(a => a.label), ['Watch']);
    });

    it('keeps a node in its place while others leave and join', () => {
        const { api } = loadView();
        const layout = api.createLayout();
        const nodes = ids => ids.map(id => ({ id }));
        const first = layout.place(nodes(['a', 'b', 'c', 'd']), 640, 420);
        // b leaves: a, c and d stay where they were.
        const second = layout.place(nodes(['a', 'c', 'd']), 640, 420);
        for (const id of ['a', 'c', 'd']) assert.deepEqual(second[id], first[id], id);
        // e joins into the free place b left.
        const third = layout.place(nodes(['a', 'c', 'd', 'e']), 640, 420);
        assert.deepEqual(third.e, first.b);
        // A single node sits in the middle.
        assert.deepEqual(api.createLayout().place(nodes(['only']), 640, 420).only, { x: 320, y: 210 });
    });

    it('finds the topology where the semantics put it, else at $.topology', () => {
        const { api } = loadView();
        assert.equal(api.pathOf({ 'topology.graph': '$.cluster.view' }), '$.cluster.view');
        assert.equal(api.pathOf([{ 'other.kind': '$.x' }, { 'topology.graph': '$.t' }]), '$.t');
        assert.equal(api.pathOf(undefined), '$.topology');
        assert.deepEqual(api.resolvePath({ cluster: { view: { nodes: [] } } }, '$.cluster.view'), { nodes: [] });
    });
});
