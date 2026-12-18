// @generated
// scripts.js — Protocol-typed pre/post-request script sandbox (#126).
//
// Two collapsible script editors per request tab: pre-request runs
// BEFORE the wire request leaves; post-response runs AFTER the
// response lands. Both are JavaScript-compatible, evaluated via
// `new Function(...)` — inside an interpreter of its own, never in the
// page: QuickJS in the workbench (script-sandbox.js, #1062), Jint on the
// server (#672). Both enter through runScriptJson below.
//
// What's available inside the script is shaped by the request's
// protocol — REST scripts can mutate `ctx.request.headers` +
// `ctx.request.query`; gRPC scripts get `ctx.metadata` +
// `ctx.deadline`; MQTT scripts get `ctx.publish.qos` /
// `ctx.publish.retain`. A small "always available" surface
// (`ctx.env`, `ctx.vars`, `ctx.assert`, `ctx.log`) is shared
// across every protocol.
//
// This fragment is concatenated INSIDE the prologue's IIFE — every
// declaration below lives in module-shared scope alongside execute.js
// and render-main.js so the runtime helpers and the render helpers
// can call each other directly.

    // ---- Protocol detection ----
    // Maps service.source / selectedProtocol to one of the four
    // protocol "shapes" the typed sandbox understands. Anything we
    // don't have a specific shape for collapses to 'rest' — REST is
    // the workbench's lingua franca and its surface is the most
    // permissive (any header / any query param is valid).
    function detectScriptProtocolShape(serviceSource, fallbackProtocol) {
        var raw = String(serviceSource || fallbackProtocol || '').toLowerCase();
        if (raw === 'grpc' || raw === 'grpc-web') return 'grpc';
        if (raw === 'mqtt') return 'mqtt';
        if (raw === 'websocket' || raw === 'ws' || raw === 'socket.io' || raw === 'socketio') return 'websocket';
        return 'rest'; // rest / graphql / odata / sse / signalr / json-rpc / unknown
    }

    // ---- Console log ----
    // Pre/post-script `ctx.log()` writes land in a small ring buffer
    // attached to the method. The Scripts tab renders it under each
    // editor so the operator gets immediate feedback without having
    // to open browser devtools. Capped to keep the tab readable.
    var SCRIPT_CONSOLE_CAP = 200;

    // Per-method consoles keyed by `service::method`. Lives in
    // module scope (lost on reload — same posture as channel state)
    // because they're transient diagnostic output, not user content.
    var _scriptConsoles = {};

    function _scriptConsoleKey(svc, method) {
        return (svc || '') + '::' + (method || '');
    }

    function getScriptConsole(svc, method) {
        var key = _scriptConsoleKey(svc, method);
        return _scriptConsoles[key] || [];
    }

    function pushScriptLog(svc, method, phase, level, args) {
        var key = _scriptConsoleKey(svc, method);
        var buf = _scriptConsoles[key] || (_scriptConsoles[key] = []);
        var parts = [];
        for (var i = 0; i < args.length; i++) {
            var v = args[i];
            if (typeof v === 'object' && v !== null) {
                try { parts.push(JSON.stringify(v)); }
                catch { parts.push(String(v)); }
            } else {
                parts.push(String(v));
            }
        }
        buf.push({
            ts: Date.now(),
            phase: phase,   // 'pre' | 'post'
            level: level,   // 'log' | 'debug' | 'info' | 'warn' | 'error' | 'assert-fail'
            message: parts.join(' ')
        });
        if (buf.length > SCRIPT_CONSOLE_CAP) {
            buf.splice(0, buf.length - SCRIPT_CONSOLE_CAP);
        }
    }

    function clearScriptConsole(svc, method) {
        delete _scriptConsoles[_scriptConsoleKey(svc, method)];
    }

    // ---- Always-available API helpers ----
    function _buildScriptEnvApi(envSnapshot, onSet) {
        return {
            get: function (key) {
                return envSnapshot && Object.prototype.hasOwnProperty.call(envSnapshot, key)
                    ? envSnapshot[key]
                    : undefined;
            },
            set: function (key, value) {
                if (!key) return;
                envSnapshot[key] = value;
                if (typeof onSet === 'function') {
                    try { onSet(key, value); } catch (_) { /* best-effort */ }
                }
            },
            keys: function () { return Object.keys(envSnapshot || {}); }
        };
    }

    // `capturedRef.captured` is bound by reference, not by value — the
    // script body mutates the same object that the caller hands in.
    // #132 (parallel sessions) leans on this: each session passes its
    // OWN captured-object so concurrent ctx.vars.captured.* writes
    // stay isolated per session. The runner constructs one bag per
    // session and threads it through replaySingleStep / runCollectionItem
    // → here → ctx.vars.captured.* — no global window.__bowire_captured
    // race when N sessions write the same key name.
    //
    // #1111 — three scopes beside it: `request` lives from the pre-request to
    // the post-response script of one call (the caller carries it, as it
    // carries `captured`), `collection` is stored with the collection or flow
    // by the caller, and `environment` is ctx.env under its scope's name.
    function _buildScriptVarsApi(capturedRef, envApi) {
        return {
            captured: capturedRef.captured,
            request: capturedRef.request || {},
            collection: capturedRef.collection || {},
            environment: envApi
        };
    }

    function _buildScriptAssertApi() {
        function fail(message) {
            var err = new Error(message);
            err.__bowireScriptAssertFail = true;
            throw err;
        }
        return {
            ok: function (value, message) {
                if (!value) fail('assert.ok failed' + (message ? ': ' + message : ''));  // i18n-exempt: the assertion API's own name, shown to whoever wrote the script
            },
            equal: function (actual, expected, message) {
                // eslint-disable-next-line eqeqeq
                if (actual != expected) {
                    fail('assert.equal failed' + (message ? ': ' + message : '')  // i18n-exempt: the assertion API's own name, shown to whoever wrote the script
                        + ' (actual=' + JSON.stringify(actual)
                        + ', expected=' + JSON.stringify(expected) + ')');
                }
            },
            notEqual: function (actual, expected, message) {
                // eslint-disable-next-line eqeqeq
                if (actual == expected) {
                    fail('assert.notEqual failed' + (message ? ': ' + message : ''));  // i18n-exempt: the assertion API's own name, shown to whoever wrote the script
                }
            },
            deepEqual: function (actual, expected, message) {
                var a = '', b = '';
                try { a = JSON.stringify(actual); b = JSON.stringify(expected); }
                catch (e) { fail('assert.deepEqual could not serialise values: ' + e.message); }  // i18n-exempt: the assertion API's own name, shown to whoever wrote the script
                if (a !== b) {
                    fail('assert.deepEqual failed' + (message ? ': ' + message : '')  // i18n-exempt: the assertion API's own name, shown to whoever wrote the script
                        + ' (actual=' + a + ', expected=' + b + ')');
                }
            },
            // #1061 — the rest of what a check usually needs. Each failure
            // names the assertion and shows the value it saw.
            exists: function (value, message) {
                if (value === undefined || value === null) {
                    fail('assert.exists failed' + (message ? ': ' + message : '') + ' (actual=' + String(value) + ')');  // i18n-exempt: the assertion API's own name, shown to whoever wrote the script
                }
            },
            contains: function (haystack, needle, message) {
                var found = Array.isArray(haystack)
                    ? haystack.some(function (x) { return JSON.stringify(x) === JSON.stringify(needle); })
                    : String(haystack == null ? '' : haystack).indexOf(String(needle)) >= 0;
                if (!found) {
                    fail('assert.contains failed' + (message ? ': ' + message : '')  // i18n-exempt: the assertion API's own name, shown to whoever wrote the script
                        + ' (actual=' + JSON.stringify(haystack) + ', expected to contain ' + JSON.stringify(needle) + ')');
                }
            },
            match: function (value, pattern, message) {
                var re = pattern instanceof RegExp ? pattern : new RegExp(String(pattern));
                if (!re.test(String(value == null ? '' : value))) {
                    fail('assert.match failed' + (message ? ': ' + message : '')  // i18n-exempt: the assertion API's own name, shown to whoever wrote the script
                        + ' (actual=' + JSON.stringify(value) + ', pattern=' + String(re) + ')');
                }
            },
            greater: function (actual, limit, message) {
                if (!(Number(actual) > Number(limit))) {
                    fail('assert.greater failed' + (message ? ': ' + message : '')  // i18n-exempt: the assertion API's own name, shown to whoever wrote the script
                        + ' (actual=' + JSON.stringify(actual) + ', limit=' + JSON.stringify(limit) + ')');
                }
            },
            less: function (actual, limit, message) {
                if (!(Number(actual) < Number(limit))) {
                    fail('assert.less failed' + (message ? ': ' + message : '')  // i18n-exempt: the assertion API's own name, shown to whoever wrote the script
                        + ' (actual=' + JSON.stringify(actual) + ', limit=' + JSON.stringify(limit) + ')');
                }
            },
            type: function (value, expectedType, message) {
                var actualType = value === null ? 'null' : Array.isArray(value) ? 'array' : typeof value;
                if (actualType !== expectedType) {
                    fail('assert.type failed' + (message ? ': ' + message : '')  // i18n-exempt: the assertion API's own name, shown to whoever wrote the script
                        + ' (actual=' + actualType + ', expected=' + expectedType + ')');
                }
            },
            fail: function (message) {
                fail('assert.fail' + (message ? ': ' + message : ''));  // i18n-exempt: the assertion API's own name, shown to whoever wrote the script
            }
        };
    }

    // #1061 — the version of the ctx surface, so a script can tell which
    // one it runs against. Raised when a member is added; the members of an
    // earlier version stay.
    var SCRIPT_CTX_VERSION = 3;

    // #1111 — ctx.sendRequest: a request of the script's own, through the
    // host's normal invoke path (the workbench's invoke rpc, the server's
    // protocol plugins), awaited. The host provides __bowireSendRequest,
    // taking the request as JSON and answering a promise of the response as
    // JSON; without one (an older host) the call fails, saying so.
    //   ctx.sendRequest({ url, method: 'POST', headers: {...}, body: '...' })
    //   ctx.sendRequest({ protocol: 'grpc', serverUrl, service, method, body })
    function _buildScriptSendRequest() {
        return function (request) {
            var host = (typeof globalThis !== 'undefined') ? globalThis.__bowireSendRequest : undefined;
            if (typeof host !== 'function') {
                return Promise.reject(new Error('ctx.sendRequest is not available in this host'));  // i18n-exempt: a script-facing error, in the API's own terms
            }
            var r = request || {};
            var spec = {
                protocol: r.protocol || 'rest',
                serverUrl: r.serverUrl || r.url || '',
                service: r.service || '',
                method: r.method || (r.url ? 'GET' : ''),
                headers: Object.assign({}, r.headers || {}),
                body: typeof r.body === 'string' ? r.body
                    : (r.body === undefined || r.body === null ? '' : JSON.stringify(r.body))
            };
            if (r.url && !r.protocol) spec.method = String(spec.method).toUpperCase();
            return Promise.resolve(host(JSON.stringify(spec))).then(function (answer) {
                var res = typeof answer === 'string' ? JSON.parse(answer) : (answer || {});
                if (res.error && res.status === undefined) throw new Error('ctx.sendRequest failed: ' + res.error);  // i18n-exempt: a script-facing error, in the API's own terms
                var parsed;
                return {
                    status: res.status,
                    body: res.body,
                    headers: res.headers || {},
                    durationMs: res.durationMs || 0,
                    json: function () {
                        if (parsed !== undefined) return parsed;
                        try { parsed = JSON.parse(res.body || 'null'); } catch (_) { parsed = null; }
                        return parsed;
                    }
                };
            });
        };
    }

    // The script's body, run as an async function so it may await; the
    // result is a promise either way.
    function _runScriptBody(source, ctx) {
        var fn = new Function('ctx', '"use strict";\nreturn (async function () {\n' + source + '\n})();');  // i18n-exempt: the parameter name and the strict-mode prologue of generated code
        return Promise.resolve(fn(ctx));
    }

    function _scriptFailure(svc, mth, phase, err) {
        var msg = (err && err.message) || String(err);
        pushScriptLog(svc, mth, phase, err && err.__bowireScriptAssertFail ? 'assert-fail' : 'error', [msg]);
        return { ok: false, error: msg, assertFail: !!(err && err.__bowireScriptAssertFail) };
    }

    // ctx.log(...) as before, plus one function per level. The level travels
    // with the line to the script console and the run's log.
    function _buildScriptLog(svc, mth, phase) {
        var log = function () { pushScriptLog(svc, mth, phase, 'log', arguments); };
        ['debug', 'info', 'warn', 'error'].forEach(function (level) {
            log[level] = function () { pushScriptLog(svc, mth, phase, level, arguments); };
        });
        return log;
    }

    // ---- Protocol-typed extension surfaces ----
    function _buildRestScriptExt(requestRef) {
        return {
            request: {
                get url() { return requestRef.url || ''; },
                set url(v) { requestRef.url = String(v == null ? '' : v); },
                get body() { return requestRef.body; },
                set body(v) { requestRef.body = v; },
                get method() { return requestRef.method || ''; },
                set method(v) { requestRef.method = String(v || '').toUpperCase(); },
                headers: {
                    get: function (k) { return requestRef.headers[k]; },
                    set: function (k, v) {
                        if (!k) return;
                        requestRef.headers[k] = v == null ? '' : String(v);
                    },
                    delete: function (k) { if (k) delete requestRef.headers[k]; },
                    has: function (k) { return Object.prototype.hasOwnProperty.call(requestRef.headers, k); },
                    keys: function () { return Object.keys(requestRef.headers); }
                },
                query: {
                    get: function (k) { return requestRef.query[k]; },
                    set: function (k, v) {
                        if (!k) return;
                        requestRef.query[k] = v == null ? '' : String(v);
                    },
                    delete: function (k) { if (k) delete requestRef.query[k]; },
                    has: function (k) { return Object.prototype.hasOwnProperty.call(requestRef.query, k); },
                    keys: function () { return Object.keys(requestRef.query); }
                }
            }
        };
    }

    function _buildGrpcScriptExt(requestRef) {
        return {
            metadata: {
                get: function (k) { return requestRef.headers[k]; },
                set: function (k, v) {
                    if (!k) return;
                    requestRef.headers[k] = v == null ? '' : String(v);
                },
                delete: function (k) { if (k) delete requestRef.headers[k]; },
                has: function (k) { return Object.prototype.hasOwnProperty.call(requestRef.headers, k); },
                keys: function () { return Object.keys(requestRef.headers); }
            },
            deadline: {
                // #1176 — the call's deadline, not a header: the host sends
                // it as the invoke's deadline, and the gRPC plugin puts it
                // on the call (grpc-timeout, or Connect-Timeout-Ms).
                setSeconds: function (s) {
                    var n = Number(s);
                    if (!isFinite(n) || n <= 0) return;
                    requestRef.deadlineSeconds = n;
                },
                getSeconds: function () { return requestRef.deadlineSeconds || 0; }
            },
            request: {
                get body() { return requestRef.body; },
                set body(v) { requestRef.body = v; }
            }
        };
    }

    function _buildMqttScriptExt(requestRef) {
        if (!requestRef.publish) {
            requestRef.publish = { qos: 0, retain: false, topic: '' };
        }
        return {
            publish: requestRef.publish,
            request: {
                get body() { return requestRef.body; },
                set body(v) { requestRef.body = v; }
            }
        };
    }

    function _buildWebSocketScriptExt(requestRef) {
        return {
            request: {
                get body() { return requestRef.body; },
                set body(v) { requestRef.body = v; }
            }
        };
    }

    function _buildScriptResponseApi(responseRef, shape) {
        var base = {
            get body() { return responseRef.body; },
            get status() { return responseRef.status; },
            get durationMs() { return responseRef.durationMs || 0; },
            json: function () {
                if (responseRef._parsedJson !== undefined) return responseRef._parsedJson;
                if (typeof responseRef.body === 'object' && responseRef.body !== null) {
                    responseRef._parsedJson = responseRef.body;
                    return responseRef.body;
                }
                try {
                    responseRef._parsedJson = JSON.parse(responseRef.body || 'null');
                } catch {
                    responseRef._parsedJson = null;
                }
                return responseRef._parsedJson;
            }
        };
        if (shape === 'rest') {
            base.headers = responseRef.headers || {};
        } else if (shape === 'grpc') {
            base.metadata = responseRef.headers || {};
        }
        return base;
    }

    // ---- Sandbox runner ----
    // Both runners answer a promise of { ok, error, assertFail } (#1111).
    function runPreRequestScript(opts) {
        // opts: { source, protocolShape, service, method, request,
        //         env, captured, requestVars, collectionVars, onEnvSet }
        if (!opts.source || !String(opts.source).trim()) return Promise.resolve({ ok: true });

        opts.request.headers = opts.request.headers || {};
        opts.request.query = opts.request.query || {};

        var envApi = _buildScriptEnvApi(opts.env || {}, opts.onEnvSet);
        var varsApi = _buildScriptVarsApi({ captured: opts.captured, request: opts.requestVars, collection: opts.collectionVars }, envApi);
        var assertApi = _buildScriptAssertApi();
        var svc = opts.service, mth = opts.method;
        var logFn = _buildScriptLog(svc, mth, 'pre');

        var ctx = {
            env: envApi,
            vars: varsApi,
            assert: assertApi,
            log: logFn,
            version: SCRIPT_CTX_VERSION,
            sendRequest: _buildScriptSendRequest(),
            protocol: opts.protocolShape,
            method: mth,
            service: svc
        };

        var ext;
        switch (opts.protocolShape) {
            case 'grpc': ext = _buildGrpcScriptExt(opts.request); break;
            case 'mqtt': ext = _buildMqttScriptExt(opts.request); break;
            case 'websocket': ext = _buildWebSocketScriptExt(opts.request); break;
            default:     ext = _buildRestScriptExt(opts.request); break;
        }
        Object.assign(ctx, ext);

        try {
            return _runScriptBody(opts.source, ctx).then(
                function () { return { ok: true }; },
                function (err) { return _scriptFailure(svc, mth, 'pre', err); });
        } catch (err) {
            // A syntax error is thrown while the function is built.
            return Promise.resolve(_scriptFailure(svc, mth, 'pre', err));
        }
    }

    function runPostResponseScriptTyped(opts) {
        // opts: { source, protocolShape, service, method, request,
        //         response, env, captured, onEnvSet }
        if (!opts.source || !String(opts.source).trim()) return Promise.resolve({ ok: true });

        var envApi = _buildScriptEnvApi(opts.env || {}, opts.onEnvSet);
        var varsApi = _buildScriptVarsApi({ captured: opts.captured, request: opts.requestVars, collection: opts.collectionVars }, envApi);
        var assertApi = _buildScriptAssertApi();
        var svc = opts.service, mth = opts.method;
        var logFn = _buildScriptLog(svc, mth, 'post');
        var responseApi = _buildScriptResponseApi(opts.response || {}, opts.protocolShape);

        var ctx = {
            env: envApi,
            vars: varsApi,
            assert: assertApi,
            log: logFn,
            version: SCRIPT_CTX_VERSION,
            sendRequest: _buildScriptSendRequest(),
            response: responseApi,
            protocol: opts.protocolShape,
            method: mth,
            service: svc
        };

        // Post-scripts read the pre-request shape as immutable record
        // — the wire request already shipped. Frozen via Object.freeze
        // so accidental mutation fails loudly in strict mode.
        var reqRef = opts.request || { headers: {}, query: {} };
        switch (opts.protocolShape) {
            case 'grpc':
                ctx.metadata = Object.freeze(Object.assign({}, reqRef.headers || {}));
                break;
            case 'mqtt':
                ctx.publish = Object.freeze(Object.assign({}, reqRef.publish || {}));
                break;
            default:
                ctx.request = Object.freeze({
                    url: reqRef.url || '',
                    method: reqRef.method || '',
                    headers: Object.assign({}, reqRef.headers || {}),
                    query: Object.assign({}, reqRef.query || {}),
                    body: reqRef.body
                });
                break;
        }

        try {
            return _runScriptBody(opts.source, ctx).then(
                function () { return { ok: true }; },
                function (err) { return _scriptFailure(svc, mth, 'post', err); });
        } catch (err) {
            return Promise.resolve(_scriptFailure(svc, mth, 'post', err));
        }
    }

    // ---- Static lint — protocol-typed surface check ----
    // Cheap regex scan that flags use of a `ctx.*` member that the
    // current protocol's shape doesn't carry. Not a full type
    // checker, just enough to give the operator a clear hint at
    // edit time instead of a confused TypeError at run time.
    function lintScriptForShape(source, shape) {
        if (!source || !String(source).trim()) return [];
        var warnings = [];
        var WRONG = {
            rest: [
                { pattern: /\bctx\.metadata\b/, member: 'ctx.metadata', hint: t('scripts.hint.metadataRest') },
                { pattern: /\bctx\.deadline\b/, member: 'ctx.deadline', hint: t('scripts.hint.deadlineRest') },
                { pattern: /\bctx\.publish\b/,  member: 'ctx.publish',  hint: t('scripts.hint.publishRest') }
            ],
            grpc: [
                { pattern: /\bctx\.request\.headers\b/, member: 'ctx.request.headers', hint: t('scripts.hint.headersGrpc') },
                { pattern: /\bctx\.request\.query\b/,   member: 'ctx.request.query',   hint: t('scripts.hint.queryGrpc') },
                { pattern: /\bctx\.publish\b/,          member: 'ctx.publish',         hint: t('scripts.hint.publishGrpc') }
            ],
            mqtt: [
                { pattern: /\bctx\.request\.headers\b/, member: 'ctx.request.headers', hint: t('scripts.hint.headersMqtt') },
                { pattern: /\bctx\.request\.query\b/,   member: 'ctx.request.query',   hint: t('scripts.hint.queryMqtt') },
                { pattern: /\bctx\.metadata\b/,         member: 'ctx.metadata',        hint: t('scripts.hint.metadataMqtt') },
                { pattern: /\bctx\.deadline\b/,         member: 'ctx.deadline',        hint: t('scripts.hint.deadlineMqtt') }
            ],
            websocket: [
                { pattern: /\bctx\.metadata\b/,         member: 'ctx.metadata',        hint: t('scripts.hint.metadataWs') },
                { pattern: /\bctx\.deadline\b/,         member: 'ctx.deadline',        hint: t('scripts.hint.deadlineWs') },
                { pattern: /\bctx\.publish\b/,          member: 'ctx.publish',         hint: t('scripts.hint.publishWs') },
                { pattern: /\bctx\.request\.query\b/,   member: 'ctx.request.query',   hint: t('scripts.hint.queryWs') }
            ]
        };
        var list = WRONG[shape] || [];
        for (var i = 0; i < list.length; i++) {
            if (list[i].pattern.test(source)) {
                warnings.push({ member: list[i].member, hint: list[i].hint, shape: shape });
            }
        }
        return warnings;
    }

    // ---- One entry for an engine of its own (#1062, #672) ----
    // The workbench runs this file in QuickJS (script-sandbox.js), the
    // server in Jint (Kuestenlogik.Bowire.Scripting): each in a fresh
    // context of its own, never in the page. Both call this function, so
    // what goes in and what comes back is one shape for both. The request,
    // environment and captured values come back as the script left them;
    // the log is this run's lines only, since the context is new.
    //
    // #1111 — a script may await (ctx.sendRequest), so the answer is a
    // promise of the JSON. An engine of its own drives it: runScriptJsonInto
    // leaves the JSON in globalThis.__bowireDone once it settles, which the
    // host reads after running the engine's pending jobs.
    function runScriptJson(inputJson) {
        var input = JSON.parse(inputJson);
        input.requestVars = input.requestVars || {};
        input.collectionVars = input.collectionVars || {};
        var opts = {
            source: input.source,
            protocolShape: input.shape,
            service: input.service,
            method: input.method,
            request: input.request,
            response: input.response,
            env: input.env,
            captured: input.captured,
            requestVars: input.requestVars,
            collectionVars: input.collectionVars
        };
        var run = input.phase === 'pre' ? runPreRequestScript(opts) : runPostResponseScriptTyped(opts);
        return run.then(function (result) {
            return JSON.stringify({
                ok: !!result.ok,
                error: result.error || null,
                assertFail: !!result.assertFail,
                request: input.request,
                env: input.env,
                captured: input.captured,
                requestVars: input.requestVars,
                collectionVars: input.collectionVars,
                log: getScriptConsole(input.service, input.method).map(function (e) {
                    return { level: e.level, message: e.message };
                })
            });
        });
    }

    function runScriptJsonInto(inputJson) {
        globalThis.__bowireDone = undefined;
        runScriptJson(inputJson).then(
            function (json) { globalThis.__bowireDone = json; },
            function (err) {
                globalThis.__bowireDone = JSON.stringify({ ok: false, error: (err && err.message) || String(err), assertFail: false, log: [] });
            });
    }

    // ---- Test harness export ----
    // The Node-side test harness loads the fragment outside the IIFE,
    // re-using the same source text. Exporting the runtime under
    // window.__bowireScripts gives the tests a stable handle without
    // having to touch every helper individually.
    try {
        if (typeof window !== 'undefined') {
            window.__bowireScripts = {
                detectProtocolShape: detectScriptProtocolShape,
                runPreScript: runPreRequestScript,
                runPostScript: runPostResponseScriptTyped,
                runJson: runScriptJson,
                runJsonInto: runScriptJsonInto,
                lintScriptForShape: lintScriptForShape,
                getScriptConsole: getScriptConsole,
                pushScriptLog: pushScriptLog,
                clearScriptConsole: clearScriptConsole,
                SCRIPT_CONSOLE_CAP: SCRIPT_CONSOLE_CAP
            };
        }
    } catch (_) { /* window undefined in Node tests */ }
