// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0
//
// The topology view (#1049): the nodes of a cluster, a broker or a set of
// sidecars and the connections between them. Each frame carries the whole
// picture, so the view redraws from the latest one; a node keeps its place
// while it stays, so a status change is seen rather than a reshuffle.
// Unreachable and down nodes and edges stand out in light and dark. Picking a
// node shows its roles and detail and offers the calls the plugin scoped to
// it; one opens the method with the request filled in.
//
// Which field holds the topology comes from the frame semantics: the
// `topology.graph` kind, which the contract (BowireTopology) writes and the
// built-in detector recognises.
(function () {
    'use strict';

    var KIND = 'topology.graph';
    var SVG_NS = 'http://www.w3.org/2000/svg';
    // The size drawn at before the stage has one; after that the drawing
    // takes the stage's own size, so text stays its size in a narrow pane.
    var WIDTH = 640;
    var HEIGHT = 420;
    var RADIUS = 14;
    var LABEL_ROOM = 64;

    // The status words the view knows, by health. Anything else shows as it
    // is, in the neutral colour.
    var HEALTH = {
        ok: ['up', 'ok', 'online', 'healthy', 'running', 'active', 'alive', 'ready', 'connected'],
        warn: ['joining', 'weaklyup', 'leaving', 'exiting', 'starting', 'draining', 'degraded', 'syncing',
            'preparingforshutdown', 'readyforshutdown'],
        bad: ['unreachable', 'down', 'removed', 'offline', 'failed', 'error', 'dead', 'disconnected', 'stopped']
    };

    function t(key, params) {
        var api = window.BowireExtensions || window.__bowireExtFramework;
        if (api && typeof api.t === 'function') return api.t(key, params);
        return key;
    }

    // ---- model: no DOM, so it can be held by tests -----------------------

    function resolvePath(root, path) {
        if (root === null || root === undefined || !path) return undefined;
        if (path === '$') return root;
        var rest = path.charAt(0) === '$' ? path.substring(1) : path;
        var re = /\.([^.[\]]+)|\[(\d+)\]/g;
        var m;
        var node = root;
        var consumed = 0;
        while ((m = re.exec(rest)) !== null) {
            if (m.index !== consumed) return undefined;
            consumed = re.lastIndex;
            if (node === null || typeof node !== 'object') return undefined;
            node = m[1] !== undefined ? node[m[1]] : node[Number(m[2])];
        }
        return consumed === rest.length ? node : undefined;
    }

    /** The frame's payload as an object: `data` (parsed when it is JSON text), else the frame. */
    function payloadOf(frame) {
        var candidates = [];
        if (frame && frame.data !== undefined) candidates.push(frame.data);
        if (frame && frame.frame !== undefined) candidates.push(frame.frame);
        candidates.push(frame);
        for (var i = 0; i < candidates.length; i++) {
            var c = candidates[i];
            if (typeof c === 'string') {
                try { c = JSON.parse(c); } catch (e) { continue; }
            }
            if (c && typeof c === 'object') return c;
        }
        return null;
    }

    /** Where the topology sits in a frame: the kind's path, `$.topology` without one. */
    function pathOf(interpretations) {
        var list = Array.isArray(interpretations) ? interpretations : [interpretations];
        for (var i = 0; i < list.length; i++) {
            if (list[i] && typeof list[i][KIND] === 'string') return list[i][KIND];
        }
        return '$.topology';   // i18n-exempt: a JSONPath
    }

    /** `ok`, `warn`, `bad` or `unknown` for a status word, in any case and spelling. */
    function healthOf(status) {
        if (status === null || status === undefined || status === '') return 'unknown';
        var s = String(status).toLowerCase().replace(/[-_\s]/g, '');
        for (var health in HEALTH) {
            if (HEALTH[health].indexOf(s) >= 0) return health;
        }
        return 'unknown';
    }

    /** A topology as the view draws it: nodes in a stable order, edges between known nodes. */
    function normalize(raw) {
        if (!raw || typeof raw !== 'object' || !Array.isArray(raw.nodes)) return null;
        var nodes = [];
        var byId = Object.create(null);
        raw.nodes.forEach(function (n) {
            if (!n || typeof n.id !== 'string' || !n.id || n.id in byId) return;
            var node = {
                id: n.id,
                label: typeof n.label === 'string' && n.label ? n.label : n.id,
                status: n.status === undefined || n.status === null ? '' : String(n.status),
                health: healthOf(n.status),
                roles: Array.isArray(n.roles) ? n.roles.map(String) : [],
                detail: typeof n.detail === 'string' ? n.detail : '',
                actions: Array.isArray(n.actions)
                    ? n.actions.filter(function (a) { return a && a.service && a.method; })
                    : []
            };
            byId[n.id] = node;
            nodes.push(node);
        });
        var edges = [];
        (Array.isArray(raw.edges) ? raw.edges : []).forEach(function (e) {
            if (!e || !(e.from in byId) || !(e.to in byId)) return;
            edges.push({
                from: e.from,
                to: e.to,
                status: e.status === undefined || e.status === null ? '' : String(e.status),
                health: healthOf(e.status),
                label: typeof e.label === 'string' ? e.label : ''
            });
        });
        return { nodes: nodes, edges: edges, byId: byId };
    }

    /**
     * Places nodes on a circle. A node keeps the slot it had while it
     * stays; a new node takes a free slot, so a change of status or a node
     * leaving does not move the others.
     */
    function createLayout() {
        var slots = [];   // slot index → node id, or null when free

        function place(nodes, width, height) {
            var present = Object.create(null);
            nodes.forEach(function (n) { present[n.id] = true; });
            for (var i = 0; i < slots.length; i++) {
                if (slots[i] !== null && !present[slots[i]]) slots[i] = null;
            }
            var placed = Object.create(null);
            slots.forEach(function (id, i) { if (id !== null) placed[id] = i; });
            nodes.forEach(function (n) {
                if (n.id in placed) return;
                var free = slots.indexOf(null);
                if (free < 0) { free = slots.length; slots.push(null); }
                slots[free] = n.id;
                placed[n.id] = free;
            });
            // Trailing free slots go, so the circle shrinks back.
            while (slots.length > 0 && slots[slots.length - 1] === null) slots.pop();

            var count = Math.max(slots.length, 1);
            var cx = width / 2;
            var cy = height / 2;
            // Room around the circle for the labels under and beside a node.
            var r = count === 1 ? 0 : Math.max(RADIUS, Math.min(width, height) / 2 - LABEL_ROOM);
            var positions = Object.create(null);
            Object.keys(placed).forEach(function (id) {
                var angle = -Math.PI / 2 + (2 * Math.PI * placed[id]) / count;
                positions[id] = { x: cx + r * Math.cos(angle), y: cy + r * Math.sin(angle) };
            });
            return positions;
        }

        return { place: place };
    }

    /** One line about the topology: how many nodes, and how many of them are not well. */
    function summaryOf(topology) {
        var counts = { ok: 0, warn: 0, bad: 0, unknown: 0 };
        topology.nodes.forEach(function (n) { counts[n.health]++; });
        var badEdges = topology.edges.filter(function (e) { return e.health === 'bad'; }).length;
        return { nodes: topology.nodes.length, ok: counts.ok, warn: counts.warn, bad: counts.bad, badEdges: badEdges };
    }

    // ---- view ------------------------------------------------------------

    function el(tag, cls, text) {
        var e = document.createElement(tag);
        if (cls) e.className = cls;
        if (text !== undefined && text !== null) e.textContent = text;
        return e;
    }

    function svg(tag, attrs) {
        var e = document.createElementNS(SVG_NS, tag);
        for (var k in attrs) {
            if (Object.prototype.hasOwnProperty.call(attrs, k)) e.setAttribute(k, attrs[k]);
        }
        return e;
    }

    function mount(container, ctx) {
        var path = pathOf(ctx && ctx.interpretations);
        var own = ctx && ctx.method && ctx.method.service && ctx.method.method
            ? ctx.method.service + '/' + ctx.method.method + '#'
            : null;
        var layout = createLayout();
        var topology = null;
        var picked = null;
        var closed = false;
        var scheduled = false;

        var root = el('div', 'bowire-topo');
        var bar = el('div', 'bowire-topo-bar');
        var summary = el('span', 'bowire-topo-summary');
        bar.appendChild(summary);
        var stage = el('div', 'bowire-topo-stage');
        var graph = svg('svg', {
            class: 'bowire-topo-graph',
            viewBox: '0 0 ' + WIDTH + ' ' + HEIGHT,
            preserveAspectRatio: 'xMidYMid meet',
            role: 'img'
        });
        var resize = typeof ResizeObserver === 'function' ? new ResizeObserver(function () { schedule(); }) : null;
        if (resize) resize.observe(stage);
        stage.appendChild(graph);
        var empty = el('div', 'bowire-topo-empty', t('topology.empty'));
        stage.appendChild(empty);
        var panel = el('div', 'bowire-topo-panel');
        panel.hidden = true;
        root.appendChild(bar);
        root.appendChild(stage);
        root.appendChild(panel);
        container.appendChild(root);

        function schedule() {
            if (scheduled || closed) return;
            scheduled = true;
            requestAnimationFrame(function () {
                scheduled = false;
                if (!closed) draw();
            });
        }

        function draw() {
            graph.textContent = '';
            if (!topology || topology.nodes.length === 0) {
                empty.hidden = false;
                summary.textContent = '';
                panel.hidden = true;
                return;
            }
            empty.hidden = true;
            var s = summaryOf(topology);
            var parts = [t('topology.nodes', { count: s.nodes })];
            if (s.bad > 0) parts.push(t('topology.bad', { count: s.bad }));
            if (s.warn > 0) parts.push(t('topology.warn', { count: s.warn }));
            if (s.badEdges > 0) parts.push(t('topology.badEdges', { count: s.badEdges }));
            summary.textContent = parts.join(' · ');   // i18n-exempt: the separator between parts
            summary.classList.toggle('has-bad', s.bad > 0 || s.badEdges > 0);

            var width = stage.clientWidth || WIDTH;
            var height = stage.clientHeight || HEIGHT;
            graph.setAttribute('viewBox', '0 0 ' + width + ' ' + height);
            var positions = layout.place(topology.nodes, width, height);
            var edgeLayer = svg('g', { class: 'bowire-topo-edges' });
            topology.edges.forEach(function (e) {
                var a = positions[e.from];
                var b = positions[e.to];
                if (!a || !b) return;
                var line = svg('line', {
                    x1: a.x, y1: a.y, x2: b.x, y2: b.y,
                    class: 'bowire-topo-edge is-' + e.health,
                    'data-from': e.from,
                    'data-to': e.to
                });
                var title = svg('title', {});
                title.textContent = e.from + ' → ' + e.to + (e.status ? ' · ' + e.status : '') + (e.label ? ' · ' + e.label : '');   // i18n-exempt: ids and the plugin's words
                line.appendChild(title);
                edgeLayer.appendChild(line);
            });
            graph.appendChild(edgeLayer);

            var nodeLayer = svg('g', { class: 'bowire-topo-nodes' });
            topology.nodes.forEach(function (n) {
                var p = positions[n.id];
                var g = svg('g', {
                    class: 'bowire-topo-node is-' + n.health + (picked === n.id ? ' is-picked' : ''),
                    transform: 'translate(' + p.x + ',' + p.y + ')',
                    tabindex: '0',
                    role: 'button',
                    'data-node-id': n.id
                });
                g.appendChild(svg('circle', { r: RADIUS, class: 'bowire-topo-dot' }));
                if (n.health === 'bad') {
                    g.appendChild(svg('line', { x1: -6, y1: -6, x2: 6, y2: 6, class: 'bowire-topo-cross' }));
                    g.appendChild(svg('line', { x1: -6, y1: 6, x2: 6, y2: -6, class: 'bowire-topo-cross' }));
                }
                var label = svg('text', { y: RADIUS + 14, class: 'bowire-topo-label', 'text-anchor': 'middle' });
                label.textContent = n.label.length > 28 ? '…' + n.label.substring(n.label.length - 27) : n.label;   // i18n-exempt: an ellipsis on a node's name
                g.appendChild(label);
                var meta = [n.status].concat(n.roles).filter(Boolean).join(' · ');   // i18n-exempt: the separator between the plugin's words
                if (meta) {
                    var sub = svg('text', { y: RADIUS + 27, class: 'bowire-topo-sub', 'text-anchor': 'middle' });
                    sub.textContent = meta;
                    g.appendChild(sub);
                }
                var title = svg('title', {});
                title.textContent = n.id;
                g.appendChild(title);
                g.addEventListener('click', function () { pick(n.id); });
                g.addEventListener('keydown', function (ev) {
                    if (ev.key === 'Enter' || ev.key === ' ') { ev.preventDefault(); pick(n.id); }
                });
                nodeLayer.appendChild(g);
            });
            graph.appendChild(nodeLayer);
            renderPanel();
        }

        function pick(id) {
            picked = picked === id ? null : id;
            draw();
        }

        function renderPanel() {
            var node = picked && topology && topology.byId[picked];
            panel.textContent = '';
            if (!node) { panel.hidden = true; picked = null; return; }
            panel.hidden = false;
            var head = el('div', 'bowire-topo-panel-head');
            head.appendChild(el('span', 'bowire-topo-health is-' + node.health));
            head.appendChild(el('strong', null, node.label));
            if (node.status) head.appendChild(el('span', 'bowire-topo-status', node.status));
            var close = el('button', 'bowire-topo-close', '×');   // i18n-exempt: a close glyph
            close.type = 'button';
            close.title = t('topology.close');
            close.addEventListener('click', function () { pick(node.id); });
            head.appendChild(close);
            panel.appendChild(head);
            if (node.label !== node.id) panel.appendChild(el('div', 'bowire-topo-id', node.id));
            if (node.roles.length > 0) {
                var roles = el('div', 'bowire-topo-roles');
                node.roles.forEach(function (r) { roles.appendChild(el('span', 'bowire-topo-role', r)); });
                panel.appendChild(roles);
            }
            if (node.detail) panel.appendChild(el('div', 'bowire-topo-detail', node.detail));
            if (node.actions.length > 0) {
                var actions = el('div', 'bowire-topo-actions');
                var open = ctx && ctx.workbench && typeof ctx.workbench.open === 'function' ? ctx.workbench.open : null;
                node.actions.forEach(function (a) {
                    var b = el('button', 'bowire-topo-action', a.label || (a.service + '/' + a.method));
                    b.type = 'button';
                    b.title = t('topology.actionTitle', { method: a.service + '/' + a.method });
                    b.disabled = !open;
                    b.addEventListener('click', function () {
                        open({ protocol: a.protocol || undefined, service: a.service, method: a.method, body: a.body });
                    });
                    actions.appendChild(b);
                });
                panel.appendChild(actions);
            }
        }

        (async function () {
            try {
                for await (var frame of ctx.frames$) {
                    if (closed) return;
                    if (own && frame && typeof frame.id === 'string' && frame.id.indexOf(own) !== 0) continue;
                    var next = normalize(resolvePath(payloadOf(frame), path));
                    if (!next) continue;
                    topology = next;
                    schedule();
                }
            } catch (e) {
                if (!closed) console.error('[bowire-topology] stream loop ended:', e);   // i18n-exempt: a console line for developers
            }
        })();

        draw();

        return function () {
            closed = true;
            if (resize) resize.disconnect();
            root.remove();
        };
    }

    window.__bowireTopology = {
        normalize: normalize,
        healthOf: healthOf,
        pathOf: pathOf,
        createLayout: createLayout,
        summaryOf: summaryOf,
        resolvePath: resolvePath
    };

    var framework = window.BowireExtensions || window.__bowireExtFramework;
    if (!framework || typeof framework.register !== 'function') {
        console.warn('[bowire-topology] extension framework not present; skipping registration');   // i18n-exempt: a console line for developers
        return;
    }
    framework.register({
        id: 'kuestenlogik.topology',
        bowireApi: '1.x',
        kind: KIND,
        viewer: {
            get label() { return t('topology.label'); },
            icon: 'share-2',
            selectionMode: 'single',
            defaultLayout: 'split-horizontal',
            mount: mount
        }
    });
})();
