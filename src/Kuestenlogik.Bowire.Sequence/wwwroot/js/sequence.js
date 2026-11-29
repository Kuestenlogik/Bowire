// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0
//
// The sequence view (#1048): a stream drawn as lifelines, one per party, and
// an arrow per frame from its sender to its recipient. A request and its
// reply are paired through the frames' correlation, and the reply shows the
// time between them. Parties can be hidden, rows zoomed, the view paused
// while the stream runs on; only the rows in sight are drawn, so a long
// stream stays responsive.
//
// Which fields name the parties comes from the frame semantics: the frames
// carry `message.sender` and `message.recipient` (and, where they have them,
// `message.correlation`, `message.role` and `timeseries.timestamp`), marked
// by a plugin, the built-in detector or the user.
(function () {
    'use strict';

    var KIND = 'message.exchange';
    var SENDER = 'message.sender';
    var RECIPIENT = 'message.recipient';
    var CORRELATION = 'message.correlation';
    var ROLE = 'message.role';
    var TIMESTAMP = 'timeseries.timestamp';

    // How many messages the view keeps; older ones fall off the top. A
    // setting (ctx.prefs) overrides it.
    var DEFAULT_MAX_EVENTS = 20000;
    var ROW_HEIGHTS = [18, 24, 32, 44];
    var LANE_MIN = 120;
    var TIME_COLUMN = 72;
    var OVERSCAN = 8;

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

    /** A name to show for a party: an actor path from its root, else the last two segments. */
    function shortParty(party) {
        var s = String(party);
        var scheme = s.indexOf('://');
        if (scheme > 0) {
            var slash = s.indexOf('/', scheme + 3);
            if (slash > 0) s = s.substring(slash);
        }
        var parts = s.split('/').filter(function (p) { return p.length > 0; });
        if (parts.length > 2) return '…/' + parts.slice(-2).join('/');
        return s || String(party);
    }

    /** A label for the message: its type's simple name where the frame names one. */
    function labelOf(parent) {
        if (!parent || typeof parent !== 'object') return '';
        var keys = Object.keys(parent);
        for (var i = 0; i < keys.length; i++) {
            if (/^(message)?type$/i.test(keys[i]) && typeof parent[keys[i]] === 'string') {
                var type = parent[keys[i]];
                var cut = Math.max(type.lastIndexOf('.'), type.lastIndexOf('+'));
                return cut >= 0 ? type.substring(cut + 1) : type;
            }
        }
        return '';
    }

    function parentPathOf(path) {
        var cut = Math.max(path.lastIndexOf('.'), path.lastIndexOf('['));
        return cut > 0 ? path.substring(0, cut) : '$';
    }

    function timeOf(value, fallback) {
        if (typeof value === 'number' && isFinite(value)) {
            // Epoch seconds or milliseconds.
            return value < 1e12 ? value * 1000 : value;
        }
        if (typeof value === 'string') {
            var ms = Date.parse(value);
            if (!isNaN(ms)) {
                // Sub-millisecond digits Date.parse drops, kept for ordering.
                var frac = /\.(\d{4,})/.exec(value);
                if (frac) ms += Number('0.' + frac[1].substring(3));
                return ms;
            }
        }
        return fallback;
    }

    /**
     * The view's model: the events in arrival order, the parties in order of
     * first appearance, requests paired with replies.
     */
    function createModel(interpretations, options) {
        var paths = interpretations || {};
        var max = (options && options.maxEvents) || DEFAULT_MAX_EVENTS;
        var events = [];
        var parties = [];
        var partyIndex = Object.create(null);
        var hidden = Object.create(null);
        var openRequests = Object.create(null);   // correlation → request event
        var first = null;

        function party(name) {
            if (!(name in partyIndex)) {
                partyIndex[name] = parties.length;
                parties.push(name);
            }
            return name;
        }

        function add(frame) {
            var root = payloadOf(frame);
            if (!root) return null;
            var sender = resolvePath(root, paths[SENDER]);
            var recipient = resolvePath(root, paths[RECIPIENT]);
            if (typeof sender !== 'string' || typeof recipient !== 'string' || !sender || !recipient) return null;

            var received = frame && typeof frame._clientReceivedAtMs === 'number' ? frame._clientReceivedAtMs : Date.now();
            var at = paths[TIMESTAMP] ? timeOf(resolvePath(root, paths[TIMESTAMP]), received) : received;
            if (first === null) first = at;
            var correlation = paths[CORRELATION] ? resolvePath(root, paths[CORRELATION]) : undefined;
            var role = paths[ROLE] ? String(resolvePath(root, paths[ROLE]) || '').toLowerCase() : '';

            var event = {
                id: frame && frame.id != null ? String(frame.id) : null,
                sender: party(sender),
                recipient: party(recipient),
                at: at,
                label: labelOf(resolvePath(root, parentPathOf(paths[SENDER]))),
                correlation: (typeof correlation === 'string' && correlation) ? correlation : null,
                role: null,
                replyTo: null,
                latencyMs: null
            };

            if (event.correlation) {
                var request = openRequests[event.correlation];
                // `ask` is Akka's name for the request side of an ask.
                var isRequest = role === 'request' || role === 'ask';
                var isReply = role === 'reply' || role === 'response' || (!isRequest && request);
                if (isReply && request) {
                    event.role = 'reply';
                    event.replyTo = request;
                    event.latencyMs = Math.max(0, event.at - request.at);
                    request.answered = true;
                } else if (!isReply) {
                    event.role = 'request';
                    openRequests[event.correlation] = event;
                } else {
                    event.role = 'reply';   // its request fell outside what the view has seen
                }
            }

            events.push(event);
            if (events.length > max) {
                var dropped = events.shift();
                if (dropped.role === 'request' && openRequests[dropped.correlation] === dropped) {
                    delete openRequests[dropped.correlation];
                }
            }
            return event;
        }

        function visibleParties() {
            return parties.filter(function (p) { return !hidden[p]; });
        }

        function visibleEvents() {
            return events.filter(function (e) { return !hidden[e.sender] && !hidden[e.recipient]; });
        }

        return {
            add: add,
            events: function () { return events; },
            parties: function () { return parties.slice(); },
            visibleParties: visibleParties,
            visibleEvents: visibleEvents,
            isHidden: function (p) { return !!hidden[p]; },
            setHidden: function (p, on) { if (on) hidden[p] = true; else delete hidden[p]; },
            startedAt: function () { return first; }
        };
    }

    /** The rows to draw for a scroll position: those in sight, plus a few either side. */
    function visibleRange(count, scrollTop, viewportHeight, rowHeight) {
        if (count <= 0 || rowHeight <= 0) return { from: 0, to: 0 };
        var from = Math.max(0, Math.floor(scrollTop / rowHeight) - OVERSCAN);
        var to = Math.min(count, Math.ceil((scrollTop + viewportHeight) / rowHeight) + OVERSCAN);
        return { from: from, to: Math.max(from, to) };
    }

    function formatOffset(ms) {
        if (!isFinite(ms)) return '';
        if (ms < 1000) return '+' + Math.round(ms) + ' ms';   // i18n-exempt: a unit
        if (ms < 60000) return '+' + (ms / 1000).toFixed(ms < 10000 ? 2 : 1) + ' s';   // i18n-exempt: a unit
        var m = Math.floor(ms / 60000);
        return '+' + m + ':' + String(Math.floor((ms % 60000) / 1000)).padStart(2, '0');
    }

    function formatLatency(ms) {
        if (ms < 1) return ms.toFixed(2) + ' ms';   // i18n-exempt: a unit
        if (ms < 1000) return Math.round(ms) + ' ms';   // i18n-exempt: a unit
        return (ms / 1000).toFixed(2) + ' s';   // i18n-exempt: a unit
    }

    // ---- view -------------------------------------------------------------

    var SVG_NS = 'http://www.w3.org/2000/svg';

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
        var prefs = (ctx && ctx.prefs && (ctx.prefs.method || ctx.prefs)) || { get: function (k, f) { return f; }, set: function () {} };
        var maxEvents = Number(prefs.get('maxEvents', DEFAULT_MAX_EVENTS)) || DEFAULT_MAX_EVENTS;
        var model = createModel(ctx && ctx.interpretations, { maxEvents: maxEvents });
        var own = ctx && ctx.method && ctx.method.service && ctx.method.method
            ? ctx.method.service + '/' + ctx.method.method + '#'
            : null;

        var zoom = Math.min(ROW_HEIGHTS.length - 1, Math.max(0, Number(prefs.get('zoom', 1)) || 0));
        var paused = false;
        var follow = true;
        var selected = new Set();
        var closed = false;
        var scheduled = false;

        var root = el('div', 'bowire-seq');
        var bar = el('div', 'bowire-seq-bar');
        var pauseBtn = el('button', 'bowire-seq-btn');
        pauseBtn.type = 'button';
        var zoomOut = el('button', 'bowire-seq-btn', '−');
        zoomOut.type = 'button';
        zoomOut.title = t('sequence.zoomOut');
        var zoomIn = el('button', 'bowire-seq-btn', '+');
        zoomIn.type = 'button';
        zoomIn.title = t('sequence.zoomIn');
        var count = el('span', 'bowire-seq-count');
        var chips = el('div', 'bowire-seq-parties');
        bar.appendChild(pauseBtn);
        bar.appendChild(zoomOut);
        bar.appendChild(zoomIn);
        bar.appendChild(count);
        bar.appendChild(chips);

        var head = el('div', 'bowire-seq-head');
        var scroller = el('div', 'bowire-seq-scroll');
        var canvas = el('div', 'bowire-seq-canvas');
        var rows = svg('svg', { class: 'bowire-seq-rows' });
        canvas.appendChild(rows);
        scroller.appendChild(canvas);
        var empty = el('div', 'bowire-seq-empty', t('sequence.empty'));
        root.appendChild(bar);
        root.appendChild(head);
        root.appendChild(scroller);
        root.appendChild(empty);
        container.appendChild(root);

        function rowHeight() { return ROW_HEIGHTS[zoom]; }

        function laneWidth(n) {
            var width = Math.max(0, scroller.clientWidth - TIME_COLUMN - 16);
            return Math.max(LANE_MIN, n > 0 ? Math.floor(width / n) : LANE_MIN);
        }

        function updateBar() {
            pauseBtn.textContent = paused ? t('sequence.resume') : t('sequence.pause');
            pauseBtn.classList.toggle('is-on', paused);
            count.textContent = t('sequence.count', { count: model.events().length, parties: model.parties().length });
            zoomOut.disabled = zoom === 0;
            zoomIn.disabled = zoom === ROW_HEIGHTS.length - 1;
        }

        function renderChips() {
            chips.textContent = '';
            model.parties().forEach(function (p) {
                var chip = el('button', 'bowire-seq-chip' + (model.isHidden(p) ? ' is-off' : ''), shortParty(p));
                chip.type = 'button';
                chip.title = p + ' — ' + t(model.isHidden(p) ? 'sequence.showParty' : 'sequence.hideParty');
                chip.addEventListener('click', function () {
                    model.setHidden(p, !model.isHidden(p));
                    renderChips();
                    draw();
                });
                chips.appendChild(chip);
            });
        }

        function draw() {
            scheduled = false;
            if (closed) return;
            updateBar();
            var lanes = model.visibleParties();
            var list = model.visibleEvents();
            empty.hidden = model.events().length > 0;
            var lw = laneWidth(lanes.length);
            var rh = rowHeight();
            var width = TIME_COLUMN + lanes.length * lw;
            var height = list.length * rh;
            var x = Object.create(null);
            lanes.forEach(function (p, i) { x[p] = TIME_COLUMN + i * lw + lw / 2; });

            // The heads, kept in line with the rows while scrolling sideways.
            head.textContent = '';
            head.style.width = width + 'px';
            head.style.transform = 'translateX(' + (-scroller.scrollLeft) + 'px)';   // i18n-exempt: a CSS transform
            lanes.forEach(function (p) {
                var h = el('div', 'bowire-seq-lane-head', shortParty(p));
                h.title = p;
                h.style.left = (x[p] - lw / 2) + 'px';
                h.style.width = lw + 'px';
                head.appendChild(h);
            });

            canvas.style.width = width + 'px';
            canvas.style.height = height + 'px';
            rows.setAttribute('width', width);
            rows.setAttribute('height', height);
            rows.textContent = '';

            if (follow && !paused) scroller.scrollTop = scroller.scrollHeight;
            var range = visibleRange(list.length, scroller.scrollTop, scroller.clientHeight, rh);

            var top = range.from * rh;
            var bottom = range.to * rh;
            lanes.forEach(function (p) {
                rows.appendChild(svg('line', { class: 'bowire-seq-lifeline', x1: x[p], x2: x[p], y1: top, y2: bottom }));
            });

            var start = model.startedAt();
            for (var i = range.from; i < range.to; i++) {
                var e = list[i];
                var y = i * rh + rh / 2;
                var g = svg('g', {
                    class: 'bowire-seq-msg'
                        + (e.role === 'reply' ? ' is-reply' : '')
                        + (/deadletters/i.test(e.recipient) ? ' is-dead' : '')
                        + (e.id && selected.has(e.id) ? ' is-selected' : '')
                });
                var time = svg('text', { class: 'bowire-seq-time', x: TIME_COLUMN - 8, y: y + 4, 'text-anchor': 'end' });
                time.textContent = formatOffset(e.at - start);
                g.appendChild(time);

                var x1 = x[e.sender];
                var x2 = x[e.recipient];
                var label = e.label + (e.latencyMs !== null ? '  ↩ ' + formatLatency(e.latencyMs) : '');
                if (x1 === x2) {
                    // A message to itself: a small loop on its lifeline.
                    var w = Math.min(28, lw / 3);
                    g.appendChild(svg('path', {
                        class: 'bowire-seq-arrow',
                        d: 'M' + x1 + ' ' + (y - rh / 4) + ' h' + w + ' v' + (rh / 2) + ' h' + (-w + 6),
                        'marker-end': 'url(#bowire-seq-head)'
                    }));
                    var selfText = svg('text', { class: 'bowire-seq-label', x: x1 + w + 4, y: y + 4 });
                    selfText.textContent = label;
                    g.appendChild(selfText);
                } else {
                    var dir = x2 > x1 ? 1 : -1;
                    g.appendChild(svg('line', {
                        class: 'bowire-seq-arrow', x1: x1, y1: y, x2: x2 - dir * 4, y2: y,
                        'marker-end': 'url(#bowire-seq-head)'
                    }));
                    var text = svg('text', { class: 'bowire-seq-label', x: (x1 + x2) / 2, y: y - 4, 'text-anchor': 'middle' });
                    text.textContent = label;
                    g.appendChild(text);
                }
                var tip = svg('title', {});
                tip.textContent = e.sender + ' → ' + e.recipient
                    + (e.label ? '\n' + e.label : '')
                    + (e.correlation ? '\n' + t('sequence.correlation') + ': ' + e.correlation : '')
                    + (e.latencyMs !== null ? '\n' + t('sequence.latency') + ': ' + formatLatency(e.latencyMs) : '');
                g.appendChild(tip);
                rows.appendChild(g);
            }

            var defs = svg('defs', {});
            var marker = svg('marker', { id: 'bowire-seq-head', viewBox: '0 0 8 8', refX: 7, refY: 4, markerWidth: 7, markerHeight: 7, orient: 'auto-start-reverse' });
            marker.appendChild(svg('path', { d: 'M0 0 L8 4 L0 8 z', class: 'bowire-seq-arrowhead' }));
            defs.appendChild(marker);
            rows.insertBefore(defs, rows.firstChild);
        }

        // One draw per frame, however many messages came in it.
        function schedule() {
            if (scheduled || closed) return;
            scheduled = true;
            requestAnimationFrame(draw);
        }

        pauseBtn.addEventListener('click', function () {
            paused = !paused;
            if (!paused) follow = true;
            schedule();
        });
        zoomOut.addEventListener('click', function () { zoom = Math.max(0, zoom - 1); prefs.set('zoom', zoom); schedule(); });
        zoomIn.addEventListener('click', function () { zoom = Math.min(ROW_HEIGHTS.length - 1, zoom + 1); prefs.set('zoom', zoom); schedule(); });
        scroller.addEventListener('scroll', function () {
            // Scrolled away from the end: stop following; back at the end: follow again.
            follow = scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight < rowHeight();
            schedule();
        });
        var unResize = ctx && ctx.viewport && typeof ctx.viewport.on === 'function'
            ? ctx.viewport.on('resize', schedule)
            : null;

        var knownParties = 0;
        (async function () {
            try {
                for await (var frame of ctx.frames$) {
                    if (closed) return;
                    if (own && frame && typeof frame.id === 'string' && frame.id.indexOf(own) !== 0) continue;
                    if (!model.add(frame)) continue;
                    if (model.parties().length !== knownParties) {
                        knownParties = model.parties().length;
                        renderChips();
                    }
                    if (paused) { updateBar(); continue; }
                    schedule();
                }
            } catch (e) {
                if (!closed) console.error('[bowire-sequence] stream loop ended:', e);   // i18n-exempt: a console line for developers
            }
        })();

        if (ctx && ctx.selection$) {
            (async function () {
                try {
                    for await (var snap of ctx.selection$) {
                        if (closed) return;
                        selected = new Set((snap && snap.selectedFrameIds) || []);
                        schedule();
                    }
                } catch (e) {
                    // Unmounted.
                }
            })();
        }

        updateBar();
        schedule();

        return function () {
            closed = true;
            if (typeof unResize === 'function') unResize();
            root.remove();
        };
    }

    window.__bowireSequence = {
        createModel: createModel,
        resolvePath: resolvePath,
        shortParty: shortParty,
        visibleRange: visibleRange,
        formatOffset: formatOffset
    };

    var framework = window.BowireExtensions || window.__bowireExtFramework;
    if (!framework || typeof framework.register !== 'function') {
        console.warn('[bowire-sequence] extension framework not present; skipping registration');   // i18n-exempt: a console line for developers
        return;
    }
    framework.register({
        id: 'kuestenlogik.sequence',
        bowireApi: '1.x',
        kind: KIND,
        pairing: {
            required: [SENDER, RECIPIENT],
            optional: [CORRELATION, ROLE, TIMESTAMP],
            scope: 'same-parent'
        },
        viewer: {
            get label() { return t('sequence.label'); },
            icon: 'git-commit',
            selectionMode: 'multi',
            defaultLayout: 'split-horizontal',
            mount: mount
        }
    });
})();
