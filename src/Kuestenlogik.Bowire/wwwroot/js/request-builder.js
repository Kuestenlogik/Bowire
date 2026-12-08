// @generated
// request-builder.js — Hoppscotch-style single-line request bar (#289).
//
// Drops a NEW workbench mode that re-skins the freeform request
// builder into the canonical Hoppscotch layout:
//
//   [METHOD ▾] [URL ____________________________________] [Senden ▾]
//   ──────────────────────────────────────────────────────────────
//   Parameter (n) | Body | Header (m) | Auth | Pre-script | Post-script | Variables
//   ──────────────────────────────────────────────────────────────
//   <tab body — key/value table or editor>
//   ──────────────────────────────────────────────────────────────
//   <response pane>
//
// State shape extension. A freeformRequest gains a request-builder-mode marker
// (`_requestBuilder: true`) and a few extra fields stored under `_requestBuilder` so the
// classic freeform path keeps working untouched:
//
//   freeformRequest._requestBuilder = {
//       activeTab: 'parameter' | 'body' | 'header' | 'auth' | 'pre' | 'post' | 'vars',
//       params:   [{ key, value, description, enabled }, ...],
//       headers:  [{ key, value, description, enabled }, ...],
//       bodyMode: 'json' | 'form' | 'raw' | 'binary',
//       preScript:  '',
//       postScript: '',
//       authKind:   'none' | 'bearer' | 'basic' | 'apikey',
//       authData:   {}     // shape depends on authKind
//   }
//
// fr.method holds the HTTP verb (GET/POST/PUT/PATCH/DELETE/HEAD/OPTIONS).
// fr.serverUrl holds the FULL URL the user typed.
// fr.body holds the raw body when bodyMode === 'json' | 'raw'.
//
// This fragment is concatenated INSIDE the prologue's IIFE — every
// declaration below lives in module-shared scope. Init order: must be
// AFTER scripts.js (so the script runtime is available) and BEFORE
// render-main.js (so render() sees these helpers).

    // ---- Constants ----
    var HOPP_METHODS = ['GET', 'POST', 'PUT', 'PATCH', 'DELETE', 'HEAD', 'OPTIONS'];
    // Always-present tail tabs shared across every protocol.
    var RB_COMMON_TAIL_TABS = [
        { id: 'auth', labelKey: 'rb.tab.auth' },
        { id: 'pre',  labelKey: 'rb.tab.pre' },
        { id: 'post', labelKey: 'rb.tab.post' },
        { id: 'vars', labelKey: 'rb.tab.vars' }
    ];
    // A tab entry carries either a catalogue key (Bowire's own tab names)
    // or a literal label (a protocol's, like JSON or QoS). The lists live
    // partly in module constants evaluated at load and partly in subTabs()
    // functions evaluated at render, so resolving here covers both.
    function rbLabel(entry) {
        return entry.labelKey ? t(entry.labelKey) : entry.label;
    }

    var HOPP_BODY_MODES = [
        { id: 'json',   label: 'JSON' },
        { id: 'form',   labelKey: 'rb.body.form' },
        { id: 'raw',    labelKey: 'rb.body.raw' },
        { id: 'binary', labelKey: 'rb.body.binary' }
    ];
    var HOPP_AUTH_KINDS = [
        { id: 'none',   labelKey: 'rb.auth.none' },
        { id: 'bearer', label: 'Bearer Token' },  // i18n-exempt: the name of an authentication scheme; somebody searching for one searches for that name
        { id: 'basic',  label: 'Basic Auth' },  // i18n-exempt: the name of an authentication scheme; somebody searching for one searches for that name
        { id: 'apikey', label: 'API Key' }  // i18n-exempt: the name of an authentication scheme; somebody searching for one searches for that name
    ];

    // ---- #291 — Protocol registry (rbLayouts) ----
    //
    // Each protocol contributes a layout descriptor via rbLayouts[id]:
    //   {
    //     id, label, icon?,
    //     defaults: () => Object,       // initial _requestBuilder.byProtocol[id] blob
    //     secondControl?: (fr) => Node, // optional control between Protocol ▾ and URL
    //     subTabs:    (fr) => [{ id, label, badge? }],
    //     renderTab:  (fr, tabId) => Node,
    //     executeLabel: (fr) => string,
    //     execute:    (fr) => Promise<void>,
    //     urlPlaceholderKey?: string,
    //     supportsHistory?: boolean      // default true
    //   }
    //
    // REST is registered below as the canonical descriptor. Subsequent
    // protocols (gRPC / MQTT / WS / SSE / GraphQL / MCP) plug in here.
    // The bar consumes the registry generically — there is no
    // per-protocol branching in the bar render path itself.
    var rbLayouts = {};
    function registerRequestBuilderLayout(layout) {
        if (!layout || !layout.id) return;
        rbLayouts[layout.id] = layout;
    }

    // Convenience alias matching the ticket's naming (`hoppBarLayout()`
    // → `requestBuilderLayout()` post-rename). Plugin authors can call
    // either; both push into the same registry.
    function requestBuilderLayout(layout) { registerRequestBuilderLayout(layout); }

    // Returns the layout descriptor for the request-builder's currently
    // selected protocol (defaults to REST if the slot is unset or the
    // requested protocol hasn't registered a layout yet — handy for
    // graceful degradation when a plugin failed to load).
    function rbActiveLayout(fr) {
        var pid = (fr && fr._requestBuilder && fr._requestBuilder.protocol) || 'rest';
        return rbLayouts[pid] || rbLayouts.rest;
    }

    // Open/close state for the method dropdown + the Senden split caret.
    var rbMethodMenuOpen = false;
    var rbProtocolMenuOpen = false;
    var rbSendMenuOpen = false;

    // ---- #291 — Long-lived connection state (MQTT / WebSocket / SSE) ----
    //
    // Streaming protocols don't fit the request/response /api/invoke
    // shape used by REST/gRPC/MCP/GraphQL — they hold a connection
    // open and the response pane shows an incoming-frame log. This
    // module-scope blob carries the live socket / EventSource handle
    // and the captured frame list across renders. Cleared on protocol
    // switch + on explicit disconnect.
    var rbConnState = {
        // WebSocket
        wsSocket: null,
        wsState: 'idle',           // 'idle' | 'connecting' | 'open' | 'closing' | 'closed'
        wsFrames: [],              // [{ dir: 'recv'|'send'|'open'|'close'|'error', data, ts }]
        // MQTT (subscribe stream via SSE under the hood)
        mqttSubscribed: false,
        mqttSource: null,
        mqttFrames: [],
        // SSE
        sseSource: null,
        sseEvents: [],             // [{ event, data, id, ts }]
        // GraphQL subscriptions (#292). Query and mutation stay on the
        // default request/response pane; only a subscription opens a
        // stream, so these stay null for the other two operations.
        gqlSubscribed: false,
        gqlSource: null,
        gqlEvents: []              // [{ data, ts, err }]
    };

    function rbConnReset() {
        try { if (rbConnState.wsSocket) rbConnState.wsSocket.close(); } catch (_) {}
        try { if (rbConnState.mqttSource) rbConnState.mqttSource.close(); } catch (_) {}
        try { if (rbConnState.sseSource) rbConnState.sseSource.close(); } catch (_) {}
        try { if (rbConnState.gqlSource) rbConnState.gqlSource.close(); } catch (_) {}
        rbConnState.wsSocket = null;
        rbConnState.wsState = 'idle';
        rbConnState.wsFrames = [];
        rbConnState.mqttSource = null;
        rbConnState.mqttSubscribed = false;
        rbConnState.mqttFrames = [];
        rbConnState.sseSource = null;
        rbConnState.sseEvents = [];
        rbConnState.gqlSource = null;
        rbConnState.gqlSubscribed = false;
        rbConnState.gqlEvents = [];
    }
    // #290 — history dropdown (clock icon, between URL input and the
    // send button cluster). Closed by default; toggled by the clock
    // button click. Closed by the outside-click handler at the bottom
    // of this file.
    var rbHistoryMenuOpen = false;

    // ---- #290 — Bar-history persistence ----
    //
    // History entries persist across reloads so an operator who
    // accidentally closed the tab (or refreshed) doesn't lose the
    // request shape they just iterated on. The buffer is capped so
    // the localStorage bucket can't grow unboundedly across long
    // sessions; oldest entries get evicted when the cap is hit.
    //
    // Round-trips through workspace export under `requestBuilderHistory` —
    // disk-mode workspaces serialise `[]`; browser-mode workspaces
    // serialise the live buffer.
    var RB_HISTORY_KEY = 'bowire_request_builder_history';
    var RB_HISTORY_CAP = 50;

    // Module-scope buffer mirrors the per-workspace localStorage entry.
    // Lazily hydrated via loadHoppHistory() on first read; mutations
    // round-trip through persistHoppHistory().
    var rbHistoryList = null;

    function loadHoppHistory() {
        if (Array.isArray(rbHistoryList)) return rbHistoryList;
        try {
            var raw = localStorage.getItem(wsKey(RB_HISTORY_KEY));
            rbHistoryList = raw ? JSON.parse(raw) : [];
            if (!Array.isArray(rbHistoryList)) rbHistoryList = [];
        } catch (_) {
            rbHistoryList = [];
        }
        return rbHistoryList;
    }

    function persistHoppHistory() {
        try {
            localStorage.setItem(wsKey(RB_HISTORY_KEY),
                JSON.stringify(rbHistoryList || []));
        } catch (e) {
            // Quota-exhaustion is the realistic failure here — non-fatal,
            // history is a convenience, not project content.
            console.warn('[bowire] failed to persist request-builder history', e);
        }
    }

    function _makeHoppHistoryId() {
        return 'hh_' + Math.random().toString(36).slice(2, 10);
    }

    // Snapshot the bar's current state into a history entry. Called
    // from executeHoppRequest() after the wire result lands. The
    // response body is intentionally NOT captured — it can be huge
    // and balloon localStorage; only the request shape + status code
    // + duration are kept so the operator can see "did it work last
    // time?" without paying for re-storing the JSON payload.
    function pushHoppHistoryEntry(fr, outcome) {
        if (!fr) return;
        ensureHoppState(fr);
        loadHoppHistory();
        var entry = {
            id: _makeHoppHistoryId(),
            ts: Date.now(),
            // #291 — every history row carries the protocol it was sent
            // under so the dropdown can prefix the entry ([gRPC] svc/m,
            // [MQTT] topic/foo, …) and a restore re-hydrates the right
            // per-protocol scratch bag instead of silently dropping
            // gRPC-shaped values into a REST bar.
            protocol: fr._requestBuilder.protocol || 'rest',
            // Snapshot of the per-protocol scratch state. Lets a
            // restore round-trip the gRPC service/method picker, the
            // MQTT topic+QoS, the WS frame editor, &c. — without
            // history widening per-protocol.
            protoState: Object.assign({}, fr._requestBuilder.byProtocol
                && fr._requestBuilder.byProtocol[fr._requestBuilder.protocol || 'rest'] || {}),
            method: fr.method || 'GET',
            url: fr.serverUrl || '',
            params: (fr._requestBuilder.params || []).map(_cloneRow),
            headers: (fr._requestBuilder.headers || []).map(_cloneRow),
            body: fr.body || '',
            bodyMode: fr._requestBuilder.bodyMode || 'json',
            // formBody is its own KV table when bodyMode === 'form'.
            // Capture it too so a history-restore re-hydrates the
            // form rows without the operator having to retype them.
            formBody: Array.isArray(fr._requestBuilder.formBody)
                ? fr._requestBuilder.formBody.map(_cloneRow) : [],
            // Binary content is a transient File reference and CAN'T
            // be persisted — record the filename so the entry shows
            // it, but the operator has to re-pick on restore.
            binaryName: fr._requestBuilder.binaryName || '',
            authKind: fr._requestBuilder.authKind || 'none',
            authData: Object.assign({}, fr._requestBuilder.authData || {}),
            preScript: fr._requestBuilder.preScript || '',
            postScript: fr._requestBuilder.postScript || '',
            status: outcome && outcome.status != null ? outcome.status : null,
            durationMs: outcome && outcome.durationMs != null ? outcome.durationMs : null,
            ok: outcome ? !!outcome.ok : null
        };
        // Newest at index 0 — same as history-env.js's unshift pattern.
        rbHistoryList.unshift(entry);
        if (rbHistoryList.length > RB_HISTORY_CAP) {
            rbHistoryList.length = RB_HISTORY_CAP;
        }
        persistHoppHistory();
    }

    function _cloneRow(r) {
        return {
            key: r && r.key ? String(r.key) : '',
            value: r && r.value != null ? String(r.value) : '',
            description: r && r.description != null ? String(r.description) : '',
            enabled: !r || r.enabled !== false
        };
    }

    // Restore a history entry into the active request-builder request — fills the
    // bar but DOES NOT auto-execute. The operator clicks Execute when
    // they're ready; this matches Hoppscotch's own "load from history"
    // behaviour and avoids unintended re-fire of (potentially expensive
    // or destructive) requests.
    function restoreHoppHistoryEntry(entryId) {
        loadHoppHistory();
        var entry = rbHistoryList.find(function (e) { return e.id === entryId; });
        if (!entry) return;
        if (!freeformRequest || !isHoppRequest(freeformRequest)) {
            // No live request-builder request — start a fresh one then fill it.
            startHoppRequest({});
        }
        var fr = freeformRequest;
        ensureHoppState(fr);
        // #291 — restore the protocol slot first so subsequent KV
        // restores land into the correct per-protocol bag.
        if (entry.protocol && rbLayouts[entry.protocol]) {
            rbSetProtocol(fr, entry.protocol);
        }
        if (entry.protoState && typeof entry.protoState === 'object') {
            fr._requestBuilder.byProtocol[entry.protocol || 'rest'] = Object.assign(
                {}, fr._requestBuilder.byProtocol[entry.protocol || 'rest'] || {},
                entry.protoState
            );
        }
        fr.method = entry.method || 'GET';
        fr.serverUrl = entry.url || '';
        fr.body = entry.body || '';
        fr._requestBuilder.params  = (entry.params  || []).map(_cloneRow);
        fr._requestBuilder.headers = (entry.headers || []).map(_cloneRow);
        fr._requestBuilder.formBody = (entry.formBody || []).map(_cloneRow);
        fr._requestBuilder.bodyMode = entry.bodyMode || 'json';
        fr._requestBuilder.binaryName = entry.binaryName || '';
        // Binary File reference doesn't survive — clear so the renderer
        // shows the empty file picker, but keep the filename hint above
        // so the operator knows what to re-pick.
        fr._requestBuilder._binaryRef = null;
        fr._requestBuilder.authKind = entry.authKind || 'none';
        fr._requestBuilder.authData = Object.assign({}, entry.authData || {});
        fr._requestBuilder.preScript  = entry.preScript  || '';
        fr._requestBuilder.postScript = entry.postScript || '';
        rbHistoryMenuOpen = false;
        render();
    }

    function clearHoppHistory() {
        rbHistoryList = [];
        persistHoppHistory();
        rbHistoryMenuOpen = false;
        render();
    }

    // ---- Hopp-mode bootstrapping ----
    //
    // Used both by the empty-state "Just fire a request →" CTA and by
    // the Ctrl+L global keyboard shortcut. Replaces the classic
    // freeformRequest with one carrying the _requestBuilder marker so the
    // renderer picks up the new layout.
    function startHoppRequest(opts) {
        opts = opts || {};
        var pid = opts.protocol || 'rest';
        startFreeformRequest({
            protocol: pid,
            urlMode: 'inline',
            serverUrl: opts.url || ''
        });
        if (!freeformRequest) return;
        // Default to GET — operators land here for the "fire one"
        // case which is almost always a GET probe. (Per-protocol
        // descriptors below can pick a different default in their
        // defaults() factory; this slot lives on freeformRequest
        // itself for REST's HTTP verb compat.)
        freeformRequest.method = opts.method || 'GET';
        freeformRequest._requestBuilder = _newHoppState();
        freeformRequest._requestBuilder.protocol = pid;
        // Pick the first tab the destination layout exposes so the
        // operator doesn't land on a stale 'parameter' for a protocol
        // that doesn't have one.
        var layout = rbLayouts[pid];
        if (layout && typeof layout.subTabs === 'function') {
            var tabs = layout.subTabs(freeformRequest);
            if (tabs.length > 0) freeformRequest._requestBuilder.activeTab = tabs[0].id;
        }
        // If the workspace has no envs, seed a single 'scratch' set so
        // {{var}} substitution lands in a defined place rather than
        // silently no-oping. Quiet — only fire when there are zero
        // envs; the user's existing envs always win.
        try {
            if (typeof getEnvironments === 'function') {
                var envs = getEnvironments();
                if (!Array.isArray(envs) || envs.length === 0) {
                    if (typeof createEnvironment === 'function') {
                        var seeded = createEnvironment('scratch');
                        if (seeded && typeof setActiveEnvId === 'function') {
                            setActiveEnvId(seeded.id);
                        }
                    }
                }
            }
        } catch (_) { /* env helpers may not be loaded yet — silent fallback */ }
        render();
    }

    function _newHoppState() {
        return {
            // #291 — leftmost protocol selector. Defaults to REST so the
            // existing bar UX is preserved bit-for-bit on first paint.
            protocol: 'rest',
            activeTab: 'parameter',
            params: [],
            headers: [],
            bodyMode: 'json',
            preScript: '',
            postScript: '',
            authKind: 'none',
            authData: {},
            // #95 - per-request answer to "is this header set on?".
            // { [setId]: boolean }; absent means "whatever the set's
            // scope says", so a scope edit still reaches the request.
            headerSets: {},
            // Per-protocol scratch state. Switching protocols flips the
            // active surface but the previous one's edits stay parked
            // here so the operator can flip back without losing work.
            byProtocol: {}
        };
    }

    // Ensure the existing freeform request — whether opened classically
    // or freshly converted — has a populated _requestBuilder blob. Idempotent.
    function ensureHoppState(fr) {
        if (!fr) return;
        if (!fr._requestBuilder || typeof fr._requestBuilder !== 'object') {
            fr._requestBuilder = _newHoppState();
        }
        // #291 — Migration: requests created before the protocol picker
        // landed have no `.protocol` field; treat them as REST so the
        // current behaviour is preserved on existing in-flight bars.
        if (typeof fr._requestBuilder.protocol !== 'string') fr._requestBuilder.protocol = 'rest';
        if (!fr._requestBuilder.byProtocol || typeof fr._requestBuilder.byProtocol !== 'object') {
            fr._requestBuilder.byProtocol = {};
        }
        if (!Array.isArray(fr._requestBuilder.params))  fr._requestBuilder.params  = [];
        if (!Array.isArray(fr._requestBuilder.headers)) fr._requestBuilder.headers = [];
        if (typeof fr._requestBuilder.bodyMode !== 'string') fr._requestBuilder.bodyMode = 'json';
        if (typeof fr._requestBuilder.preScript !== 'string')  fr._requestBuilder.preScript  = '';
        if (typeof fr._requestBuilder.postScript !== 'string') fr._requestBuilder.postScript = '';
        if (typeof fr._requestBuilder.authKind !== 'string')   fr._requestBuilder.authKind   = 'none';
        if (!fr._requestBuilder.authData) fr._requestBuilder.authData = {};
        // Seed per-protocol scratch with the layout's declared defaults
        // on first touch, so the layout's renderTab / execute can rely
        // on a populated bag without each tab paying for null checks.
        var layout = rbActiveLayout(fr);
        if (layout && typeof layout.defaults === 'function') {
            var pid = layout.id;
            if (!fr._requestBuilder.byProtocol[pid] || typeof fr._requestBuilder.byProtocol[pid] !== 'object') {
                fr._requestBuilder.byProtocol[pid] = layout.defaults();
            }
        }
    }

    // Per-protocol scratch accessor. Returns the live bag for the active
    // protocol — mutating its keys persists through render() because
    // it's a direct slot under fr._requestBuilder.byProtocol.
    function rbProtoState(fr) {
        ensureHoppState(fr);
        var layout = rbActiveLayout(fr);
        var pid = layout ? layout.id : (fr._requestBuilder.protocol || 'rest');
        if (!fr._requestBuilder.byProtocol[pid]) {
            fr._requestBuilder.byProtocol[pid] = (layout && typeof layout.defaults === 'function')
                ? layout.defaults() : {};
        }
        return fr._requestBuilder.byProtocol[pid];
    }

    // Switch the active protocol on the bar. Re-seeds the scratch bag
    // for the destination protocol if it hasn't been touched yet, then
    // re-anchors activeTab to a tab the new layout actually offers
    // (otherwise a leftover 'body' from REST would render an empty
    // shell on a GraphQL bar that has no Body tab).
    function rbSetProtocol(fr, pid) {
        ensureHoppState(fr);
        if (!rbLayouts[pid]) return;
        fr._requestBuilder.protocol = pid;
        var layout = rbLayouts[pid];
        if (typeof layout.defaults === 'function' && !fr._requestBuilder.byProtocol[pid]) {
            fr._requestBuilder.byProtocol[pid] = layout.defaults();
        }
        // Reset to the first tab the new layout exposes so the user
        // doesn't see a blank body for a tab id that doesn't exist
        // anymore.
        var tabs = typeof layout.subTabs === 'function' ? layout.subTabs(fr) : [];
        if (tabs.length > 0) {
            var has = tabs.some(function (entry) { return entry.id === fr._requestBuilder.activeTab; });
            if (!has) fr._requestBuilder.activeTab = tabs[0].id;
        }
    }

    function isHoppRequest(fr) {
        return !!(fr && fr._requestBuilder);
    }

    // ---- KV-table helpers ----
    //
    // The Parameter + Header + (form) Body tabs all use the same shape:
    //   { key, value, description, enabled }
    // with an empty "add" row at the bottom. _activeKv() counts only
    // enabled rows with non-empty keys — drives the tab badge count.
    function _activeKvCount(rows) {
        if (!Array.isArray(rows)) return 0;
        var n = 0;
        for (var i = 0; i < rows.length; i++) {
            var r = rows[i];
            if (r && r.enabled !== false && r.key && r.key.trim()) n++;
        }
        return n;
    }
    function _kvToObject(rows) {
        var out = {};
        if (!Array.isArray(rows)) return out;
        for (var i = 0; i < rows.length; i++) {
            var r = rows[i];
            if (r && r.enabled !== false && r.key && r.key.trim()) {
                out[r.key.trim()] = String(r.value == null ? '' : r.value);
            }
        }
        return out;
    }

    // ---- URL composition ----
    //
    // For the Parameter tab to feed into the actual wire request we
    // merge it onto the base URL. Operators may also type ?foo=bar
    // directly in the URL field; both must coexist. Strategy: split
    // the base URL on '?', parse the existing query string into a Map,
    // overlay the Parameter rows (last-write-wins), then re-stringify.
    function _composeUrlWithParams(baseUrl, paramRows) {
        var url = String(baseUrl || '');
        var qIdx = url.indexOf('?');
        var hashIdx = url.indexOf('#');
        var head = qIdx >= 0 ? url.substring(0, qIdx) : (hashIdx >= 0 ? url.substring(0, hashIdx) : url);
        var existingQ = '';
        var hash = '';
        if (hashIdx >= 0) hash = url.substring(hashIdx);
        if (qIdx >= 0) {
            var qEnd = hashIdx >= 0 ? hashIdx : url.length;
            existingQ = url.substring(qIdx + 1, qEnd);
        }
        var pairs = [];
        if (existingQ) {
            existingQ.split('&').forEach(function (p) {
                if (!p) return;
                var eq = p.indexOf('=');
                if (eq < 0) pairs.push({ key: p, value: '' });
                else pairs.push({ key: p.substring(0, eq), value: p.substring(eq + 1) });
            });
        }
        if (Array.isArray(paramRows)) {
            paramRows.forEach(function (r) {
                if (!r || r.enabled === false) return;
                if (!r.key || !r.key.trim()) return;
                pairs.push({
                    key: encodeURIComponent(r.key.trim()),
                    value: encodeURIComponent(String(r.value == null ? '' : r.value))
                });
            });
        }
        if (pairs.length === 0) return head + hash;
        var q = pairs.map(function (p) {
            return p.value === '' ? p.key : p.key + '=' + p.value;
        }).join('&');
        return head + '?' + q + hash;
    }

    // ---- Variable highlighting in the URL ----
    //
    // Best-effort renderer that splits the URL string into a sequence
    // of plain segments and {{var}} chips. Each chip carries the
    // resolved value as the title so the operator sees the source on
    // hover (per the Acceptance bullet "Variables resolve inline …
    // with hover-tooltip showing source").
    function _renderHoppUrlOverlay(url) {
        var wrap = el('div', { className: 'bowire-request-builder-url-overlay' });
        if (!url) return wrap;
        var re = /\{\{([^}]+)\}\}/g;
        var lastIdx = 0;
        var m;
        while ((m = re.exec(url)) !== null) {
            if (m.index > lastIdx) {
                wrap.appendChild(el('span', {
                    className: 'bowire-request-builder-url-plain',
                    textContent: url.substring(lastIdx, m.index)
                }));
            }
            var raw = m[0];
            var name = m[1].trim();
            var resolved = '';
            try {
                if (typeof substituteVars === 'function') {
                    resolved = substituteVars(raw);
                }
            } catch (_) { /* keep raw — operator sees the typo */ }
            var unresolved = (resolved === raw);
            wrap.appendChild(el('span', {
                className: 'bowire-request-builder-url-var' + (unresolved ? ' is-unresolved' : ''),
                title: unresolved
                    ? '{{' + name + '}} — unresolved (no matching variable)'
                    : '{{' + name + '}} → ' + resolved,
                textContent: raw
            }));
            lastIdx = m.index + raw.length;
        }
        if (lastIdx < url.length) {
            wrap.appendChild(el('span', {
                className: 'bowire-request-builder-url-plain',
                textContent: url.substring(lastIdx)
            }));
        }
        return wrap;
    }

    // ---- Render: the REST method dropdown (used as REST's secondControl) ----
    function _renderRestMethodDropdown(fr) {
        var methodWrap = el('div', { className: 'bowire-request-builder-method-wrap' });
        var method = (fr.method || 'GET').toUpperCase();
        if (HOPP_METHODS.indexOf(method) < 0) method = 'GET';
        fr.method = method;
        var methodBtn = el('button', {
            type: 'button',
            // No stable `id` — see the "morphdom keyed-id salvage" note
            // at the head of _renderRequestBuilder. Query by class
            // instead when you need to reach for this button.
            className: 'bowire-request-builder-method-btn',
            'data-verb': method,
            'aria-haspopup': 'listbox',
            'aria-expanded': rbMethodMenuOpen ? 'true' : 'false',
            onClick: function (e) {
                e.stopPropagation();
                rbMethodMenuOpen = !rbMethodMenuOpen;
                render();
            }
        },
            el('span', { className: 'bowire-request-builder-method-label', textContent: method }),
            el('span', { className: 'bowire-request-builder-method-caret', innerHTML: svgIcon('chevronDown') })
        );
        methodWrap.appendChild(methodBtn);
        if (rbMethodMenuOpen) {
            var menu = el('div', {
                className: 'bowire-request-builder-method-menu',
                role: 'listbox',
                onClick: function (e) { e.stopPropagation(); }
            });
            HOPP_METHODS.forEach(function (m) {
                menu.appendChild(el('button', {
                    type: 'button',
                    className: 'bowire-request-builder-method-menu-item' + (m === method ? ' is-selected' : ''),
                    'data-verb': m,
                    role: 'option',
                    'aria-selected': m === method ? 'true' : 'false',
                    onClick: function () {
                        fr.method = m;
                        rbMethodMenuOpen = false;
                        render();
                    }
                },
                    el('span', { className: 'bowire-request-builder-method-chip', 'data-verb': m, textContent: m })
                ));
            });
            methodWrap.appendChild(menu);
        }
        return methodWrap;
    }

    // ---- Render: the protocol dropdown (leftmost control) ----
    //
    // Reads the registered rbLayouts and lets the operator switch the
    // active protocol. Filtered against isProtocolEnabled() so toggling
    // off a plugin in Settings → Plugins drops its option here too.
    function _renderProtocolDropdown(fr) {
        var wrap = el('div', { className: 'bowire-request-builder-protocol-wrap' });
        var active = rbActiveLayout(fr) || rbLayouts.rest;
        var btn = el('button', {
            type: 'button',
            // See id-free rationale in _renderRequestBuilder.
            className: 'bowire-request-builder-protocol-btn'
                + (rbProtocolMenuOpen ? ' is-open' : ''),
            'data-protocol': active ? active.id : 'rest',
            'aria-haspopup': 'listbox',
            'aria-expanded': rbProtocolMenuOpen ? 'true' : 'false',
            title: t('rb.protocolTitle'),
            onClick: function (e) {
                e.stopPropagation();
                rbProtocolMenuOpen = !rbProtocolMenuOpen;
                render();
            }
        },
            el('span', {
                className: 'bowire-request-builder-protocol-label',
                textContent: active ? active.label : 'REST'
            }),
            el('span', {
                className: 'bowire-request-builder-protocol-caret',
                innerHTML: svgIcon('chevronDown')
            })
        );
        wrap.appendChild(btn);
        if (rbProtocolMenuOpen) {
            var menu = el('div', {
                className: 'bowire-request-builder-protocol-menu',
                role: 'listbox',
                onClick: function (e) { e.stopPropagation(); }
            });
            // Sort: rest, grpc, mqtt, websocket, sse, graphql, mcp first
            // (familiar order), then anything else a plugin contributed
            // alphabetically. Keeps the menu predictable as plugins land.
            var canonical = ['rest', 'grpc', 'mqtt', 'websocket', 'sse', 'graphql', 'mcp'];
            var ids = Object.keys(rbLayouts).filter(function (id) {
                // Honour the per-plugin enable toggle when the helper
                // is available — keep all when it isn't (safe default).
                try {
                    if (typeof isProtocolEnabled === 'function') return isProtocolEnabled(id);
                } catch (_) {}
                return true;
            });
            ids.sort(function (a, b) {
                var ia = canonical.indexOf(a), ib = canonical.indexOf(b);
                if (ia >= 0 && ib >= 0) return ia - ib;
                if (ia >= 0) return -1;
                if (ib >= 0) return 1;
                return a.localeCompare(b);
            });
            ids.forEach(function (pid) {
                var layout = rbLayouts[pid];
                if (!layout) return;
                var isActive = active && active.id === pid;
                menu.appendChild(el('button', {
                    type: 'button',
                    className: 'bowire-request-builder-protocol-menu-item'
                        + (isActive ? ' is-selected' : ''),
                    'data-protocol': pid,
                    role: 'option',
                    'aria-selected': isActive ? 'true' : 'false',
                    onClick: function () {
                        rbSetProtocol(fr, pid);
                        rbProtocolMenuOpen = false;
                        render();
                    }
                },
                    el('span', {
                        className: 'bowire-request-builder-protocol-chip',
                        'data-protocol': pid,
                        textContent: layout.label
                    })
                ));
            });
            wrap.appendChild(menu);
        }
        return wrap;
    }

    // ---- Render: the request bar (protocol + 2nd-control + URL + send) ----
    //
    // Note on stable ids: none of the form controls in this bar carry an
    // `id`. Reason is a subtle morphdom-vs-Compose-tabs interaction (see
    // Issue #346, second-pass fix): the Compose rail wraps this bar in a
    // per-tab-id container so morphdom rebuilds the wrapper when the
    // operator switches or duplicates a tab. BUT morphdom's keyed-node
    // salvage runs at the DESCENDANT level too — when the new wrapper is
    // added, `handleNodeAdded` walks its keyed children and reuses any
    // matching-id node it can find in the OLD tree's lookup table. The
    // stale DOM node comes with its stale addEventListener'd handlers —
    // including the URL input's `onInput` closure over the PREVIOUS tab's
    // `fr` request object. Editing the clone's URL would then silently
    // mutate the SOURCE tab's request. Stripping the stable ids forces
    // morphdom to construct fresh nodes with fresh closures per tab.
    // Query these controls via their class name if you need to reach
    // for them from outside code (e.g. focus after Ctrl+L).
    function _renderRequestBuilder(fr) {
        var bar = el('div', { className: 'bowire-request-builder-bar' });
        var layout = rbActiveLayout(fr) || rbLayouts.rest;

        // #291 — Protocol dropdown is the leftmost control.
        bar.appendChild(_renderProtocolDropdown(fr));

        // Second control comes from the active layout. REST returns the
        // method dropdown; other protocols may return a service picker,
        // pub/sub selector, connect button, &c. Layouts that don't need
        // a second control return null and the URL field takes its
        // visual slot.
        if (layout && typeof layout.secondControl === 'function') {
            var sc = layout.secondControl(fr);
            if (sc) bar.appendChild(sc);
        }

        // URL input + variable overlay
        var urlWrap = el('div', { className: 'bowire-request-builder-url-wrap' });
        // #117 - the key, not the text: the table is built at load time,
        // and setLocale does not reload. A placeholder already translated
        // here would freeze the language of the start.
        // A catalogue key first, then a literal example (MCP, WebSocket, SSE,
        // and the example a plugin's hand-entry form names - #995), then REST's.
        var urlPlaceholder = (layout && layout.urlPlaceholderKey) ? t(layout.urlPlaceholderKey)
            : (layout && layout.urlPlaceholder) || t('rb.urlPlaceholder');
        var urlInput = el('input', {
            // No `id` — see the header note on _renderRequestBuilder.
            type: 'text',
            className: 'bowire-request-builder-url-input',
            value: fr.serverUrl || '',
            placeholder: urlPlaceholder,
            spellcheck: 'false',
            autocomplete: 'off',
            onInput: function (e) {
                fr.serverUrl = e.target.value;
                // Live overlay refresh without full re-render — find
                // the overlay sibling and replace its children.
                var overlay = urlWrap.querySelector('.bowire-request-builder-url-overlay');
                if (overlay) {
                    overlay.replaceWith(_renderHoppUrlOverlay(e.target.value));
                }
            },
            onKeyDown: function (e) {
                // Ctrl+Enter executes — the de-facto Hoppscotch shortcut.
                if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) {
                    e.preventDefault();
                    executeHoppRequest();
                }
            },
            onFocusOut: function () {
                // #95 — `url:` header sets are chosen by the request's host,
                // so the chip strip's answer goes stale the moment the URL
                // changes. Typing deliberately does not re-render (that tears
                // focus out of the input), so repaint on the way out instead —
                // and only when there is a library that could be wrong, so a
                // workspace without header sets keeps today's render count.
                if (typeof headerLibrary !== 'undefined'
                    && Array.isArray(headerLibrary) && headerLibrary.length > 0) {
                    render();
                }
            }
        });
        urlWrap.appendChild(urlInput);
        urlWrap.appendChild(_renderHoppUrlOverlay(fr.serverUrl || ''));
        bar.appendChild(urlWrap);

        // #290 — History affordance. Clock button between the URL
        // input and the Execute cluster opens a dropdown of the last
        // N executed requests; clicking an entry fills the bar (does
        // NOT auto-execute — matches Hoppscotch's own behaviour). The
        // button only renders when the history bucket is non-empty so
        // first-time operators don't see a dead control.
        loadHoppHistory();
        if (rbHistoryList.length > 0) {
            bar.appendChild(_renderHoppHistoryButton(fr));
        }

        // Send button (split caret variant menu)
        var sendWrap = el('div', { className: 'bowire-request-builder-send-wrap' });
        // #291 — Execute label adapts per protocol (Execute / Publish /
        // Connect / Subscribe / …). Pulled from the layout descriptor.
        var execLabel = (layout && typeof layout.executeLabel === 'function')
            ? layout.executeLabel(fr) : 'Execute';
        var sendBtn = el('button', {
            type: 'button',
            // See id-free rationale in _renderRequestBuilder.
            className: 'bowire-request-builder-send-btn',
            'data-protocol': layout ? layout.id : 'rest',
            title: t('perf.executeTitle', { label: execLabel }),
            onClick: function () { executeHoppRequest(); }
        },
            el('span', { innerHTML: svgIcon('play'), style: 'width:14px;height:14px;display:flex' }),
            el('span', { textContent: execLabel })
        );
        sendWrap.appendChild(sendBtn);
        var sendCaret = el('button', {
            type: 'button',
            // See id-free rationale in _renderRequestBuilder.
            className: 'bowire-request-builder-send-caret' + (rbSendMenuOpen ? ' is-open' : ''),
            title: t('rb.moreExecute'),
            'aria-haspopup': 'menu',
            'aria-expanded': rbSendMenuOpen ? 'true' : 'false',
            onClick: function (e) {
                e.stopPropagation();
                rbSendMenuOpen = !rbSendMenuOpen;
                render();
            },
            innerHTML: svgIcon('chevronDown')
        });
        sendWrap.appendChild(sendCaret);
        if (rbSendMenuOpen) {
            var sendMenu = el('div', {
                className: 'bowire-request-builder-send-menu',
                role: 'menu',
                onClick: function (e) { e.stopPropagation(); }
            });
            sendMenu.appendChild(el('button', {
                className: 'bowire-request-builder-send-menu-item',
                role: 'menuitem',
                onClick: function () {
                    rbSendMenuOpen = false;
                    executeHoppRequest();
                }
            },
                el('span', { innerHTML: svgIcon('play'), style: 'width:14px;height:14px;display:flex' }),
                el('span', { textContent: t('rb.executeOnce') })
            ));
            sendMenu.appendChild(el('button', {
                className: 'bowire-request-builder-send-menu-item',
                role: 'menuitem',
                onClick: function () {
                    rbSendMenuOpen = false;
                    // #295 Phase C — Save to collection picker.
                    // Always opens the picker (no silent "first
                    // collection wins" surprise); the operator can
                    // pick a target collection or spawn a new one.
                    // Query by class (see id-free rationale in
                    // _renderRequestBuilder). Only one bar is ever
                    // mounted, so a single-hit selector is safe.
                    var anchor = document.querySelector('.bowire-request-builder-send-caret')
                        || document.querySelector('.bowire-request-builder-send-btn');
                    if (typeof _composeSaveToCollectionPicker === 'function') {
                        _composeSaveToCollectionPicker(fr, anchor);
                    }
                    render();
                }
            },
                el('span', { innerHTML: svgIcon('folder'), style: 'width:14px;height:14px;display:flex' }),
                el('span', { textContent: t('rb.saveToCollection') })
            ));
            // #295 Phase F — Save as preset on the request-builder
            // bar. Mirrors the Discover header's affordance so a
            // tab opened in Compose gets the same save-into-presets
            // surface without having to round-trip through Discover.
            if (typeof savePresetFromSnapshot === 'function') {
                sendMenu.appendChild(el('button', {
                    className: 'bowire-request-builder-send-menu-item',
                    role: 'menuitem',
                    onClick: function () {
                        rbSendMenuOpen = false;
                        if (typeof bowirePrompt !== 'function') return;
                        bowirePrompt(t('presets.save.promptMessage'), {
                            title: t('rb.presetPromptTitle'),
                            placeholder: t('rb.presetPlaceholder', {
                                method: fr.method || t('rb.presetFallbackMethod')
                            }),
                            confirmText: t('common.save')
                        }).then(function (name) {
                            if (!name) return;
                            var snap = _snapshotHoppForCollection(fr);
                            savePresetFromSnapshot('discover', String(name).trim(), snap);
                            if (typeof toast === 'function') {
                                toast(t('rb.presetSaved'), 'success');
                            }
                            render();
                        });
                    }
                },
                    el('span', { innerHTML: svgIcon('pin'), style: 'width:14px;height:14px;display:flex' }),
                    el('span', { textContent: t('rb.savePreset') })
                ));
            }
            // #290 — Benchmark variant. Wired to the existing
            // benchmarks-rail runner via createBenchmarkSpec + the
            // request-builder request snapshot as a single 'method'-style target.
            // Only renders when benchmarks.js is present (it ships
            // as a fragment that may be trimmed in embedded hosts).
            if (typeof createBenchmarkSpec === 'function'
                && typeof runBenchmarkSpec === 'function') {
                sendMenu.appendChild(el('button', {
                    className: 'bowire-request-builder-send-menu-item',
                    role: 'menuitem',
                    onClick: function () {
                        rbSendMenuOpen = false;
                        runHoppAsBenchmark(fr);
                    }
                },
                    el('span', { innerHTML: svgIcon('lightning'), style: 'width:14px;height:14px;display:flex' }),
                    el('span', { textContent: t('rb.executeAsBenchmark') })
                ));
            }
            sendWrap.appendChild(sendMenu);
        }
        bar.appendChild(sendWrap);

        return bar;
    }

    function _snapshotHoppForCollection(fr) {
        ensureHoppState(fr);
        return {
            service: '',
            method: fr.method || 'GET',
            methodType: 'Unary',
            protocol: 'rest',
            body: fr.body || '',
            messages: [fr.body || ''],
            metadata: _kvToObject(fr._requestBuilder.headers),
            params: _kvToObject(fr._requestBuilder.params),
            serverUrl: fr.serverUrl || '',
            urlMode: 'inline',
            kind: 'request-builder',
            preScript:  fr._requestBuilder.preScript || '',
            postScript: fr._requestBuilder.postScript || '',
            authKind:   fr._requestBuilder.authKind || 'none',
            authData:   fr._requestBuilder.authData || {},
            lineage: { kind: 'request-builder' }
        };
    }

    // ---- #290 — History dropdown ----
    //
    // Clock-icon button + dropdown showing the last N executed
    // requests for THIS workspace. Hydrated lazily from
    // localStorage on first paint and on each bar mount; the
    // dropdown re-renders on every state change because the menu's
    // open/close lives on a module-scope flag.
    function _renderHoppHistoryButton() {
        var wrap = el('div', { className: 'bowire-request-builder-history-wrap' });
        var btn = el('button', {
            type: 'button',
            // See id-free rationale in _renderRequestBuilder.
            className: 'bowire-request-builder-history-btn' + (rbHistoryMenuOpen ? ' is-open' : ''),
            title: t('rb.history.title', { count: rbHistoryList.length }),
            'aria-haspopup': 'menu',
            'aria-expanded': rbHistoryMenuOpen ? 'true' : 'false',
            onClick: function (e) {
                e.stopPropagation();
                rbHistoryMenuOpen = !rbHistoryMenuOpen;
                render();
            },
            innerHTML: svgIcon('history')
        });
        wrap.appendChild(btn);
        if (rbHistoryMenuOpen) {
            var menu = el('div', {
                className: 'bowire-request-builder-history-menu',
                role: 'menu',
                onClick: function (e) { e.stopPropagation(); }
            });
            // Header strip with a Clear-all action.
            menu.appendChild(el('div', { className: 'bowire-request-builder-history-head' },
                el('span', { className: 'bowire-request-builder-history-head-label',
                    textContent: t('rb.history.head', { count: rbHistoryList.length }) }),
                el('button', {
                    type: 'button',
                    className: 'bowire-request-builder-history-clear',
                    title: t('rb.history.clearTitle'),
                    onClick: function () {
                        // Confirmation is the operator's only seatbelt
                        // since cleared history can't be restored.
                        if (typeof bowireConfirm === 'function') {
                            bowireConfirm({
                                title: t('rb.history.clearHeading'),
                                body: t('rb.history.clearBody', { count: rbHistoryList.length }),
                                confirmLabel: t('rb.history.clear'),
                                onConfirm: clearHoppHistory
                            });
                        } else if (typeof bowireConfirm === 'function') {
                            // Never window.confirm: a native modal blocks
                            // the whole page and is unavailable in some
                            // embedded hosts (see bowirePrompt's note).
                            bowireConfirm(
                                t('rb.history.clearFallback', { count: rbHistoryList.length }),
                                clearHoppHistory,
                                { confirmText: t('rb.history.clear'), danger: true });
                        } else {
                            clearHoppHistory();
                        }
                    },
                    textContent: t('rb.history.clear')
                })
            ));
            // Up to RB_HISTORY_CAP entries — render newest first
            // (the buffer is already newest-at-index-0).
            rbHistoryList.forEach(function (entry) {
                var item = el('button', {
                    type: 'button',
                    className: 'bowire-request-builder-history-item',
                    role: 'menuitem',
                    title: entry.url + (entry.status != null
                        ? ' · ' + entry.status
                        + (entry.durationMs != null
                            ? ' · ' + Math.round(entry.durationMs) + 'ms'
                            : '')
                        : ''),
                    onClick: function () { restoreHoppHistoryEntry(entry.id); }
                });
                // #291 — Protocol chip ([gRPC] svc/m, [REST] GET …)
                // so the operator can disambiguate at a glance.
                var pid = entry.protocol || 'rest';
                item.appendChild(el('span', {
                    className: 'bowire-request-builder-history-proto',
                    'data-protocol': pid,
                    textContent: (rbLayouts[pid] && rbLayouts[pid].label) || pid.toUpperCase()
                }));
                // Verb / method label adapts per protocol: REST shows
                // the HTTP verb, gRPC shows service/method, MQTT shows
                // the topic, &c.
                var verbLabel = _formatHistoryVerb(entry);
                if (verbLabel) {
                    item.appendChild(el('span', {
                        className: 'bowire-request-builder-history-method',
                        'data-verb': entry.method || 'GET',
                        textContent: verbLabel
                    }));
                }
                item.appendChild(el('span', {
                    className: 'bowire-request-builder-history-url',
                    textContent: entry.url || '(no url)'
                }));
                if (entry.status != null) {
                    item.appendChild(el('span', {
                        className: 'bowire-request-builder-history-status'
                            + (entry.ok ? ' is-ok' : ' is-err'),
                        textContent: String(entry.status)
                    }));
                }
                item.appendChild(el('span', {
                    className: 'bowire-request-builder-history-ts',
                    textContent: _formatRelativeTs(entry.ts)
                }));
                menu.appendChild(item);
            });
            wrap.appendChild(menu);
        }
        return wrap;
    }

    function _formatRelativeTs(ts) {
        if (!ts) return '';
        var diffSec = Math.max(0, Math.round((Date.now() - ts) / 1000));
        if (diffSec < 60) return diffSec + 's ago';
        if (diffSec < 3600) return Math.round(diffSec / 60) + 'm ago';
        if (diffSec < 86400) return Math.round(diffSec / 3600) + 'h ago';
        return Math.round(diffSec / 86400) + 'd ago';
    }

    // History-entry verb formatter. REST shows the HTTP verb (its
    // method slot), other protocols pull from the per-protocol scratch
    // snapshot so a gRPC history row reads `UserService/GetUser` and
    // an MQTT row reads `pub` or `sub`. Falls back to '' when nothing
    // useful is available.
    function _formatHistoryVerb(entry) {
        var pid = entry.protocol || 'rest';
        var ps = entry.protoState || {};
        switch (pid) {
            case 'grpc':
                if (ps.service && ps.method) return ps.service + '/' + ps.method;
                return '';
            case 'mqtt':
                return ps.action === 'subscribe' ? 'sub' : 'pub';
            case 'mcp':
                return ps.method || 'tool';
            case 'graphql':
                return ps.operation || 'query';
            case 'websocket':
                return 'ws';
            case 'sse':
                return 'sse';
            case 'rest':
            default:
                return entry.method || 'GET';
        }
    }

    // ---- Render: the sub-tab strip ----
    //
    // #291 — Driven by the active layout's subTabs() factory rather
    // than a hard-coded HOPP_TABS list. Layouts compute their tab set
    // (per-protocol shape — gRPC has Message/Metadata/Deadline, MQTT
    // has Topic/Payload/QoS/Retain, &c.) and may include a `badge`
    // field per tab for the count chip.
    function _renderHoppSubTabs(fr) {
        ensureHoppState(fr);
        var strip = el('div', { className: 'bowire-request-builder-subtabs', role: 'tablist' });
        var layout = rbActiveLayout(fr) || rbLayouts.rest;
        var tabs = (layout && typeof layout.subTabs === 'function') ? layout.subTabs(fr) : [];
        // Snap activeTab to a tab that actually exists in this layout
        // (defensive — startHoppRequest + rbSetProtocol both snap too,
        // but a hand-loaded request from disk may carry a stale id).
        var activeId = fr._requestBuilder.activeTab;
        if (!tabs.some(function (entry) { return entry.id === activeId; })
            && tabs.length > 0) {
            fr._requestBuilder.activeTab = tabs[0].id;
            activeId = tabs[0].id;
        }
        tabs.forEach(function (entry) {
            var badgeCount = (typeof entry.badge === 'function') ? entry.badge(fr) : (entry.badge || 0);
            var isActive = activeId === entry.id;
            var tab = el('button', {
                type: 'button',
                className: 'bowire-request-builder-subtab' + (isActive ? ' is-active' : ''),
                'data-tab': entry.id,
                role: 'tab',
                'aria-selected': isActive ? 'true' : 'false',
                onClick: function () {
                    fr._requestBuilder.activeTab = entry.id;
                    render();
                }
            },
                el('span', { className: 'bowire-request-builder-subtab-label', textContent: rbLabel(entry) }),
                badgeCount > 0
                    ? el('span', { className: 'bowire-request-builder-subtab-badge', textContent: String(badgeCount) })
                    : null
            );
            strip.appendChild(tab);
        });
        return strip;
    }

    // ---- Render: a single KV table ----
    //
    // Renders one row per entry in `rows` plus one trailing empty
    // "add" row. mutateOnInput is called each time the user types so
    // the underlying array stays in sync. The empty row promotes to a
    // real row as soon as the user types into either column.
    // Monotonic id source for KV rows. A stable per-row id lets morphdom
    // PRESERVE each row's input nodes across the trailing-add-row render
    // instead of matching id-free rows positionally and replacing them.
    var _kvRowUid = 0;

    function _renderHoppKvTable(rows, opts) {
        opts = opts || {};
        var keyPlaceholder = opts.keyPlaceholder || 'Key';
        var valPlaceholder = opts.valuePlaceholder || 'Value';
        var descPlaceholder = opts.descPlaceholder || 'Description';
        var table = el('div', { className: 'bowire-request-builder-kv-table' });

        // Column header strip (mirrors the screenshot in the ticket).
        var head = el('div', { className: 'bowire-request-builder-kv-head' },
            el('span', { className: 'bowire-request-builder-kv-head-drag' }),
            el('span', { className: 'bowire-request-builder-kv-head-key', textContent: keyPlaceholder }),
            el('span', { className: 'bowire-request-builder-kv-head-val', textContent: valPlaceholder }),
            el('span', { className: 'bowire-request-builder-kv-head-desc', textContent: descPlaceholder }),
            el('span', { className: 'bowire-request-builder-kv-head-on', textContent: '' }),
            el('span', { className: 'bowire-request-builder-kv-head-del', textContent: '' })
        );
        table.appendChild(head);

        // KV-table input model — uniform rows, no _isAddRow branching.
        //
        // Earlier implementation: kept a synthetic _isAddRow at the end
        // with onInput pushing a NEW row + render() on every keystroke.
        // That tore the user's focus off the input on each char + the
        // next keystroke landed in the freshly-rendered add-row, NOT in
        // the row the user thought they were typing into. Result: 'Tab
        // to value' wrote the value into the NEXT row's value column.
        // User feedback: 'like this it is not usable at all.'
        //
        // New model: the rows array carries one trailing empty row. The
        // user types into it; rows[idx][field] updates in-place via
        // onInput, NO render. When focus leaves the row entirely
        // (focusout w/ relatedTarget outside the row), we render — that
        // appends a fresh trailing empty row IF the just-edited row has
        // content. Tab from key→value→desc within the row stays inside
        // the row, no render, no focus loss.

        // Ensure exactly one trailing empty row for 'add new'.
        if (rows.length === 0 || rows[rows.length - 1].key
            || rows[rows.length - 1].value || rows[rows.length - 1].description) {
            rows.push({ key: '', value: '', description: '', enabled: true });
        }

        var lastIdx = rows.length - 1;
        rows.forEach(function (r, idx) {
            // Stable, non-enumerable per-row id. Without it morphdom
            // matches the id-free rows positionally and REPLACES the input
            // nodes on the focusout render that appends a new trailing row
            // — which tore focus off the just-clicked input ('two clicks
            // to activate') and shuffled the cells as a row appeared ('the
            // input springs'). Non-enumerable so it never leaks into saved
            // presets / request exports (_kvToObject already ignores it).
            if (r._uid == null) {
                Object.defineProperty(r, '_uid', {  // i18n-exempt: a property name
                    value: ++_kvRowUid, enumerable: false, writable: false, configurable: true
                });
            }
            var isLast = idx === lastIdx;
            var row = el('div', {
                id: 'bowire-kvrow-' + r._uid,
                className: 'bowire-request-builder-kv-row' + (isLast ? ' is-add-row' : ''),
                draggable: !isLast ? 'true' : undefined,
                'data-idx': String(idx)
            });
            // Re-render when focus leaves the row entirely — adds a
            // new trailing empty row when the just-edited row has
            // content. Per-input blur would fire on every Tab within
            // the row, killing the user's flow; focusout w/ a
            // relatedTarget check fires once, when the user actually
            // leaves the row.
            row.addEventListener('focusout', function (ev) {
                if (row.contains(ev.relatedTarget)) return;
                if (!isLast) return;
                if (rows[idx].key || rows[idx].value || rows[idx].description) {
                    render();
                }
            });
            // Drag handle (cosmetic — drag-drop reorder wired via
            // native HTML5 DnD on the row itself).
            row.appendChild(el('span', {
                className: 'bowire-request-builder-kv-drag',
                title: t('rb.kv.dragTitle'),
                textContent: '⋮⋮'
            }));
            row.appendChild(el('input', {
                type: 'text',
                className: 'bowire-request-builder-kv-input bowire-request-builder-kv-key',
                value: r.key || '',
                placeholder: keyPlaceholder,
                spellcheck: 'false',
                onInput: function (e) { rows[idx].key = e.target.value; }
            }));
            row.appendChild(el('input', {
                type: 'text',
                className: 'bowire-request-builder-kv-input bowire-request-builder-kv-val',
                value: r.value || '',
                placeholder: valPlaceholder,
                spellcheck: 'false',
                onInput: function (e) { rows[idx].value = e.target.value; }
            }));
            row.appendChild(el('input', {
                type: 'text',
                className: 'bowire-request-builder-kv-input bowire-request-builder-kv-desc',
                value: r.description || '',
                placeholder: descPlaceholder,
                spellcheck: 'false',
                onInput: function (e) { rows[idx].description = e.target.value; }
            }));
            // Enable checkbox — hidden for the add-row (no row to
            // toggle yet).
            row.appendChild(el('input', {
                type: 'checkbox',
                className: 'bowire-request-builder-kv-enable',
                checked: r.enabled !== false ? 'checked' : undefined,
                title: r.enabled !== false ? t('rb.rowEnabled') : t('rb.rowDisabled'),
                style: isLast ? 'visibility:hidden' : undefined,
                onChange: function (e) {
                    if (!isLast) {
                        rows[idx].enabled = e.target.checked;
                        render();
                    }
                }
            }));
            // Delete icon — hidden for the add-row.
            row.appendChild(el('button', {
                type: 'button',
                className: 'bowire-request-builder-kv-del',
                title: t('rb.kv.removeRow'),
                style: isLast ? 'visibility:hidden' : undefined,
                innerHTML: svgIcon('close'),
                onClick: function () {
                    if (!isLast) {
                        rows.splice(idx, 1);
                        render();
                    }
                }
            }));
            // Drag-drop wiring for reorder (real rows only).
            if (!isLast) {
                row.addEventListener('dragstart', function (e) {
                    e.dataTransfer.effectAllowed = 'move';
                    e.dataTransfer.setData('text/plain', String(idx));
                });
                row.addEventListener('dragover', function (e) {
                    e.preventDefault();
                    e.dataTransfer.dropEffect = 'move';
                });
                row.addEventListener('drop', function (e) {
                    e.preventDefault();
                    var from = parseInt(e.dataTransfer.getData('text/plain'), 10);
                    var to = idx;
                    if (isNaN(from) || from === to || from >= rows.length || to >= rows.length) return;
                    var moved = rows.splice(from, 1)[0];
                    rows.splice(to, 0, moved);
                    render();
                });
            }
            table.appendChild(row);
        });

        // #95 - a header editor gets the Header Library strip above it.
        // Only header tabs opt in: the same table also renders query
        // parameters, form-body fields and scratch variables, and a
        // header set has nothing to say about any of those.
        if (opts.headerLibrary && typeof renderHeaderLibraryStrip === 'function') {
            var strip = renderHeaderLibraryStrip(rows);
            if (strip) {
                return el('div', { className: 'bowire-header-library-host' }, strip, table);
            }
        }
        return table;
    }

    // ---- Render: tab body for each sub-tab ----
    //
    // #291 — Tab body rendering is delegated to the active layout's
    // renderTab(fr, tabId). REST's layout passes the four common tab
    // ids (auth/pre/post/vars) through to _renderHopp* helpers; each
    // protocol may handle the same ids OR provide its own (e.g. gRPC's
    // 'message' tab uses a proto-typed editor instead of REST's body
    // surface).
    function _renderHoppTabBody(fr, mountId) {
        ensureHoppState(fr);
        // #349 — key the tab-body id by (mount, sub-tab). The sub-tab
        // segment forces morphdom to DISCARD+REBUILD the body — and thus
        // rebind the KV-table's `onInput` closures to the correct bag —
        // when the operator flips Parameter → Header. Without it, morphdom
        // matches the id-free KV rows positionally, keeps the old input
        // nodes with their params-bound handlers, and 'X-Test' typed into
        // the Header add-row lands in params[0].key.
        //
        // The mount segment (the Compose tab id) keeps the id globally
        // unique per open tab. Two tabs on the SAME sub-tab would otherwise
        // share `…-parameter`, and morphdom's keyed salvage (handleNodeAdded)
        // would recycle the outgoing tab's stale body into the incoming one
        // on a tab switch — the exact cross-tab bleed #346 fought. See the
        // id-free rationale on _renderRequestBuilder.
        var body = el('div', {
            className: 'bowire-request-builder-tab-body',
            id: 'bowire-request-builder-tab-body-' + (mountId || 'solo') + '-' + fr._requestBuilder.activeTab,
            'data-tab': fr._requestBuilder.activeTab
        });
        var layout = rbActiveLayout(fr) || rbLayouts.rest;
        if (layout && typeof layout.renderTab === 'function') {
            var node = layout.renderTab(fr, fr._requestBuilder.activeTab);
            if (node) body.appendChild(node);
        }
        return body;
    }

    // Shared renderer for the four common tail tabs every protocol
    // includes (auth, pre, post, vars). Returns null for unknown ids so
    // a layout that calls _renderCommonTabBody as a fallback gets a
    // clean miss it can branch on.
    function _renderCommonTabBody(fr, tabId) {
        switch (tabId) {
            case 'auth': return _renderHoppAuthTab(fr);
            case 'pre':  return _renderHoppScriptTab(fr, 'pre');
            case 'post': return _renderHoppScriptTab(fr, 'post');
            case 'vars': return _renderHoppVarsTab(fr);
            default:     return null;
        }
    }

    // ---- Body tab: JSON / form / raw / binary ----
    function _renderHoppBodyTab(fr) {
        var wrap = el('div', { className: 'bowire-request-builder-body-wrap' });
        // Mode strip
        var modeStrip = el('div', { className: 'bowire-request-builder-body-modes' });
        HOPP_BODY_MODES.forEach(function (m) {
            var btn = el('button', {
                type: 'button',
                className: 'bowire-request-builder-body-mode-btn' + (fr._requestBuilder.bodyMode === m.id ? ' is-active' : ''),
                onClick: function () {
                    fr._requestBuilder.bodyMode = m.id;
                    render();
                }
            }, el('span', { textContent: rbLabel(m) }));
            modeStrip.appendChild(btn);
        });
        wrap.appendChild(modeStrip);

        if (fr._requestBuilder.bodyMode === 'form') {
            // Form body uses a key/value table; stored on
            // fr._requestBuilder.formBody (lazy-init).
            if (!Array.isArray(fr._requestBuilder.formBody)) fr._requestBuilder.formBody = [];
            wrap.appendChild(_renderHoppKvTable(fr._requestBuilder.formBody, {
                keyPlaceholder: t('rb.kv.field'),
                valuePlaceholder: t('rb.kv.value'),
                descPlaceholder: t('rb.kv.description')
            }));
        } else if (fr._requestBuilder.bodyMode === 'binary') {
            // Binary mode: file picker (browser-only). Snapshot the
            // chosen filename onto fr._requestBuilder.binaryName for display
            // and stash the File reference in module-scope (not
            // persistable to localStorage; the operator re-picks
            // after reload).
            wrap.appendChild(el('input', {
                type: 'file',
                className: 'bowire-request-builder-body-binary',
                onChange: function (e) {
                    var f = e.target.files && e.target.files[0];
                    fr._requestBuilder.binaryName = f ? f.name : '';
                    fr._requestBuilder._binaryRef = f || null;
                    render();
                }
            }));
            if (fr._requestBuilder.binaryName) {
                wrap.appendChild(el('div', {
                    className: 'bowire-request-builder-body-binary-name',
                    textContent: t('rb.binarySelected', { name: fr._requestBuilder.binaryName })
                }));
            }
        } else {
            // JSON or raw: textarea editor — same as classic
            // freeform's body editor with the JSON validator
            // when in JSON mode.
            var ed = el('textarea', {
                className: 'bowire-editor bowire-request-builder-body-editor',
                placeholder: fr._requestBuilder.bodyMode === 'json'
                    ? t('rb.bodyJson')
                    : t('rb.bodyRaw'),
                spellcheck: 'false'
            });
            ed.value = fr.body || '';
            ed.addEventListener('input', function () { fr.body = this.value; });
            wrap.appendChild(ed);
            if (fr._requestBuilder.bodyMode === 'json') {
                var st = el('div', { className: 'bowire-json-status empty' });
                wrap.appendChild(st);
                try { if (typeof attachJsonValidator === 'function') attachJsonValidator(ed, st); }
                catch (_) { /* validator may not be loaded; non-fatal */ }
            }
        }
        return wrap;
    }

    // ---- Auth tab: bind to the existing auth resolver shape ----
    function _renderHoppAuthTab(fr) {
        var wrap = el('div', { className: 'bowire-request-builder-auth-wrap' });
        var kindRow = el('div', { className: 'bowire-request-builder-auth-kind-row' });
        HOPP_AUTH_KINDS.forEach(function (k) {
            kindRow.appendChild(el('button', {
                type: 'button',
                className: 'bowire-request-builder-auth-kind-btn' + (fr._requestBuilder.authKind === k.id ? ' is-active' : ''),
                textContent: rbLabel(k),
                onClick: function () {
                    fr._requestBuilder.authKind = k.id;
                    render();
                }
            }));
        });
        wrap.appendChild(kindRow);

        var formWrap = el('div', { className: 'bowire-request-builder-auth-form' });
        switch (fr._requestBuilder.authKind) {
            case 'bearer':
                formWrap.appendChild(_authField(t('rbAuth.token'), fr._requestBuilder.authData.token || '', function (v) {
                    fr._requestBuilder.authData.token = v;
                }));
                break;
            case 'basic':
                formWrap.appendChild(_authField(t('rbAuth.username'), fr._requestBuilder.authData.username || '', function (v) {
                    fr._requestBuilder.authData.username = v;
                }));
                formWrap.appendChild(_authField(t('rbAuth.password'), fr._requestBuilder.authData.password || '', function (v) {
                    fr._requestBuilder.authData.password = v;
                }, 'password'));
                break;
            case 'apikey':
                formWrap.appendChild(_authField(t('rb.auth.key'), fr._requestBuilder.authData.key || '', function (v) {
                    fr._requestBuilder.authData.key = v;
                }));
                formWrap.appendChild(_authField(t('rb.auth.value'), fr._requestBuilder.authData.value || '', function (v) {
                    fr._requestBuilder.authData.value = v;
                }));
                break;
            case 'none':
            default:
                formWrap.appendChild(el('div', {
                    className: 'bowire-request-builder-auth-empty',
                    textContent: t('rb.auth.noneHint')
                }));
                break;
        }
        wrap.appendChild(formWrap);
        return wrap;
    }
    function _authField(label, value, onInput, type) {
        var row = el('div', { className: 'bowire-request-builder-auth-field' });
        row.appendChild(el('label', { className: 'bowire-request-builder-auth-label', textContent: label }));
        row.appendChild(el('input', {
            type: type || 'text',
            className: 'bowire-request-builder-auth-input',
            value: value,
            spellcheck: 'false',
            onInput: function (e) { onInput(e.target.value); }
        }));
        return row;
    }

    // ---- Pre/Post script tabs ----
    function _renderHoppScriptTab(fr, phase) {
        var wrap = el('div', { className: 'bowire-request-builder-script-wrap' });
        wrap.appendChild(el('div', {
            className: 'bowire-request-builder-script-hint',
            textContent: phase === 'pre'
                ? t('rb.preScriptHint')
                : t('rb.postScriptHint')
        }));
        var ta = el('textarea', {
            className: 'bowire-editor bowire-request-builder-script-editor',
            placeholder: phase === 'pre'
                ? '// e.g.  ctx.request.headers.set("X-Request-Id", crypto.randomUUID());'
                : '// e.g.  ctx.assert.equal(ctx.response.status, 200);\n//       ctx.vars.captured.id = JSON.parse(ctx.response.body).id;',
            spellcheck: 'false'
        });
        ta.value = phase === 'pre' ? fr._requestBuilder.preScript : fr._requestBuilder.postScript;
        ta.addEventListener('input', function () {
            if (phase === 'pre') fr._requestBuilder.preScript = this.value;
            else fr._requestBuilder.postScript = this.value;
        });
        wrap.appendChild(ta);
        return wrap;
    }

    // ---- Variables tab: env vars + scratch overrides ----
    function _renderHoppVarsTab(fr) {
        var wrap = el('div', { className: 'bowire-request-builder-vars-wrap' });
        // Try to surface the active env's vars first; fall back to a
        // hint if no env is selected.
        var rows = [];
        try {
            if (typeof getMergedVars === 'function') {
                var merged = getMergedVars();
                Object.keys(merged).sort().forEach(function (k) {
                    rows.push({ key: k, value: String(merged[k] == null ? '' : merged[k]) });
                });
            }
        } catch (_) { /* env helpers may not be loaded; show empty */ }
        if (rows.length === 0) {
            wrap.appendChild(el('div', {
                className: 'bowire-request-builder-vars-empty',
                textContent: t('rb.vars.empty')
            }));
        } else {
            wrap.appendChild(el('div', {
                className: 'bowire-request-builder-vars-hint',
                textContent: t('rb.vars.hint')
            }));
            var list = el('div', { className: 'bowire-request-builder-vars-list' });
            rows.forEach(function (r) {
                list.appendChild(el('div', { className: 'bowire-request-builder-vars-row' },
                    el('span', { className: 'bowire-request-builder-vars-key', textContent: r.key }),
                    el('span', { className: 'bowire-request-builder-vars-eq', textContent: '=' }),
                    el('span', { className: 'bowire-request-builder-vars-val', textContent: r.value })
                ));
            });
            wrap.appendChild(list);
        }
        // Scratch overrides for this request — let the operator pin a
        // value JUST for this tab. Stored on fr._requestBuilder.scratchVars.
        if (!Array.isArray(fr._requestBuilder.scratchVars)) fr._requestBuilder.scratchVars = [];
        wrap.appendChild(el('div', {
            className: 'bowire-request-builder-vars-section',
            textContent: t('rb.vars.scratch')
        }));
        wrap.appendChild(_renderHoppKvTable(fr._requestBuilder.scratchVars, {
            keyPlaceholder: t('env.variable'),
            valuePlaceholder: t('rb.kv.value'),
            descPlaceholder: t('rb.kv.notes')
        }));
        return wrap;
    }

    // ---- Response renderer (#302 — Hoppscotch parity) ----
    //
    // Shape:
    //   ┌──────────────────────────────────────────────────────────┐
    //   │ RESPONSE                                                 │
    //   │ ┌ status meta strip ─────────── action cluster ────────┐ │
    //   │ │ [200·OK] [347 ms] [3.4 kB]    [⌕] [Wrap] [⬇] [⤡] [⊟] │ │
    //   │ ├ tabs ──────────────────────────────────────────────── │ │
    //   │ │ JSON · Raw · Headers · Test results                  │ │
    //   │ ├────────────────────────────────────────────────────── │ │
    //   │ │ 1  {                                                 │ │
    //   │ │ 2    "foo": "bar",                                   │ │
    //   │ │ 3    "headers": ▼ {                                  │ │
    //   │ │ 4      "x-trace": "abc"                              │ │
    //   │ │ 5    }                                               │ │
    //   │ │ 6  }                                                 │ │
    //   │ ├ breadcrumb ────────────────────────────────────────── │ │
    //   │ │ headers > x-trace                                    │ │
    //   │ └──────────────────────────────────────────────────────┘ │
    //   └──────────────────────────────────────────────────────────┘
    //
    // Per-tab/session state lives on fr._requestBuilder.responseViewer:
    //   { tab, wrap, search, breadcrumbPath, togglesByPath:Set, searchOpen }
    function _ensureResponseViewerState(fr) {
        ensureHoppState(fr);
        var rv = fr._requestBuilder.responseViewer;
        if (!rv || typeof rv !== 'object') {
            rv = {
                tab: 'json',
                wrap: false,
                search: '',
                searchOpen: false,
                breadcrumbPath: '',
                togglesByPath: new Set()
            };
            fr._requestBuilder.responseViewer = rv;
        }
        if (!(rv.togglesByPath instanceof Set)) rv.togglesByPath = new Set(rv.togglesByPath || []);
        return rv;
    }

    function _renderHoppResponse() {
        var S = activeState();
        var fr = freeformRequest;
        var pane = el('div', { className: 'bowire-request-builder-response' });
        pane.appendChild(el('div', { className: 'bowire-pane-heading', textContent: t('rb.response.heading') }));
        if (S.responseError) {
            var errOut = el('div', { className: 'bowire-response-output error' });
            var prob = (typeof S.responseError === 'object' && typeof normalizeProblem === 'function')
                ? normalizeProblem(S.responseError) : null;
            if (prob && typeof renderProblem === 'function') renderProblem(prob, errOut);
            else errOut.textContent = (typeof S.responseError === 'string')
                ? S.responseError
                : (typeof problemTitle === 'function'
                    ? problemTitle(S.responseError, t('rb.response.failed'))
                    : t('rb.response.failed'));
            pane.appendChild(errOut);
            return pane;
        }
        if (!S.responseData) {
            pane.appendChild(el('div', {
                className: 'bowire-response-empty',
                textContent: t('rb.response.empty')
            }));
            return pane;
        }
        var rv = _ensureResponseViewerState(fr);
        var meta = (fr && fr._requestBuilder && fr._requestBuilder.lastResponseMeta) || null;
        var headers = (meta && meta.headers) || {};
        // ---- status meta strip + action cluster ----
        pane.appendChild(_renderResponseMetaStrip(fr, rv, meta));
        // ---- tab strip (JSON / Raw / Headers / Test results) ----
        pane.appendChild(_renderResponseTabStrip(fr, rv, headers));
        // ---- search bar (toggled by ⌕ or Ctrl/Cmd+F) ----
        if (rv.searchOpen) pane.appendChild(_renderResponseSearchBar(fr, rv));
        // ---- active tab body ----
        var body = el('div', { className: 'bowire-response-tab-body' });
        if (rv.tab === 'raw') {
            body.appendChild(_renderResponseRawBody(S.responseData, rv));
        } else if (rv.tab === 'headers') {
            body.appendChild(renderHeaderList(headers));
        } else if (rv.tab === 'tests') {
            body.appendChild(_renderResponseTestsBody(fr));
        } else {
            // Default: JSON viewer.
            body.appendChild(_renderResponseJsonBody(fr, rv, S.responseData));
        }
        pane.appendChild(body);
        // ---- breadcrumb under the JSON pane ----
        if (rv.tab === 'json') pane.appendChild(_renderResponseBreadcrumb(fr, rv));
        // #254 — auto-discover hint sits below everything.
        var hint = _renderAutoDiscoverHint(fr);
        if (hint) pane.appendChild(hint);
        return pane;
    }

    function _renderResponseMetaStrip(fr, rv, meta) {
        var S = activeState();
        var strip = el('div', { className: 'bowire-response-meta-strip' });
        var info = el('div', { className: 'bowire-response-meta-info' });
        if (meta && meta.status != null) {
            var statusN = parseInt(meta.status, 10);
            var statusClass = 'bowire-response-status-chip';
            if (!isNaN(statusN)) {
                if (statusN >= 200 && statusN < 300) statusClass += ' is-ok';
                else if (statusN >= 400)             statusClass += ' is-err';
                else                                  statusClass += ' is-info';
            }
            var phrase = httpStatusPhrase(meta.status);
            info.appendChild(el('span', {
                className: statusClass,
                textContent: phrase ? (meta.status + ' · ' + phrase) : String(meta.status)
            }));
        }
        if (meta && meta.durationMs != null) {
            info.appendChild(el('span', {
                className: 'bowire-response-meta-chip',
                textContent: meta.durationMs + ' ms'
            }));
        }
        if (meta && meta.bytes != null && meta.bytes > 0) {
            info.appendChild(el('span', {
                className: 'bowire-response-meta-chip',
                textContent: formatByteSize(meta.bytes)
            }));
        }
        strip.appendChild(info);
        // Action cluster — Search, Wrap, Expand-all, Collapse-all, Copy, Download.
        var actions = el('div', { className: 'bowire-response-meta-actions' });
        actions.appendChild(_metaActionBtn('search', t('rb.meta.search'), rv.searchOpen, function () {
            rv.searchOpen = !rv.searchOpen;
            if (!rv.searchOpen) rv.search = '';
            render();
        }));
        actions.appendChild(_metaActionBtn('wrap', t('rb.meta.wrap'), rv.wrap, function () {
            rv.wrap = !rv.wrap;
            render();
        }));
        actions.appendChild(_metaActionBtn('expand', t('rb.meta.expand'), false, function () {
            rv.togglesByPath = new Set();  // empty = nothing collapsed
            render();
        }));
        actions.appendChild(_metaActionBtn('collapse', t('rb.meta.collapse'), false, function () {
            rv.togglesByPath = _allContainerPaths(S.responseData);
            render();
        }));
        actions.appendChild(_metaActionBtn('copy', t('rb.meta.copy'), false, function () {
            try {
                var txt = typeof S.responseData === 'string' ? S.responseData : JSON.stringify(S.responseData, null, 2);
                navigator.clipboard.writeText(txt).then(
                    function () { if (typeof toast === 'function') toast(t('clipboard.responseCopied'), 'success'); },
                    function () { if (typeof toast === 'function') toast(t('clipboard.failed'), 'error'); }
                );
            } catch (_) { /* clipboard errors get swallowed */ }
        }));
        actions.appendChild(_metaActionBtn('download', t('rb.meta.download'), false, function () {
            _downloadResponseBody(fr);
        }));
        // #536 — same "Use this…" handoff the Discover response pane
        // carries, so both response surfaces answer "and now what?"
        // identically. Appended last so Search/Wrap/Expand/Collapse/
        // Copy/Download keep their order. typeof + try/catch because
        // this runs inside render(), which has no try/catch of its own.
        if (typeof bowireRenderHandoffButton === 'function') {
            try {
                var handoff = bowireRenderHandoffButton('builder');
                if (handoff) actions.appendChild(handoff);
            } catch (e) { console.warn('[handoff] builder button failed', e); }
        }
        strip.appendChild(actions);
        return strip;
    }

    function _metaActionBtn(iconName, title, on, onClick) {
        // Icon label fallback — `wrap` / `expand` / `collapse` aren't in
        // svgIcon's dictionary, render a glyph instead.
        var fallback = null;
        if (iconName === 'wrap')     fallback = '↩';
        if (iconName === 'expand')   fallback = '⤢';
        if (iconName === 'collapse') fallback = '⊟';
        var btn = el('button', {
            type: 'button',
            title: title,
            className: 'bowire-response-meta-btn' + (on ? ' is-on' : ''),
            onClick: onClick
        });
        if (fallback) {
            btn.textContent = fallback;
        } else {
            var svg = typeof svgIcon === 'function' ? svgIcon(iconName) : '';
            if (svg) btn.innerHTML = svg;
            else btn.textContent = iconName;
        }
        return btn;
    }

    function _renderResponseTabStrip(fr, rv, headers) {
        var strip = el('div', { className: 'bowire-response-tab-strip' });
        var tabs = [
            { id: 'json',    label: 'JSON' },
            { id: 'raw',     labelKey: 'rb.response.raw' },
            { id: 'headers', labelKey: 'rb.tab.headers',
              badge: headers ? Object.keys(headers).length : 0 },
            { id: 'tests',   labelKey: 'rb.response.tests' }
        ];
        for (var i = 0; i < tabs.length; i++) {
            var entry = tabs[i];
            var active = rv.tab === entry.id;
            var tab = el('button', {
                type: 'button',
                className: 'bowire-response-tab-btn' + (active ? ' is-active' : ''),
                onClick: (function (id) {
                    return function () { rv.tab = id; render(); };
                })(entry.id)
            }, rbLabel(entry));
            if (entry.badge && entry.badge > 0) {
                tab.appendChild(el('span', {
                    className: 'bowire-response-tab-badge',
                    textContent: String(entry.badge)
                }));
            }
            strip.appendChild(tab);
        }
        return strip;
    }

    function _renderResponseSearchBar(fr, rv) {
        var bar = el('div', { className: 'bowire-response-search-bar' });
        var input = el('input', {
            type: 'text',
            placeholder: t('rb.response.findPlaceholder'),
            value: rv.search || '',
            className: 'bowire-response-search-input',
            onInput: function (e) {
                rv.search = e.target.value;
                _applyResponseSearchHighlights(rv);
            },
            onKeyDown: function (e) {
                if (e.key === 'Escape') {
                    rv.searchOpen = false;
                    rv.search = '';
                    render();
                }
            }
        });
        bar.appendChild(input);
        bar.appendChild(el('button', {
            type: 'button',
            className: 'bowire-response-search-close',
            title: t('search.close'),
            innerHTML: typeof svgIcon === 'function' ? svgIcon('close') : '×',
            onClick: function () {
                rv.searchOpen = false;
                rv.search = '';
                render();
            }
        }));
        // Focus the input on next tick so Ctrl/Cmd+F opens straight into typing.
        setTimeout(function () { try { input.focus(); input.select(); } catch (_) {} }, 0);
        return bar;
    }

    // Walk the rendered viewer and apply visual highlights to lines that
    // match the search query. Cheap CSS class toggle — no full re-render.
    function _applyResponseSearchHighlights(rv) {
        var lines = document.querySelectorAll('.bowire-json-viewer-line');
        var needle = (rv.search || '').toLowerCase();
        for (var i = 0; i < lines.length; i++) {
            var ln = lines[i];
            var text = (ln.textContent || '').toLowerCase();
            if (needle && text.indexOf(needle) >= 0) ln.classList.add('is-search-match');
            else ln.classList.remove('is-search-match');
        }
    }

    function _renderResponseJsonBody(fr, rv, raw) {
        // Bind the live togglesByPath Set to the viewer so collapse state
        // survives re-renders. onSelectLine updates the breadcrumb path.
        var viewer = renderJsonViewer(raw, {
            wrap: !!rv.wrap,
            togglesByPath: rv.togglesByPath,
            onToggle: function () { render(); },
            onSelectLine: function (info) {
                rv.breadcrumbPath = info.path || '';
                _refreshBreadcrumbInline(rv);
            }
        });
        viewer.classList.add('is-interactive');
        // Gesture contract (operator-decided):
        //   click       → toggle collapse (handled inside renderJsonViewer
        //                 on opener lines + gutter chevron)
        //   dblclick    → copy raw JSON path
        //   contextmenu → unified menu (Copy as ${response.X}, Copy path,
        //                 + Center on map when the map plugin resolves)
        // Single-click on a value used to copy ${response.X} silently —
        // dropped here because it collided with the opener-line toggle
        // and surprised operators who expected the click to expand the
        // node. The chain-var copy now lives in the right-click menu
        // (render-main.js bowireCoordSyncOpenMenu).
        viewer.addEventListener('dblclick', function (e) {
            // Dblclick copies the JSON path of whichever node the
            // operator landed on — key OR value. Was key-only before;
            // widened so the right-clickable surface and the
            // double-clickable surface line up (operator request:
            // 'doppelklick = copy path').
            var target = e.target.closest && e.target.closest('[data-json-path]');
            if (!target) return;
            e.preventDefault();
            e.stopPropagation();
            var raw = target.getAttribute('data-json-path') || '';
            if (!raw) return;
            navigator.clipboard.writeText(raw).then(
                function () { if (typeof toast === 'function') toast(t('rb.response.copiedPath', { path: raw }), 'success'); },
                function () { if (typeof toast === 'function') toast(t('clipboard.failed'), 'error'); }
            );
        });
        // Re-apply search highlights once mounted in the DOM.
        if (rv.search) setTimeout(function () { _applyResponseSearchHighlights(rv); }, 0);
        return viewer;
    }

    function _renderResponseRawBody(raw, rv) {
        var pre = el('pre', { className: 'bowire-response-raw' + (rv.wrap ? ' is-wrap' : '') });
        var txt = typeof raw === 'string' ? raw : (function () {
            try { return JSON.stringify(raw, null, 2); }
            catch (_) { return String(raw); }
        })();
        pre.textContent = txt;
        return pre;
    }

    function _renderResponseTestsBody(fr) {
        var wrap = el('div', { className: 'bowire-response-tests-pane' });
        // The pre-/post-script engine doesn't surface a structured
        // assertion log yet — keep this slot non-blank with the standard
        // empty-state copy so the tab doesn't read as broken.
        wrap.appendChild(el('div', {
            className: 'bowire-response-empty',
            textContent: t('rb.response.testsEmpty')
        }));
        return wrap;
    }

    function _renderResponseBreadcrumb(fr, rv) {
        var bar = el('div', { className: 'bowire-response-breadcrumb', 'data-rv-breadcrumb': '1' });
        if (!rv.breadcrumbPath) {
            bar.appendChild(el('span', {
                className: 'bowire-response-breadcrumb-hint',
                textContent: t('rb.response.breadcrumbHint')
            }));
            return bar;
        }
        var segs = rv.breadcrumbPath.split('.');
        bar.appendChild(el('span', {
            className: 'bowire-response-breadcrumb-root',
            textContent: '$',
            title: t('rb.response.root'),
            onClick: function () { rv.breadcrumbPath = ''; render(); }
        }));
        for (var i = 0; i < segs.length; i++) {
            bar.appendChild(el('span', {
                className: 'bowire-response-breadcrumb-sep',
                textContent: ' › '
            }));
            (function (idx) {
                bar.appendChild(el('span', {
                    className: 'bowire-response-breadcrumb-seg',
                    textContent: segs[idx],
                    onClick: function () {
                        rv.breadcrumbPath = segs.slice(0, idx + 1).join('.');
                        render();
                    }
                }));
            })(i);
        }
        return bar;
    }

    // Update only the breadcrumb in place when the operator clicks a new
    // line — avoids a full re-render that would lose viewer scroll
    // position.
    function _refreshBreadcrumbInline(rv) {
        var bar = document.querySelector('.bowire-response-breadcrumb[data-rv-breadcrumb]');
        if (!bar) return;
        bar.textContent = '';
        if (!rv.breadcrumbPath) {
            bar.appendChild(el('span', {
                className: 'bowire-response-breadcrumb-hint',
                textContent: t('rb.response.breadcrumbHint')
            }));
            return;
        }
        var segs = rv.breadcrumbPath.split('.');
        bar.appendChild(el('span', {
            className: 'bowire-response-breadcrumb-root',
            textContent: '$',
            title: t('rb.response.root'),
            onClick: function () { rv.breadcrumbPath = ''; render(); }
        }));
        for (var i = 0; i < segs.length; i++) {
            bar.appendChild(el('span', {
                className: 'bowire-response-breadcrumb-sep',
                textContent: ' › '
            }));
            (function (idx) {
                bar.appendChild(el('span', {
                    className: 'bowire-response-breadcrumb-seg',
                    textContent: segs[idx],
                    onClick: function () {
                        rv.breadcrumbPath = segs.slice(0, idx + 1).join('.');
                        render();
                    }
                }));
            })(i);
        }
    }

    // Walk the parsed value and return a Set of every container path so
    // the Collapse-all action can collapse them in one shot. Empty path
    // ('') is included via the '__root__' sentinel matching the walker.
    function _allContainerPaths(raw) {
        var paths = new Set();
        var parsed;
        try { parsed = typeof raw === 'string' ? JSON.parse(raw) : raw; }
        catch (_) { return paths; }
        if (parsed && typeof parsed === 'object') paths.add('__root__');
        function walk(val, path) {
            if (val && typeof val === 'object') {
                if (path) paths.add(path);
                if (Array.isArray(val)) {
                    for (var i = 0; i < val.length; i++) {
                        walk(val[i], path ? path + '.' + i : String(i));
                    }
                } else {
                    var ks = Object.keys(val);
                    for (var k = 0; k < ks.length; k++) {
                        walk(val[ks[k]], path ? path + '.' + ks[k] : ks[k]);
                    }
                }
            }
        }
        walk(parsed, '');
        return paths;
    }

    function _downloadResponseBody(fr) {
        var S = activeState();
        try {
            var raw = S.responseData;
            if (raw == null) {
                if (typeof toast === 'function') toast(t('download.nothing'), 'info');
                return;
            }
            var contentType = '';
            var meta = fr && fr._requestBuilder && fr._requestBuilder.lastResponseMeta;
            if (meta && meta.headers) {
                contentType = String(meta.headers['content-type']
                    || meta.headers['Content-Type'] || '').toLowerCase();
            }
            var ext = 'txt';
            var mime = 'text/plain';
            if (contentType.indexOf('json') >= 0) { ext = 'json'; mime = 'application/json'; }
            else if (contentType.indexOf('xml') >= 0) { ext = 'xml'; mime = 'application/xml'; }
            else if (contentType.indexOf('html') >= 0) { ext = 'html'; mime = 'text/html'; }
            else if (contentType.indexOf('octet-stream') >= 0) { ext = 'bin'; mime = 'application/octet-stream'; }
            else {
                // Sniff: looks-like-JSON falls back to .json so the file
                // opens in the right editor by default.
                var s = typeof raw === 'string' ? raw : '';
                if (s && (s.charAt(0) === '{' || s.charAt(0) === '[')) {
                    ext = 'json'; mime = 'application/json';
                }
            }
            var body = typeof raw === 'string' ? raw : (function () {
                try { return JSON.stringify(raw, null, 2); }
                catch (_) { return String(raw); }
            })();
            var name = _downloadFilenameForRequest(fr, ext);
            var blob = new Blob([body], { type: mime + ';charset=utf-8' });
            _triggerDownload(blob, name);
            if (typeof toast === 'function') toast(t('stream.saved', { name: name }), 'success');
        } catch (e) {
            if (typeof toast === 'function') toast(t('stream.downloadFailed', { reason: (e && e.message) || e }), 'error');
        }
    }

    function _downloadFilenameForRequest(fr, ext) {
        var base = 'response';
        try {
            var url = fr && fr.serverUrl ? String(fr.serverUrl) : '';
            if (url) {
                var u = url.replace(/^[a-z]+:\/\//i, '').replace(/[\/\?#].*/, '');
                if (u) base = u.replace(/[^a-z0-9._-]+/gi, '-').slice(0, 60) + '-response';
            }
        } catch (_) { /* default base */ }
        var ts = new Date().toISOString().replace(/[:.]/g, '-').replace('T', '_').slice(0, 19);
        return base + '-' + ts + '.' + ext;
    }

    function _triggerDownload(blob, filename) {
        var S = activeState();
        var url = URL.createObjectURL(blob);
        var a = document.createElement('a');
        a.href = url;
        a.download = filename;
        document.body.appendChild(a);
        a.click();
        setTimeout(function () {
            try { document.body.removeChild(a); URL.revokeObjectURL(url); } catch (_) {}
        }, 0);
    }

    // Ctrl/Cmd+F inside the workbench scopes to the active request's
    // response viewer when the focus sits within the response pane —
    // matches the Hoppscotch behaviour where the operator can type `F`
    // immediately after a response lands. Bound at the document level so
    // the keystroke survives re-renders.
    //
    // Activation rules (conservative so the browser's native Find still
    // works when the operator wants it):
    //   - Focus is inside the response pane                → hijack
    //   - Focus is inside the body editor / URL bar / any
    //     other INPUT or TEXTAREA outside the response pane  → ignore
    //   - Focus is on body / a non-editable element         → hijack
    //     iff the workbench has a response on screen
    document.addEventListener('keydown', function (e) {
        if (!(e.ctrlKey || e.metaKey) || e.key !== 'f') return;
        var pane = document.querySelector('.bowire-request-builder-response');
        if (!pane) return;
        var ae = document.activeElement;
        var focusInsidePane = ae && pane.contains(ae);
        var focusInEditable = ae && (
            ae.tagName === 'INPUT' || ae.tagName === 'TEXTAREA' || ae.isContentEditable);
        // Operator is typing somewhere outside the response — leave their
        // Ctrl+F alone so they can still search inside the editor / URL bar.
        if (focusInEditable && !focusInsidePane) return;
        var fr = freeformRequest;
        if (!fr || !activeState().responseData) return;
        var rv = _ensureResponseViewerState(fr);
        rv.searchOpen = true;
        e.preventDefault();
        render();
    });

    // ---- #254 — auto-discover prompt after a successful freeform invoke ----
    //
    // Acceptance gate (all must hold or the hint stays hidden):
    //   - `fr` is a live request-builder request on the REST protocol
    //     (other protocols handle discovery via their own flows; gRPC
    //     uses reflection, MQTT scans the topic tree, …).
    //   - `fr.serverUrl` is a non-empty URL (we need an endpoint to
    //     offer discovery against).
    //   - The URL isn't already in the workspace's Sources list. If
    //     the operator already added it, schema-aware operations are
    //     already on — no point asking again.
    //   - `wasAutoDiscoverAsked(url)` returns false. Accept OR dismiss
    //     marks the URL as asked; subsequent successful calls against
    //     the same URL stay quiet.
    //   - We're on a 2xx outcome. Right now `_renderHoppResponse`
    //     only calls this when `responseData` is non-null (success path,
    //     the error path runs renderProblem), so the caller's gate is
    //     the 2xx filter.
    //
    // Returns null when any gate fails so the caller can fall through
    // without an empty wrapper node mucking up the response pane.
    function _renderAutoDiscoverHint(fr) {
        if (!fr || !isHoppRequest(fr)) return null;
        // Only REST: other protocols don't share the same "freeform
        // URL → discover endpoint" pairing — gRPC reflection is its
        // own dance, MQTT subscribes, &c.
        var pid = (fr._requestBuilder && fr._requestBuilder.protocol) || 'rest';
        if (pid !== 'rest') return null;
        var url = (fr.serverUrl || '').trim();
        if (!url) return null;
        // Already a Source — operator opted in long ago, nothing to do.
        try {
            if (typeof serverUrls !== 'undefined' && Array.isArray(serverUrls)) {
                for (var i = 0; i < serverUrls.length; i++) {
                    var existing = serverUrls[i] || '';
                    if (existing === url) return null;
                    // Strip the protocol prefix when comparing —
                    // 'rest@https://api…' and 'https://api…' point at
                    // the same endpoint as far as discovery cares.
                    if (typeof _stripUrlPrefix === 'function'
                        && _stripUrlPrefix(existing) === _stripUrlPrefix(url)) {
                        return null;
                    }
                }
            }
        } catch (_) { /* hint stays available on lookup failure */ }
        // Already asked this URL — accepted or dismissed; either way,
        // we promised not to nag.
        if (typeof wasAutoDiscoverAsked === 'function' && wasAutoDiscoverAsked(url)) {
            return null;
        }
        var wrap = el('div', {
            className: 'bowire-request-builder-discover-hint',
            role: 'status',
            'data-hint-id': 'request-builder-auto-discover'
        });
        wrap.appendChild(el('span', {
            className: 'bowire-request-builder-discover-hint-icon',
            innerHTML: svgIcon('spark')
        }));
        var msg = el('div', { className: 'bowire-request-builder-discover-hint-body' });
        msg.appendChild(el('div', {
            className: 'bowire-request-builder-discover-hint-title',
            textContent: t('rb.discover.title')
        }));
        msg.appendChild(el('div', {
            className: 'bowire-request-builder-discover-hint-sub',
            textContent: t('rb.discover.body', { url: url })
        }));
        wrap.appendChild(msg);
        // Action cluster — primary 'Auto-discover' button + the
        // 'Don't ask again' link. Both flip the asked-flag; the
        // difference is whether the URL also lands in serverUrls.
        var actions = el('div', { className: 'bowire-request-builder-discover-hint-actions' });
        actions.appendChild(el('button', {
            type: 'button',
            className: 'bowire-request-builder-discover-hint-btn',
            textContent: t('rb.discover.run'),
            title: t('rb.discover.runTitle'),
            onClick: function () { _runAutoDiscoverForUrl(url); }
        }));
        actions.appendChild(el('button', {
            type: 'button',
            className: 'bowire-request-builder-discover-hint-skip',
            textContent: t('rb.discover.never'),
            title: t('rb.discover.neverTitle'),
            onClick: function () {
                if (typeof markAutoDiscoverAsked === 'function') {
                    markAutoDiscoverAsked(url, 'skip');
                }
                render();
            }
        }));
        wrap.appendChild(actions);
        return wrap;
    }

    // Fire the existing discovery flow for `url`: park the URL as a
    // workspace Source, mark the hint as answered so we don't re-offer
    // on the next response, then call `fetchServicesForUrl` and splice
    // the returned services into the in-memory list. Reuses the same
    // refresh path the Sources rail's plug button takes (#152) so the
    // sidebar tree updates exactly as it would after a manual add.
    function _runAutoDiscoverForUrl(url) {
        if (!url) return;
        // Mark FIRST so a flaky discovery (timeout, 401, …) doesn't
        // re-trigger the prompt on the next paint — the operator
        // already answered, and a second "we tried, want to try
        // again?" prompt would feel broken.
        if (typeof markAutoDiscoverAsked === 'function') {
            markAutoDiscoverAsked(url, 'discover');
        }
        try {
            if (typeof serverUrls !== 'undefined'
                && Array.isArray(serverUrls)
                && serverUrls.indexOf(url) < 0) {
                serverUrls.push(url);
                if (typeof connectionStatuses !== 'undefined') {
                    connectionStatuses[url] = 'disconnected';
                }
                if (typeof ensureAliasForUrl === 'function') ensureAliasForUrl(url);
                if (typeof persistServerUrls === 'function') persistServerUrls();
            }
        } catch (e) {
            if (typeof toast === 'function') {
                toast(t('rb.discover.addFailed', { url: url, reason: e.message }), 'error');
            }
            render();
            return;
        }
        // Kick off discovery. refreshSourceServices(url) is the same
        // path the Sources rail's refresh button takes — surfaces a
        // delta toast when the schema is non-empty, re-renders on
        // success and on error.
        if (typeof refreshSourceServices === 'function') {
            try { refreshSourceServices(url); }
            catch (e) {
                if (typeof toast === 'function') {
                    toast(t('rb.discover.kickoffFailed', { reason: e.message }), 'error');
                }
            }
        } else if (typeof fetchServicesForUrl === 'function') {
            // Fallback if the refresh helper isn't present in this
            // host build — splice raw results into `services` and
            // re-render manually.
            Promise.resolve(fetchServicesForUrl(url)).then(function (fresh) {
                if (Array.isArray(fresh) && fresh.length
                    && typeof services !== 'undefined') {
                    services = services.concat(fresh);
                }
                render();
            }).catch(function () { render(); });
        }
        if (typeof toast === 'function') {
            toast(t('rb.discover.running', { url: url }), 'info');
        }
        render();
    }

    // ---- Top-level render entry — composes the bar + subtabs + body + response ----
    function _appendRequestBuilderInto(pane, mountId) {
        var fr = freeformRequest;
        ensureHoppState(fr);
        pane.appendChild(_renderRequestBuilder(fr));
        pane.appendChild(_renderHoppSubTabs(fr));
        pane.appendChild(_renderHoppTabBody(fr, mountId));
        // #291 Phase E — per-protocol response-pane override. Layouts
        // that provide a `renderResponse(fr)` (today: MQTT, WebSocket,
        // SSE) get their streaming frame log; everything else falls
        // through to the default REST status+body pane.
        var customResponse = (typeof _renderHoppResponseForLayout === 'function')
            ? _renderHoppResponseForLayout(fr) : null;
        pane.appendChild(customResponse || _renderHoppResponse());
    }

    // ---- Execute (Phase A wire-up) ----
    //
    // Reuses the same /api/invoke POST as freeform execute, with three
    // adaptations:
    //   1. The URL field carries the FULL request URL — merge in the
    //      Parameter rows as query string, then submit as serverUrl.
    //   2. Headers come from fr._requestBuilder.headers, plus an auth-derived
    //      Authorization header if authKind !== 'none'.
    //   3. The body is fr.body for JSON/raw or x-www-form-urlencoded
    //      from fr._requestBuilder.formBody for form mode.
    async function executeHoppRequest() {
        if (!freeformRequest) return;
        var fr = freeformRequest;
        ensureHoppState(fr);
        // #682 — the async variable sources ({{keyring.…}}, {{vault.…}} and
        // the other secret stores) are read before any protocol substitutes:
        // the whole request (URL, params, headers, auth, body, per-protocol
        // state) is one template, so every place a reference can stand is seen.
        var asyncTemplates = [];
        try { asyncTemplates.push(JSON.stringify(fr)); } catch (_) { /* nothing to prefetch */ }
        if (asyncTemplates.length > 0) {
            if (typeof window.bowirePrefetchKeyringVars === 'function') {
                try { await window.bowirePrefetchKeyringVars(asyncTemplates); } catch (e) { console.warn('[keyring-prefetch] request builder failed', e); }
            }
            if (typeof window.bowirePrefetchSecretSourceVars === 'function') {
                try { await window.bowirePrefetchSecretSourceVars(asyncTemplates); } catch (e) { console.warn('[secret-source-prefetch] request builder failed', e); }
            }
        }
        // #291 — Dispatch through the layout. Non-REST protocols install
        // their own execute handler that owns the wire conversation
        // (gRPC's UnaryAsync, MQTT's pub/sub, WS's connect/send/close,
        // SSE's EventSource lifecycle, GraphQL's wrapAsGraphQLRequest,
        // MCP's tool/resource/prompt envelope). REST falls through to
        // the original logic below by registering execute = _executeRestRequest.
        var layout = rbActiveLayout(fr);
        if (layout && typeof layout.execute === 'function' && layout.id !== 'rest') {
            try {
                await layout.execute(fr);
            } catch (e) {
                if (typeof toast === 'function') toast(t('rb.executeFailed', { protocol: layout.label, reason: e.message }), 'error');
            }
            return;
        }
        // ---- REST path (default fallback) ----
        return _executeRestRequest(fr);
    }

    async function _executeRestRequest(fr) {
        var S = activeState();
        if (!fr.serverUrl || !fr.serverUrl.trim()) {
            if (typeof toast === 'function') toast(t('rb.needsUrl'), 'error');
            return;
        }
        if (!fr.method) fr.method = 'GET';

        // Resolve {{var}} in URL.
        var urlBase = fr.serverUrl;
        try {
            if (typeof substituteVars === 'function') urlBase = substituteVars(fr.serverUrl);
        } catch (_) { /* keep raw */ }
        var urlWithParams = _composeUrlWithParams(urlBase, fr._requestBuilder.params);

        // Compose headers — library sets, then the KV table on top, then
        // auth derivation. #95: the library sits underneath so a row the
        // operator can see in the Metadata tab always wins. The
        // substitution loop below covers library values too, which is why
        // no hook is passed here.
        var headers = (typeof effectiveRequestHeaderObject === 'function')
            ? effectiveRequestHeaderObject(fr._requestBuilder.headers)
            : _kvToObject(fr._requestBuilder.headers);
        // Resolve {{var}} inside header values.
        Object.keys(headers).forEach(function (k) {
            try {
                if (typeof substituteVars === 'function') headers[k] = substituteVars(headers[k]);
            } catch (_) { /* leave raw */ }
        });
        if (fr._requestBuilder.authKind === 'bearer' && fr._requestBuilder.authData.token) {
            var tok = fr._requestBuilder.authData.token;
            try { if (typeof substituteVars === 'function') tok = substituteVars(tok); } catch (_) { /* keep raw */ }
            headers['Authorization'] = 'Bearer ' + tok;
        } else if (fr._requestBuilder.authKind === 'basic') {
            var u = fr._requestBuilder.authData.username || '';
            var p = fr._requestBuilder.authData.password || '';
            try {
                if (typeof substituteVars === 'function') {
                    u = substituteVars(u);
                    p = substituteVars(p);
                }
            } catch (_) { /* keep raw */ }
            try { headers['Authorization'] = 'Basic ' + btoa(u + ':' + p); }
            catch (_) { /* btoa fails on non-Latin chars; skip silently */ }
        } else if (fr._requestBuilder.authKind === 'apikey' && fr._requestBuilder.authData.key) {
            var ak = fr._requestBuilder.authData.key.trim();
            var av = fr._requestBuilder.authData.value || '';
            try { if (typeof substituteVars === 'function') av = substituteVars(av); } catch (_) { /* keep raw */ }
            headers[ak] = av;
        }

        // Compose body.
        var bodyStr = '';
        var verb = fr.method.toUpperCase();
        var verbHasBody = ['POST', 'PUT', 'PATCH', 'DELETE'].indexOf(verb) >= 0;
        if (verbHasBody) {
            if (fr._requestBuilder.bodyMode === 'form') {
                var formObj = _kvToObject(fr._requestBuilder.formBody || []);
                var formParts = [];
                Object.keys(formObj).forEach(function (k) {
                    formParts.push(encodeURIComponent(k) + '=' + encodeURIComponent(formObj[k]));
                });
                bodyStr = formParts.join('&');
                if (!headers['Content-Type']) headers['Content-Type'] = 'application/x-www-form-urlencoded';
            } else if (fr._requestBuilder.bodyMode === 'binary') {
                // Binary upload not yet wired to /api/invoke; surface
                // a hint so the operator knows the path needs work.
                if (typeof toast === 'function') {
                    toast(t('rb.binaryNotWired'), 'info');
                }
                bodyStr = '';
            } else {
                var rawBody = fr.body || '';
                try { if (typeof substituteVars === 'function') rawBody = substituteVars(rawBody); } catch (_) { /* keep raw */ }
                bodyStr = rawBody;
                if (fr._requestBuilder.bodyMode === 'json' && !headers['Content-Type']) {
                    headers['Content-Type'] = 'application/json';
                }
            }
        }

        // Run pre-script (best-effort; non-fatal). We pass a minimal
        // ctx that mirrors #126's shape — sufficient for header /
        // body / vars mutation.
        var preCtx = {
            request: { url: urlWithParams, method: verb, headers: headers, body: bodyStr },
            env: {
                get: function (k) { try { return getMergedVars()[k]; } catch (_) { return undefined; } },
                set: function (k, v) {
                    try {
                        if (typeof setActiveEnvVar === 'function') setActiveEnvVar(k, v);
                    } catch (_) { /* best-effort */ }
                }
            },
            vars: {
                captured: (typeof window !== 'undefined' && window.__bowire_captured)
                    ? window.__bowire_captured : (window.__bowire_captured = {})
            },
            log: function () { try { console.log.apply(console, ['[request-builder-pre]'].concat([].slice.call(arguments))); } catch (_) {} },
            assert: { ok: function (v, m) { if (!v) throw new Error(m || 'assert.ok failed'); } }
        };
        if (fr._requestBuilder.preScript && fr._requestBuilder.preScript.trim()) {
            try {
                // eslint-disable-next-line no-new-func
                new Function('ctx', fr._requestBuilder.preScript)(preCtx);
                // Pick up any mutations.
                urlWithParams = preCtx.request.url || urlWithParams;
                headers = preCtx.request.headers || headers;
                bodyStr = preCtx.request.body || bodyStr;
            } catch (e) {
                if (typeof toast === 'function') toast(t('rb.preScriptFailed', { reason: e.message }), 'error');
                return;
            }
        }

        S.isExecuting = true;
        S.responseData = null;
        S.responseError = null;
        // #302 — drop the previous response's meta so the strip doesn't
        // show stale status / duration / size during the new in-flight
        // request. Toggle state on the viewer survives (it's the
        // operator's preference, not data).
        try { if (fr._requestBuilder) fr._requestBuilder.lastResponseMeta = null; }
        catch (_) { /* leaving stale meta is acceptable on failure */ }
        if (typeof markJobActive === 'function') markJobActive('request-builder', verb);
        render();

        var fullName = verb + ' ' + urlWithParams;
        if (typeof addConsoleEntry === 'function') {
            addConsoleEntry({ type: 'request', method: fullName, body: verbHasBody ? bodyStr : '' });
        }

        // #290 — capture status + duration for the history entry that
        // lands after the response (or error) comes back. The history
        // bucket persists what we know about the OUTCOME, not the full
        // response body — that's diagnosis-grade overhead we skip.
        var historyOutcome = { status: null, durationMs: null, ok: false };
        var historyStartMs = performance.now();

        try {
            var url = config.prefix + '/api/invoke?serverUrl=' + encodeURIComponent(urlWithParams);
            var invokeBody = {
                service: '',
                method: verb,
                messages: [verbHasBody ? bodyStr : '{}'],
                metadata: Object.keys(headers).length > 0 ? headers : null,
                protocol: 'rest'
            };
            // #290 — Binary upload via /api/invoke. We carry the bytes
            // base64-in-JSON rather than introducing a multipart endpoint
            // (decision documented at the top of executeHoppRequest +
            // mirrored on the server side BowireInvokeEndpoints.InvokeRequest).
            // Trade-off: ~33% wire overhead vs. multipart, but no new
            // endpoint, no Content-Type-sniffing branch in the existing
            // POST handler, and the existing JSON body inspection in the
            // proxy / recording / telemetry pipeline keeps working
            // verbatim. Larger uploads (>10MB) should switch to a dedicated
            // streaming endpoint — out of scope here.
            if (verbHasBody && fr._requestBuilder.bodyMode === 'binary' && fr._requestBuilder._binaryRef) {
                try {
                    var fileRef = fr._requestBuilder._binaryRef;
                    var bytes = await fileRef.arrayBuffer();
                    invokeBody.bodyBinary = _arrayBufferToBase64(bytes);
                    invokeBody.bodyBinaryContentType = fileRef.type || 'application/octet-stream';
                    invokeBody.bodyBinaryName = fileRef.name || fr._requestBuilder.binaryName || '';
                    // Replace the placeholder JSON message with an empty
                    // object so the protocol plugin doesn't try to parse
                    // the binary as JSON; the binary bucket is consulted
                    // by the server before falling back to messages[0].
                    invokeBody.messages = ['{}'];
                    if (!headers['Content-Type']) {
                        headers['Content-Type'] = fileRef.type || 'application/octet-stream';
                        invokeBody.metadata = headers;
                    }
                } catch (e) {
                    if (typeof toast === 'function') toast(t('rb.binaryReadFailed', { reason: e.message }), 'error');
                    S.isExecuting = false;
                    if (typeof markJobDone === 'function') markJobDone('request-builder', verb);
                    render();
                    return;
                }
            }
            var resp = await fetch(url, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(invokeBody)
            });
            var result = await resp.json();
            historyOutcome.durationMs = result && result.duration_ms != null
                ? result.duration_ms
                : Math.round(performance.now() - historyStartMs);
            if (result.title) {
                S.responseError = result;
                historyOutcome.status = (result.status != null ? result.status : 'Error');  // i18n-exempt: status label, carried on the console entry and the run summary
                historyOutcome.ok = false;
                if (typeof addConsoleEntry === 'function') {
                    addConsoleEntry({ type: 'error', method: fullName, status: 'Error',  // i18n-exempt: status token, and what the row's colour is decided on
                        body: typeof richErrorDetail === 'function'
                            ? richErrorDetail(result, t('console.body.requestFailed')) : (result.detail || result.title) });
                }
            } else {
                S.responseData = result.response;
                historyOutcome.status = result.status || 'OK';
                historyOutcome.ok = true;
                // #302 — stash status / duration / headers on the per-fr
                // bucket so the response viewer's status meta strip,
                // Headers tab, and download path can read them without
                // re-issuing the request.
                try {
                    if (!fr._requestBuilder) ensureHoppState(fr);
                    fr._requestBuilder.lastResponseMeta = {
                        status: result.status != null ? result.status : null,
                        durationMs: historyOutcome.durationMs,
                        headers: (result.metadata && typeof result.metadata === 'object') ? result.metadata : {},
                        bytes: jsonViewerByteLength(result.response)
                    };
                } catch (_) { /* leave the strip empty rather than crash render */ }
                if (typeof captureResponse === 'function' && result.response) captureResponse(result.response);
                if (typeof addConsoleEntry === 'function') {
                    addConsoleEntry({ type: 'response', method: fullName,
                        status: result.status, body: result.response });
                }

                // Post-script — runs AFTER the wire response lands.
                if (fr._requestBuilder.postScript && fr._requestBuilder.postScript.trim()) {
                    var postCtx = {
                        response: {
                            status: result.status,
                            body: result.response,
                            durationMs: result.duration_ms || 0
                        },
                        env: preCtx.env,
                        vars: preCtx.vars,
                        log: function () { try { console.log.apply(console, ['[request-builder-post]'].concat([].slice.call(arguments))); } catch (_) {} },
                        assert: preCtx.assert
                    };
                    try {
                        // eslint-disable-next-line no-new-func
                        new Function('ctx', fr._requestBuilder.postScript)(postCtx);
                    } catch (e) {
                        if (typeof toast === 'function') toast(t('rb.postScriptFailed', { reason: e.message }), 'error');
                    }
                }
            }
        } catch (e) {
            S.responseError = e.message;
            historyOutcome.status = 'NetworkError';  // i18n-exempt: status label, carried on the console entry and the run summary
            historyOutcome.ok = false;
            historyOutcome.durationMs = Math.round(performance.now() - historyStartMs);
            if (typeof addConsoleEntry === 'function') {
                addConsoleEntry({ type: 'error', method: fullName, status: 'NetworkError', body: e.message });  // i18n-exempt: status token, and what the row's colour is decided on
            }
        }

        // #290 — persist a history snapshot for this execution. We do
        // this regardless of success/error so the operator can see what
        // last failed too. Push is wrapped to avoid a localStorage
        // failure cascading into the response render path.
        try { pushHoppHistoryEntry(fr, historyOutcome); }
        catch (e) { console.warn('[request-builder-history] push failed', e); }

        // v2.2 T3 — coverage recording. Compose-rail requests don't
        // resolve to a discovered service/method most of the time
        // (they're freeform URLs), so we synthesise a methodId from
        // the verb + URL so the run is queryable from the Settings →
        // Data view. When the user originally bound the freeform to
        // a discovered method (fr.discoveredService / fr.discoveredMethod
        // — set by the "Save as method tab" flow), we use that
        // canonical id so the chip lights up on the sidebar method.
        if (typeof safeRecordMethodRun === 'function') {
            var _composeOutcome;
            if (historyOutcome.status == null || historyOutcome.status === 'NetworkError') _composeOutcome = 'error';
            else if (historyOutcome.ok) _composeOutcome = 'ok';
            else _composeOutcome = 'fail';
            var _composeSvc = fr.discoveredService || '';
            var _composeMth = fr.discoveredMethod  || verb;
            var _composeId  = (_composeSvc && _composeMth)
                ? null
                : ('compose::' + verb + ' ' + (fr.serverUrl || '(no-url)'));
            safeRecordMethodRun({
                service: _composeSvc,
                method:  _composeMth,
                methodId: _composeId,
                source: 'compose',
                startedAt: Date.now() - (historyOutcome.durationMs || 0),
                durationMs: historyOutcome.durationMs || 0,
                outcome: _composeOutcome,
                errorMessage: (S.responseError && typeof S.responseError === 'object' && S.responseError.title)
                    ? S.responseError.title
                    : (typeof S.responseError === 'string' ? S.responseError : null)
            });
        }

        S.isExecuting = false;
        if (typeof markJobDone === 'function') markJobDone('request-builder', verb);
        render();
    }

    // ---- #290 — Execute as benchmark ----
    //
    // Snapshot the bar's current request shape into a method-style
    // benchmark target, build a single-phase envelope (defaults: 4
    // concurrent virtual users × 30 iterations — a reasonable smoke
    // probe; the operator can tune via the Benchmarks rail's detail
    // pane after the run lands), drop into the Benchmarks rail so the
    // existing detail pane + result histogram render the result, then
    // kick off runBenchmarkSpec. Reuses the same /api/invoke wire path
    // executeHoppRequest does — same auth, same params merging, same
    // metadata shape — so the benchmark's numbers actually reflect
    // what a one-shot Execute would produce.
    function runHoppAsBenchmark(fr) {
        ensureHoppState(fr);
        if (!fr.serverUrl || !fr.serverUrl.trim()) {
            if (typeof toast === 'function') toast(t('rb.bench.needsUrl'), 'error');
            return;
        }
        if (typeof createBenchmarkSpec !== 'function'
            || typeof runBenchmarkSpec !== 'function') {
            if (typeof toast === 'function') {
                toast(t('rb.bench.notLoaded'), 'error');
            }
            return;
        }

        // Resolve vars + merge params into the URL so the benchmark
        // target carries the SAME effective URL the bar would send.
        // Otherwise a {{baseUrl}} would be re-substituted per iteration
        // (which is fine but unnecessary churn — and a Parameter row
        // typed into the bar would be missed because the benchmark
        // runner only looks at target.body / target.metadata).
        var resolvedUrl = fr.serverUrl;
        try {
            if (typeof substituteVars === 'function') {
                resolvedUrl = substituteVars(fr.serverUrl);
            }
        } catch (_) { /* keep raw */ }
        var urlWithParams = _composeUrlWithParams(resolvedUrl, fr._requestBuilder.params || []);

        // Auth-derived headers — same logic as executeHoppRequest, just
        // applied to the snapshot rather than the in-flight request.
        var headers = (typeof effectiveRequestHeaderObject === 'function')
            ? effectiveRequestHeaderObject(fr._requestBuilder.headers || [], {
                substituteLibrary: typeof substituteVars === 'function' ? substituteVars : null
            })
            : _kvToObject(fr._requestBuilder.headers || []);
        if (fr._requestBuilder.authKind === 'bearer' && fr._requestBuilder.authData.token) {
            headers['Authorization'] = 'Bearer ' + fr._requestBuilder.authData.token;
        } else if (fr._requestBuilder.authKind === 'basic') {
            var u = fr._requestBuilder.authData.username || '';
            var p = fr._requestBuilder.authData.password || '';
            try { headers['Authorization'] = 'Basic ' + btoa(u + ':' + p); }
            catch (_) { /* non-Latin chars; skip */ }
        } else if (fr._requestBuilder.authKind === 'apikey' && fr._requestBuilder.authData.key) {
            headers[fr._requestBuilder.authData.key.trim()] = fr._requestBuilder.authData.value || '';
        }

        var verb = (fr.method || 'GET').toUpperCase();
        var bodyStr = '{}';
        var verbHasBody = ['POST', 'PUT', 'PATCH', 'DELETE'].indexOf(verb) >= 0;
        if (verbHasBody) {
            if (fr._requestBuilder.bodyMode === 'form') {
                var formObj = _kvToObject(fr._requestBuilder.formBody || []);
                var formParts = [];
                Object.keys(formObj).forEach(function (k) {
                    formParts.push(encodeURIComponent(k) + '=' + encodeURIComponent(formObj[k]));
                });
                bodyStr = formParts.join('&');
                if (!headers['Content-Type']) headers['Content-Type'] = 'application/x-www-form-urlencoded';
            } else if (fr._requestBuilder.bodyMode === 'binary') {
                // Binary bodies don't survive into the benchmark spec —
                // the file ref is transient and the spec persists across
                // reloads. Operator gets a clear message rather than a
                // silently-empty body the benchmark would happily hammer
                // the upstream with.
                if (typeof toast === 'function') {
                    toast(t('rb.bench.noBinary'), 'info');
                }
                return;
            } else {
                bodyStr = fr.body || '';
                if (fr._requestBuilder.bodyMode === 'json' && !headers['Content-Type']) {
                    headers['Content-Type'] = 'application/json';
                }
            }
        }

        // Method-style target carrying the resolved URL + verb + headers
        // + body. service='' tells the protocol plugin "freeform URL,
        // no schema lookup needed" — same shape as executeHoppRequest
        // sends to /api/invoke.
        var target = {
            type: 'method',
            service: '',
            method: verb,
            protocol: 'rest',
            body: bodyStr,
            metadata: headers,
            // serverUrl: pinned via the spec name so the benchmark
            // runner picks it up through legacy mirror fields (see
            // _invokeBenchmarkTarget). The runner reads target.serverUrl
            // → serverUrlParamForService(...) — null falls back to the
            // workspace's default. Pin the actual URL so per-iteration
            // routing is unambiguous.
            serverUrl: urlWithParams
        };

        // Defaults — 4 VUs × 30 iterations. Quick to run (~120 calls,
        // ~2-3s on a local upstream), small enough to not flood a
        // shared staging env. The operator can tune in the detail
        // pane after the spec lands.
        var spec = createBenchmarkSpec({
            name: 'Hopp: ' + verb + ' ' + (resolvedUrl || '(no url)'),
            targets: [target],
            phases: [{ vus: 4, totalIterations: 30 }],
            mode: 'sequential'
        });

        // Switch the workbench into Benchmarks-rail mode so the
        // detail pane + result charts are visible while the run lands.
        // railMode is the canonical sidebar state (see render-sidebar.js).
        try {
            if (typeof railMode !== 'undefined') {
                // eslint-disable-next-line no-undef
                railMode = 'benchmarks';
                try { localStorage.setItem('bowire_rail_mode', 'benchmarks'); }
                catch { /* ignore */ }
            }
        } catch (_) { /* non-fatal */ }
        if (typeof benchmarksSelectedId !== 'undefined') {
            // Direct write — same pattern the sidebar 'New benchmark'
            // button uses. setMode + selecting the spec puts the
            // operator in the right place to watch the bars fill.
            // eslint-disable-next-line no-undef
            benchmarksSelectedId = spec.id;
        }
        if (typeof toast === 'function') {
            toast(t('rb.bench.running', { verb: verb }), 'info');
        }
        render();

        // Fire-and-forget — runBenchmarkSpec is async; we don't await
        // it because the render() above already painted the empty
        // spec into the rail, and the runner's onProgress callback
        // re-renders as results land.
        try {
            runBenchmarkSpec(spec, function () { render(); });
        } catch (e) {
            if (typeof toast === 'function') toast(t('rb.bench.failed', { reason: e.message }), 'error');
        }
    }

    // #290 — Base64 encode a binary buffer for transport via the
    // /api/invoke JSON envelope. Streaming/large-payload uploads
    // should go through a dedicated multipart endpoint instead; the
    // base64 path is appropriate for typical Request-builder uploads
    // (a config file, an image, a serialized proto message).
    function _arrayBufferToBase64(buf) {
        var bytes = new Uint8Array(buf);
        // Chunked btoa to dodge call-stack limits on multi-MB blobs.
        var chunkSize = 0x8000;
        var binStr = '';
        for (var i = 0; i < bytes.length; i += chunkSize) {
            binStr += String.fromCharCode.apply(null,
                bytes.subarray(i, Math.min(i + chunkSize, bytes.length)));
        }
        return btoa(binStr);
    }

    // ---- Outside-click close for menus ----
    //
    // Wire a document-level click that closes the method dropdown and
    // the send caret menu when the user clicks outside them. Mounted
    // once at init time; the prologue's IIFE only runs this fragment
    // once per page load so it's safe to attach unconditionally.
    document.addEventListener('click', function (e) {
        var changed = false;
        if (rbMethodMenuOpen) {
            var mwrap = e.target.closest && e.target.closest('.bowire-request-builder-method-wrap');
            if (!mwrap) { rbMethodMenuOpen = false; changed = true; }
        }
        if (rbSendMenuOpen) {
            var swrap = e.target.closest && e.target.closest('.bowire-request-builder-send-wrap');
            if (!swrap) { rbSendMenuOpen = false; changed = true; }
        }
        // #290 — history dropdown closes on outside click, same shape.
        if (rbHistoryMenuOpen) {
            var hwrap = e.target.closest && e.target.closest('.bowire-request-builder-history-wrap');
            if (!hwrap) { rbHistoryMenuOpen = false; changed = true; }
        }
        // #291 — protocol dropdown shares the same outside-click pattern.
        if (rbProtocolMenuOpen) {
            var pwrap = e.target.closest && e.target.closest('.bowire-request-builder-protocol-wrap');
            if (!pwrap) { rbProtocolMenuOpen = false; changed = true; }
        }
        if (changed) render();
    });

    // ============================================================
    // #291 — Per-protocol layout descriptors (rbLayouts registry)
    // ============================================================
    //
    // Each descriptor wires the bar's generic shell to a wire-specific
    // surface: which 2nd control to show, which sub-tabs to expose, how
    // to render each tab, what label to put on the execute button, and
    // how to perform the call. The shell calls these — there is no
    // per-protocol branching in the bar render path itself.

    // ---- REST descriptor ----
    //
    // Wraps the pre-#291 behaviour bit-for-bit. The tab body uses the
    // existing helpers (_renderHopp*Tab) which read fr._requestBuilder
    // directly — REST keeps writing to the request-level slots
    // (.params, .headers, .body, .bodyMode) rather than to the
    // per-protocol scratch bag, because those slots feed the existing
    // /api/invoke wire path and the benchmark snapshot.
    registerRequestBuilderLayout({
        id: 'rest',
        label: 'REST',
        urlPlaceholderKey: 'rb.urlPlaceholder',
        defaults: function () { return {}; },
        secondControl: function (fr) { return _renderRestMethodDropdown(fr); },
        subTabs: function (fr) {
            return [
                { id: 'parameter', labelKey: 'rb.tab.parameter',
                  badge: function (f) { return _activeKvCount(f._requestBuilder.params); } },
                { id: 'body',      labelKey: 'rb.tab.body' },
                { id: 'header',    labelKey: 'rb.tab.header',
                  badge: function (f) { return _activeKvCount(f._requestBuilder.headers); } }
            ].concat(RB_COMMON_TAIL_TABS);
        },
        renderTab: function (fr, tabId) {
            switch (tabId) {
                case 'parameter': return _renderHoppKvTable(fr._requestBuilder.params, {
                    keyPlaceholder: t('rb.tab.parameter'), valuePlaceholder: t('rb.kv.value'), descPlaceholder: t('rb.kv.description')
                });
                case 'header':    return _renderHoppKvTable(fr._requestBuilder.headers, {
                    headerLibrary: true,
                    keyPlaceholder: t('rb.tab.header'), valuePlaceholder: t('rb.kv.value'), descPlaceholder: t('rb.kv.description')
                });
                case 'body':      return _renderHoppBodyTab(fr);
                default:          return _renderCommonTabBody(fr, tabId);
            }
        },
        executeLabel: function () { return t('main.execute'); },
        execute: function (fr) { return _executeRestRequest(fr); }
    });

    // ---- gRPC descriptor (Phase B) ----
    //
    // Bar shape: [gRPC ▾] [Service/Method ▾] [URL] [Execute].
    // Sub-tabs: Message · Metadata · Auth · Deadline · Pre · Post · Vars.
    // The service/method picker reads from `services` (the discovered
    // set populated by api.js's fetchServices()); when no schema is
    // discovered the operator can type `Service/Method` freehand.
    registerRequestBuilderLayout({
        id: 'grpc',
        label: 'gRPC',
        urlPlaceholderKey: 'rbGrpc.urlPlaceholder',
        defaults: function () {
            return {
                service: '',     // e.g. 'UserService'
                method:  '',     // e.g. 'GetUser'
                message: '{}',   // proto-typed JSON message
                metadata: [],    // KV rows for gRPC metadata
                deadlineMs: 30000
            };
        },
        secondControl: function (fr) { return _renderGrpcMethodPicker(fr); },
        subTabs: function (fr) {
            return [
                { id: 'message',  labelKey: 'rb.tab.message'  },
                { id: 'metadata', labelKey: 'rb.tab.metadata',
                  badge: function (f) { return _activeKvCount(rbProtoState(f).metadata); } },
                { id: 'auth',     labelKey: 'rb.tab.auth' },
                { id: 'deadline', labelKey: 'rb.tab.deadline' },
                { id: 'pre',      labelKey: 'rb.tab.pre' },
                { id: 'post',     labelKey: 'rb.tab.post' },
                { id: 'vars',     labelKey: 'rb.tab.vars' }
            ];
        },
        renderTab: function (fr, tabId) {
            var ps = rbProtoState(fr);
            switch (tabId) {
                case 'message':  return _renderGrpcMessageTab(fr, ps);
                case 'metadata': return _renderHoppKvTable(ps.metadata, {
                    headerLibrary: true,
                    keyPlaceholder: t('rb.kv.metadata'), valuePlaceholder: t('rb.kv.value'), descPlaceholder: t('rb.kv.description')
                });
                case 'deadline': return _renderGrpcDeadlineTab(fr, ps);
                default:         return _renderCommonTabBody(fr, tabId);
            }
        },
        executeLabel: function () { return t('main.execute'); },
        execute: function (fr) { return _executeGrpcRequest(fr); }
    });

    // ---- MCP descriptor (Phase B) ----
    //
    // Bar shape: [MCP ▾] [Tool / Resource / Prompt ▾] [URL] [Execute].
    // The MCP protocol plugin server-side is keyed on `protocol: 'mcp'`
    // through /api/invoke; this layout wraps the request shape into the
    // typed envelope the plugin expects.
    registerRequestBuilderLayout({
        id: 'mcp',
        label: 'MCP',
        urlPlaceholder: 'https://mcp.example.com  •  or http://localhost:5080/api/mcp',
        defaults: function () {
            return {
                method: 'tool',   // 'tool' | 'resource' | 'prompt'
                name: '',         // tool / resource / prompt name
                arguments: '{}',  // JSON arguments
                metadata: []
            };
        },
        secondControl: function (fr) { return _renderMcpKindPicker(fr); },
        subTabs: function (fr) {
            return [
                { id: 'arguments', labelKey: 'rb.tab.arguments' },
                { id: 'headers',   labelKey: 'rb.tab.headers',
                  badge: function (f) { return _activeKvCount(rbProtoState(f).metadata); } },
                { id: 'auth',      labelKey: 'rb.tab.auth' },
                { id: 'pre',       labelKey: 'rb.tab.pre' },
                { id: 'post',      labelKey: 'rb.tab.post' },
                { id: 'vars',      labelKey: 'rb.tab.vars' }
            ];
        },
        renderTab: function (fr, tabId) {
            var ps = rbProtoState(fr);
            switch (tabId) {
                case 'arguments': return _renderMcpArgumentsTab(fr, ps);
                case 'headers':   return _renderHoppKvTable(ps.metadata, {
                    headerLibrary: true,
                    keyPlaceholder: t('rb.tab.header'), valuePlaceholder: t('rb.kv.value'), descPlaceholder: t('rb.kv.description')
                });
                default:          return _renderCommonTabBody(fr, tabId);
            }
        },
        executeLabel: function () { return t('main.execute'); },
        execute: function (fr) { return _executeMcpRequest(fr); }
    });

    // ---- MQTT descriptor (Phase C) ----
    //
    // Bar shape: [MQTT ▾] [Publish/Subscribe ▾] [Broker URL] [Publish|Subscribe].
    // Publish is fire-and-forget. Subscribe opens a streaming
    // connection — the response pane shows the incoming message log.
    registerRequestBuilderLayout({
        id: 'mqtt',
        label: 'MQTT',
        urlPlaceholderKey: 'rbMqtt.urlPlaceholder',
        defaults: function () {
            return {
                action: 'publish',  // 'publish' | 'subscribe'
                topic: '',
                payload: '',
                qos: 0,
                retain: false,
                metadata: []        // KV — connection options / auth tokens
            };
        },
        secondControl: function (fr) { return _renderMqttActionPicker(fr); },
        subTabs: function (fr) {
            return [
                { id: 'topic',   labelKey: 'rb.tab.topic'   },
                { id: 'payload', labelKey: 'rb.tab.payload' },
                { id: 'qos',     label: 'QoS'     },  // i18n-exempt: protocol vocabulary: the word names something outside Bowire's own text
                { id: 'auth',    labelKey: 'rb.tab.auth' },
                { id: 'pre',     labelKey: 'rb.tab.pre' },
                { id: 'post',    labelKey: 'rb.tab.post' },
                { id: 'vars',    labelKey: 'rb.tab.vars' }
            ];
        },
        renderTab: function (fr, tabId) {
            var ps = rbProtoState(fr);
            switch (tabId) {
                case 'topic':   return _renderMqttTopicTab(fr, ps);
                case 'payload': return _renderMqttPayloadTab(fr, ps);
                case 'qos':     return _renderMqttQosTab(fr, ps);
                default:        return _renderCommonTabBody(fr, tabId);
            }
        },
        executeLabel: function (fr) {
            var ps = rbProtoState(fr);
            if (ps.action === 'subscribe') {
                return rbConnState.mqttSubscribed ? 'Unsubscribe' : 'Subscribe';  // i18n-exempt: protocol vocabulary: the word names something outside Bowire's own text
            }
            return 'Publish';  // i18n-exempt: protocol vocabulary: the word names something outside Bowire's own text
        },
        execute: function (fr) { return _executeMqttRequest(fr); }
    });

    // ---- WebSocket descriptor (Phase C) ----
    //
    // Long-lived connection lifecycle: Connect → Connected → Send → Disconnect.
    // The execute button cycles label per state. Frame log lives on
    // rbConnState.wsFrames and renders in the response pane.
    registerRequestBuilderLayout({
        id: 'websocket',
        label: 'WebSocket',  // i18n-exempt: protocol vocabulary: the word names something outside Bowire's own text
        urlPlaceholder: 'wss://echo.websocket.events  •  or ws://localhost:5080',
        defaults: function () {
            return {
                frame: '',         // outgoing frame editor content
                metadata: [],      // Headers KV (Sec-WebSocket-Protocol, &c.)
                subprotocols: ''   // optional list of sub-protocols
            };
        },
        secondControl: function (fr) { return _renderWsConnectControl(fr); },
        subTabs: function (fr) {
            return [
                { id: 'frame',   labelKey: 'rb.tab.frame'   },
                { id: 'headers', labelKey: 'rb.tab.headers',
                  badge: function (f) { return _activeKvCount(rbProtoState(f).metadata); } },
                { id: 'auth',    labelKey: 'rb.tab.auth' },
                { id: 'pre',     labelKey: 'rb.tab.pre' },
                { id: 'post',    labelKey: 'rb.tab.post' },
                { id: 'vars',    labelKey: 'rb.tab.vars' }
            ];
        },
        renderTab: function (fr, tabId) {
            var ps = rbProtoState(fr);
            switch (tabId) {
                case 'frame':   return _renderWsFrameTab(fr, ps);
                case 'headers': return _renderHoppKvTable(ps.metadata, {
                    headerLibrary: true,
                    keyPlaceholder: t('rb.tab.header'), valuePlaceholder: t('rb.kv.value'), descPlaceholder: t('rb.kv.description')
                });
                default:        return _renderCommonTabBody(fr, tabId);
            }
        },
        executeLabel: function () {
            if (rbConnState.wsSocket && rbConnState.wsState === 'open') return t('rb.ws.sendFrame');
            if (rbConnState.wsState === 'connecting')                   return t('rb.ws.connecting');
            if (rbConnState.wsSocket)                                   return t('channel.disconnect');
            return t('channel.connect');
        },
        execute: function (fr) { return _executeWsRequest(fr); }
    });

    // ---- SSE descriptor (Phase C) ----
    //
    // EventSource-driven streaming. Connect opens; subsequent events
    // append to rbConnState.sseEvents which the response pane renders.
    registerRequestBuilderLayout({
        id: 'sse',
        label: 'SSE',
        urlPlaceholder: 'https://example.com/events  •  EventSource endpoint',
        defaults: function () {
            return {
                metadata: [],
                reconnectMs: 3000,
                withCredentials: false
            };
        },
        secondControl: function () { return null; },
        subTabs: function (fr) {
            return [
                { id: 'headers',   labelKey: 'rb.tab.headers',
                  badge: function (f) { return _activeKvCount(rbProtoState(f).metadata); } },
                { id: 'auth',      labelKey: 'rb.tab.auth' },
                { id: 'reconnect', labelKey: 'rb.tab.reconnect' },
                { id: 'pre',       labelKey: 'rb.tab.pre' },
                { id: 'post',      labelKey: 'rb.tab.post' },
                { id: 'vars',      labelKey: 'rb.tab.vars' }
            ];
        },
        renderTab: function (fr, tabId) {
            var ps = rbProtoState(fr);
            switch (tabId) {
                case 'headers':   return _renderHoppKvTable(ps.metadata, {
                    headerLibrary: true,
                    keyPlaceholder: t('rb.tab.header'), valuePlaceholder: t('rb.kv.value'), descPlaceholder: t('rb.kv.description')
                });
                case 'reconnect': return _renderSseReconnectTab(fr, ps);
                default:          return _renderCommonTabBody(fr, tabId);
            }
        },
        executeLabel: function () {
            return rbConnState.sseSource ? t('channel.disconnect') : t('channel.connect');
        },
        execute: function (fr) { return _executeSseRequest(fr); }
    });


    // ---- GraphQL descriptor (Phase D, #292) ----
    //
    // Bar shape: [GraphQL v] [Query/Mutation/Subscription v] [Endpoint] [Send].
    //
    // The operation is written here rather than derived from a discovered
    // schema: a builder tab is standalone, the way the gRPC and MCP tabs
    // are. The plugin takes { query, variables } verbatim, so what is typed
    // is what is sent.
    registerRequestBuilderLayout({
        id: 'graphql',
        label: 'GraphQL',  // i18n-exempt: protocol vocabulary: the word names something outside Bowire's own text
        urlPlaceholder: 'https://api.example.com/graphql',
        defaults: function () {
            return {
                operation: 'query',   // 'query' | 'mutation' | 'subscription'
                query: '',
                variables: '{}',
                // #710 - which operation of a multi-operation document to
                // run. Empty while the document declares at most one: the
                // plugin resolves that case by parsing the document.
                operationName: '',
                // Upload rows: { path, name, contentType, _ref }. The File
                // itself lives on _ref and is deliberately NOT persisted —
                // same rule the REST binary body already follows, because a
                // File reference does not survive a reload.
                files: [],
                metadata: []
            };
        },
        secondControl: function (fr) { return _renderGraphQLOperationPicker(fr); },
        subTabs: function (fr) {
            return [
                { id: 'query',     labelKey: 'rb.tab.query'     },
                { id: 'variables', labelKey: 'rb.tab.variables' },
                { id: 'files',     labelKey: 'rb.tab.files',
                  badge: function (f) { return (rbProtoState(f).files || []).length; } },
                { id: 'headers',   labelKey: 'rb.tab.headers',
                  badge: function (f) { return _activeKvCount(rbProtoState(f).metadata); } },
                { id: 'auth',      labelKey: 'rb.tab.auth' },
                { id: 'pre',       labelKey: 'rb.tab.pre' },
                { id: 'post',      labelKey: 'rb.tab.post' },
                { id: 'vars',      labelKey: 'rb.tab.vars' }
            ];
        },
        renderTab: function (fr, tabId) {
            var ps = rbProtoState(fr);
            switch (tabId) {
                case 'query':     return _renderGraphQLQueryTab(fr, ps);
                case 'variables': return _renderGraphQLVariablesTab(fr, ps);
                case 'files':     return _renderGraphQLFilesTab(fr, ps);
                case 'headers':   return _renderHoppKvTable(ps.metadata, {
                    headerLibrary: true,
                    keyPlaceholder: t('rb.tab.header'), valuePlaceholder: t('rb.kv.value'), descPlaceholder: t('rb.kv.description')
                });
                default:          return _renderCommonTabBody(fr, tabId);
            }
        },
        executeLabel: function (fr) {
            // Same shape as the MQTT subscribe button: a subscription is a
            // toggle, a query or mutation is a one-shot send.
            if (rbProtoState(fr).operation === 'subscription') {
                return rbConnState.gqlSubscribed ? 'Unsubscribe' : 'Subscribe';  // i18n-exempt: protocol vocabulary: the word names something outside Bowire's own text
            }
            return t('main.execute');
        },
        execute: function (fr) { return _executeGraphQLRequest(fr); }
    });


    // ---- Ctrl+L global shortcut (Phase F) ----
    //
    // Wired in init.js's keydown dispatcher — see the case for 'l'
    // there. Post-#293 the handler calls gotoComposeAndSpawn() (in
    // compose-rail.js) which switches to the Compose rail and spawns a
    // fresh request-builder tab — replacing the pre-#293 path that
    // called startHoppRequest() and dumped the builder into Discover.
