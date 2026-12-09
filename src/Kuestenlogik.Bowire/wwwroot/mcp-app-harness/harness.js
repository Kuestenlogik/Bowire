// #1071 — the MCP App harness: one app, hosted the way the workbench's
// response pane hosts it (mcp-apps.js), for a test. Every message exchanged
// with the app is reported to the session, where a test waits for the one it
// expects. With a recorded exchange in the session, the app's tools/call and
// resources/read are answered from it, so no server is needed.
//
// i18n-exempt-file: a page for test runs, outside the workbench and its catalogue; its few status words are diagnostics
(function () {
    'use strict';
    var base = document.body.getAttribute('data-base') || '';
    var sessionId = new URLSearchParams(location.search).get('session');
    var statusEl = document.getElementById('status');
    var started = performance.now();

    function report(evt) {
        return fetch(base + '/api/ui/mcp-apps/sessions/' + encodeURIComponent(sessionId) + '/events', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(evt)
        }).catch(function () { /* the test reads what arrived */ });
    }

    function status(text) {
        statusEl.textContent = text;
        report({ kind: 'status', status: text });
    }

    function fail(message) {
        statusEl.textContent = 'Failed: ' + message;
        report({ kind: 'error', error: message });
    }

    // What goes to an app leaves the SDK's null fields out (mcp-apps.js).
    function withoutNulls(value) {
        if (Array.isArray(value)) return value.map(withoutNulls);
        if (!value || typeof value !== 'object') return value;
        var out = {};
        Object.keys(value).forEach(function (k) { if (value[k] !== null) out[k] = withoutNulls(value[k]); });
        return out;
    }

    // One call through bowire.invoke.v1 (the harness is its own page, without
    // the workbench's invoke client). A failure answers the rpc's status JSON.
    async function invoke(spec, service, method, args) {
        var call = { serverUrl: spec.serverUrl || '', service: service, method: method, messages: [JSON.stringify(args || {})], protocol: 'mcp' };
        if (spec.metadata) call.metadata = spec.metadata;
        var resp = await fetch(base + '/api/v1/invoke', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(call)
        });
        var json = await resp.json().catch(function () { return {}; });
        if (!resp.ok || !json.response) {
            throw new Error(json.message || (json.metadata && json.metadata.error) || json.status || ('HTTP ' + resp.status));
        }
        return withoutNulls(JSON.parse(json.response));
    }

    // A recorded answer for a tools/call or resources/read: the first unused
    // one with the same name (or uri) and arguments, else the first unused
    // one with the same name.
    function replayAnswer(spec, kind, key, args) {
        var calls = (spec.replay && spec.replay[kind]) || [];
        var wanted = JSON.stringify(args || {});
        var pick = calls.find(function (c) { return !c.__used && c.key === key && JSON.stringify(c.arguments || {}) === wanted; })
            || calls.find(function (c) { return !c.__used && c.key === key; });
        if (!pick) throw new Error('The recording holds no ' + kind + ' answer for ' + key + '.');
        pick.__used = true;
        return withoutNulls(pick.result);
    }

    async function start() {
        if (!sessionId) { fail('no session in the URL'); return; }
        var spec = await (await fetch(base + '/api/ui/mcp-apps/sessions/' + encodeURIComponent(sessionId))).json();
        var B = window.BowireMcpAppBridge;
        if (!B) throw new Error('app-bridge.js did not load');

        status('Loading the app of ' + spec.tool);
        var html = spec.html || null, ui = spec.ui || {};
        var resourceUri = spec.resourceUri || null;
        if (!html) {
            if (!resourceUri) {
                var check = await invoke(spec, 'Apps', spec.tool, {});
                resourceUri = check.resourceUri;
            }
            var read = await invoke(spec, 'Resources', resourceUri, {});
            var content = (read && read.contents && read.contents[0]) || {};
            html = typeof content.text === 'string' ? content.text : (typeof content.blob === 'string' ? atob(content.blob) : '');
            ui = (content._meta && content._meta.ui) || {};
            report({ kind: 'resource', uri: resourceUri, html: html, ui: ui });
        }
        if (!html) throw new Error('The app ' + (resourceUri || spec.tool) + ' has no HTML.');

        var viewResp = await fetch(base + '/api/ui/mcp-apps/views', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ html: html, csp: ui.csp || null })
        });
        var view = await viewResp.json();
        if (!viewResp.ok || !view.url) throw new Error((view.errors && view.errors.join('; ')) || ('HTTP ' + viewResp.status));

        var frame = document.createElement('iframe');
        frame.setAttribute('sandbox', 'allow-scripts allow-forms');
        var allow = B.buildAllowAttribute(ui.permissions);
        if (allow) frame.setAttribute('allow', allow);
        document.getElementById('mount').appendChild(frame);

        function log(direction, message) {
            report({ kind: 'message', direction: direction, at: Math.round(performance.now() - started), message: message });
        }
        window.addEventListener('message', function (event) {
            if (event.source === frame.contentWindow && event.data && event.data.jsonrpc) log('in', event.data);
        });

        var bridge = new B.AppBridge(null, { name: 'Bowire', version: spec.bowireVersion || '' }, {
            serverTools: {}, serverResources: {}, logging: {},
            sandbox: { csp: ui.csp || undefined, permissions: ui.permissions || undefined }
        });
        bridge.oncalltool = function (params) {
            return spec.replay
                ? Promise.resolve(replayAnswer(spec, 'tools', params.name, params.arguments))
                : invoke(spec, 'Tools', params.name, params.arguments || {});
        };
        bridge.onreadresource = function (params) {
            return spec.replay
                ? Promise.resolve(replayAnswer(spec, 'resources', params.uri, {}))
                : invoke(spec, 'Resources', params.uri, {});
        };
        bridge.onsizechange = function (params) {
            if (params && typeof params.height === 'number' && params.height > 0) frame.style.height = Math.ceil(params.height) + 'px';
        };
        bridge.onopenlink = function () { return Promise.resolve({}); };
        bridge.oninitialized = function () {
            status('Running ' + spec.tool);
            bridge.sendToolInput({ arguments: spec.arguments || {} });
            bridge.sendToolResult(withoutNulls(spec.result || {}));
        };

        var transport = new B.PostMessageTransport(frame.contentWindow, frame.contentWindow);
        var send = transport.send.bind(transport);
        transport.send = function (message, options) {
            log('out', message);
            return send(message, options);
        };
        await bridge.connect(transport);
        frame.src = view.url;
    }

    start().catch(function (err) { fail((err && err.message) || String(err)); });
})();
