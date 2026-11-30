// script-sandbox.js — where pre-request and post-response scripts run (#1062).
//
// A script is a string, and the workbench's Content-Security-Policy refuses
// to evaluate strings in the page ('unsafe-eval'), which is right: an
// injected one would run with everything the page holds. So a script runs in
// QuickJS compiled to WebAssembly (vendored by scripts/vendor/quickjs.mjs),
// in a heap of its own: no DOM, no storage, no network, no reach into the
// page. The policy only has to allow compiling that one module
// ('wasm-unsafe-eval').
//
// What runs inside is scripts.js itself, fetched as text, entered through
// its runScriptJson — the same file and the same entry the server runs in
// Jint for `bowire test`. Every run gets a fresh runtime with a deadline and
// a memory ceiling (config.scriptLimits, from Bowire:Scripting:*); the
// result comes back as JSON and is written onto the caller's objects, so the
// callers see what they saw when the runtime ran in the page.
//
// Loading and running are asynchronous: a caller awaits ensureScriptSandbox()
// once — a handshake, the load resolves or reports why it failed — and then
// awaits each run, since a script may await a ctx.sendRequest (#1111).
//
// This fragment is concatenated INSIDE the prologue's IIFE, after scripts.js.

    var _scriptSandbox = null;        // { qjs, runtime } once loaded
    var _scriptSandboxLoad = null;    // the load in flight, shared by every caller
    var _scriptSandboxError = null;   // why the last load failed
    var _scriptSandboxFiles = null;   // { wasm, runtime } once fetched, for a reload
    // QuickJS's own stack ceiling. Kept well below what the browser's engine
    // allows the WebAssembly call stack, so a runaway recursion is QuickJS's
    // "stack overflow", which the script sees, and not the host's.
    var SCRIPT_STACK_BYTES = 256 * 1024;

    function _scriptSandboxUrl(name) {
        return config.prefix + '/api/ui/script-sandbox/' + name
            + '?v=' + encodeURIComponent(config.version || '');
    }

    function _loadQuickJsScript() {
        return new Promise(function (resolve, reject) {
            if (window.BowireQuickJS) { resolve(); return; }
            var el = document.createElement('script');
            el.src = _scriptSandboxUrl('quickjs.js');
            el.onload = function () { resolve(); };
            el.onerror = function () { reject(new Error('quickjs.js did not load')); };  // i18n-exempt: the reason inside scripts.sandbox.loadFailed, names a file
            document.head.appendChild(el);
        });
    }

    function _fetchOk(name, read) {
        return fetch(_scriptSandboxUrl(name)).then(function (resp) {
            if (!resp.ok) throw new Error(name + ': HTTP ' + resp.status);  // i18n-exempt: the reason inside scripts.sandbox.loadFailed, names a file and a status
            return read(resp);
        });
    }

    // Resolves to the sandbox, or to null with _scriptSandboxError set; it
    // never rejects, so a caller can await it and then simply run. A failed
    // load is tried again on the next call.
    function ensureScriptSandbox() {
        if (_scriptSandbox) return Promise.resolve(_scriptSandbox);
        if (_scriptSandboxLoad) return _scriptSandboxLoad;
        _scriptSandboxLoad = _loadQuickJsScript()
            .then(function () {
                if (_scriptSandboxFiles) return _scriptSandboxFiles;
                return Promise.all([
                    _fetchOk('quickjs.wasm', function (r) { return r.arrayBuffer(); }),
                    _fetchOk('scripts.js', function (r) { return r.text(); })
                ]).then(function (files) {
                    // scripts.js is a fragment of the bundle: it expects the
                    // bundle's `t` (only its lint calls it) and exports
                    // through `window`. Jint gets the same two lines.
                    _scriptSandboxFiles = {
                        wasm: files[0],
                        runtime: 'var window = {};\nfunction t(key) { return key; }\n' + files[1]
                    };
                    return _scriptSandboxFiles;
                });
            })
            .then(function (files) {
                return window.BowireQuickJS.load(new Uint8Array(files.wasm)).then(function (qjs) {
                    _scriptSandbox = { qjs: qjs, runtime: files.runtime };
                    _scriptSandboxError = null;
                    return _scriptSandbox;
                });
            })
            .catch(function (err) {
                _scriptSandboxError = (err && err.message) || String(err);
                return null;
            })
            .then(function (sandbox) {
                _scriptSandboxLoad = null;
                return sandbox;
            });
        return _scriptSandboxLoad;
    }

    function _scriptLimits() {
        var l = (config && config.scriptLimits) || {};
        return {
            timeoutMs: l.timeoutMs > 0 ? l.timeoutMs : 5000,
            memoryBytes: l.memoryBytes > 0 ? l.memoryBytes : 64 * 1024 * 1024,
            // #1111 — how many ctx.sendRequest calls one script may make.
            maxRequests: l.maxRequests > 0 ? l.maxRequests : 10
        };
    }

    // #1111 — ctx.sendRequest from the workbench: through /api/invoke, the
    // path every call of the workbench takes (target policy, recording,
    // redaction), answering what scripts.js turns into the response object.
    function _scriptSendRequest(spec) {
        var url = config.prefix + '/api/invoke'
            + (spec.serverUrl ? '?serverUrl=' + encodeURIComponent(spec.serverUrl) : '');
        return fetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                protocol: spec.protocol || 'rest',
                service: spec.service || '',
                method: spec.method || 'GET',
                messages: [spec.body || ''],
                metadata: spec.headers || {}
            })
        }).then(function (resp) {
            return resp.json().catch(function () { return {}; }).then(function (json) {
                if (!resp.ok && json.title) {
                    return { error: json.detail || json.title };
                }
                var body = json.response;
                return {
                    status: json.status,
                    body: typeof body === 'string' ? body : (body == null ? '' : JSON.stringify(body)),
                    headers: json.metadata || {},
                    durationMs: json.duration_ms || 0
                };
            });
        }, function (err) {
            return { error: (err && err.message) || String(err) };
        });
    }

    // An error that left the runtime: a limit QuickJS enforces, or a fault
    // of the runtime itself. A script's own throw never gets here —
    // scripts.js catches it and reports it as the script's failure.
    function _sandboxFailure(err, limits) {
        var message = (err && typeof err === 'object' && err.message) || String(err);
        if (message === 'interrupted') {
            return t('scripts.stopped.timeout', { seconds: String(limits.timeoutMs / 1000) });
        }
        if (message === 'out of memory') {
            return t('scripts.stopped.memory', { mb: String(Math.round(limits.memoryBytes / (1024 * 1024))) });
        }
        if (message === 'stack overflow') return t('scripts.stopped.stack');
        return message;
    }

    // What the script left behind, onto the caller's objects: the request
    // (pre-request only — a post-response script reads a request that has
    // gone), environment writes through onEnvSet, the captured bag in place
    // (#132 sessions hold a reference to it), and this run's log lines.
    function _applySandboxResult(phase, opts, out) {
        if (phase === 'pre' && opts.request && out.request) {
            Object.keys(opts.request).forEach(function (k) { delete opts.request[k]; });
            Object.assign(opts.request, out.request);
        }
        var env = opts.env || {};
        Object.keys(out.env || {}).forEach(function (k) {
            if (env[k] === out.env[k]) return;
            env[k] = out.env[k];
            if (typeof opts.onEnvSet === 'function') {
                try { opts.onEnvSet(k, out.env[k]); } catch (_) { /* persistence is best-effort */ }
            }
        });
        // The captured bag and the request / collection scopes (#1111) in
        // place: callers hold references to them.
        ['captured', 'requestVars', 'collectionVars'].forEach(function (name) {
            var target = opts[name], source = out[name];
            if (!target || !source) return;
            Object.keys(target).forEach(function (k) { delete target[k]; });
            Object.assign(target, source);
        });
        (out.log || []).forEach(function (e) {
            pushScriptLog(opts.service, opts.method, phase, e.level, [e.message]);
        });
    }

    // opts as scripts.js's runPreRequestScript / runPostResponseScriptTyped
    // take them; the answer is theirs too, as a promise: { ok, error,
    // assertFail }. A script may await (#1111): the sandbox runs QuickJS's
    // pending jobs, and while the script waits for a ctx.sendRequest the
    // request goes out here and its answer resolves the script's promise.
    // The time limit counts the script's own running, not the wait.
    function runSandboxedScript(phase, opts) {
        if (!opts.source || !String(opts.source).trim()) return Promise.resolve({ ok: true });
        var svc = opts.service, mth = opts.method;
        function failed(message) {
            pushScriptLog(svc, mth, phase, 'error', [message]);
            return { ok: false, error: message, assertFail: false };
        }
        if (!_scriptSandbox) {
            return Promise.resolve(failed(t('scripts.sandbox.loadFailed', { reason: _scriptSandboxError || t('scripts.sandbox.notLoaded') })));
        }

        var sandbox = _scriptSandbox;
        var limits = _scriptLimits();
        var budget = limits.timeoutMs;
        var rt = sandbox.qjs.newRuntime();
        rt.setMemoryLimit(limits.memoryBytes);
        rt.setMaxStackSize(SCRIPT_STACK_BYTES);
        var ctx = rt.newContext();
        var pending = [];
        var sent = 0;
        var send = typeof opts.sendRequest === 'function' ? opts.sendRequest : _scriptSendRequest;

        var hostFn = ctx.newFunction('__bowireSendRequest', function (specHandle) {
            var deferred = ctx.newPromise();
            var spec = ctx.getString(specHandle);
            if (++sent > limits.maxRequests) {
                pending.push({ deferred: deferred, refused: t('scripts.stopped.requests', { count: String(limits.maxRequests) }) });
            } else {
                pending.push({ deferred: deferred, spec: JSON.parse(spec) });
            }
            return deferred.handle;
        });
        ctx.setProp(ctx.global, '__bowireSendRequest', hostFn);  // i18n-exempt: the global scripts.js calls, not prose
        hostFn.dispose();

        // One slice of the script's own running, under what is left of its
        // time.
        function slice(run) {
            var started = Date.now();
            rt.setInterruptHandler(window.BowireQuickJS.shouldInterruptAfterDeadline(started + Math.max(budget, 1)));
            try {
                return run();
            } finally {
                budget -= Date.now() - started;
            }
        }

        // Run what is ready; an error that leaves the runtime comes back as
        // the reason to report.
        function drain() {
            return slice(function () {
                var jobs = rt.executePendingJobs();
                if (jobs.error) {
                    var err = ctx.dump(jobs.error);
                    jobs.error.dispose();
                    return _sandboxFailure(err, limits);
                }
                return null;
            });
        }

        function done() {
            var h = ctx.getProp(ctx.global, '__bowireDone');  // i18n-exempt: the global scripts.js settles into, not prose
            var v = ctx.dump(h);
            h.dispose();
            return typeof v === 'string' ? v : null;
        }

        function finish() {
            pending.forEach(function (p) { try { p.deferred.dispose(); } catch (_) { /* freed with the context */ } });
            pending = [];
            try {
                ctx.dispose();
                rt.dispose();
            } catch (_) {
                // QuickJS can abort while freeing a runtime a script left in a
                // bad state (unbounded recursion does it), and an aborted
                // WebAssembly instance stays dead. The run's answer is already
                // read; drop the instance, and the next ensureScriptSandbox()
                // builds a fresh one from the bytes already fetched.
                if (_scriptSandbox === sandbox) _scriptSandbox = null;
            }
        }

        function settle(answer) {
            var out = JSON.parse(answer);
            // Inside an async script body QuickJS's own limits arrive as the
            // script's rejection; they are still the sandbox's to name.
            if (!out.ok && (out.error === 'interrupted' && budget <= 0
                    || out.error === 'out of memory' || out.error === 'stack overflow')) {
                out.error = _sandboxFailure({ message: out.error }, limits);
            }
            _applySandboxResult(phase, opts, out);
            return { ok: !!out.ok, error: out.error || undefined, assertFail: !!out.assertFail };
        }

        // Answer the requests the script is waiting for, then run what their
        // answers unblocked; repeat until the script's promise has settled.
        function step() {
            var fault = drain();
            if (fault) return failed(fault);
            var answer = done();
            if (answer !== null) return settle(answer);
            if (pending.length === 0) return failed(t('scripts.stopped.stalled'));
            var batch = pending.splice(0, pending.length);
            return Promise.all(batch.map(function (p) {
                if (p.refused) return Promise.resolve({ error: p.refused });
                return Promise.resolve(send(p.spec)).catch(function (err) {
                    return { error: (err && err.message) || String(err) };
                });
            })).then(function (answers) {
                answers.forEach(function (a, i) {
                    var str = ctx.newString(JSON.stringify(a || {}));
                    batch[i].deferred.resolve(str);
                    str.dispose();
                    batch[i].deferred.dispose();
                });
                return step();
            });
        }

        var input = JSON.stringify({
            phase: phase,
            source: String(opts.source),
            shape: opts.protocolShape || 'rest',
            service: svc || '',
            method: mth || '',
            request: opts.request || { headers: {}, query: {} },
            response: opts.response,
            env: opts.env || {},
            captured: opts.captured || {},
            requestVars: opts.requestVars || {},
            collectionVars: opts.collectionVars || {}
        });
        var first;
        try {
            first = slice(function () {
                return ctx.evalCode(
                    sandbox.runtime + '\n;window.__bowireScripts.runJsonInto(' + JSON.stringify(input) + ');',
                    'scripts.js');
            });
        } catch (hostErr) {
            // The host engine's own limit, reached inside the interpreter
            // (its call stack); the instance is not to be trusted after.
            _scriptSandbox = null;
            return Promise.resolve(failed(hostErr instanceof RangeError ? t('scripts.stopped.stack')
                : ((hostErr && hostErr.message) || String(hostErr))));
        }
        if (first.error) {
            var err = ctx.dump(first.error);
            first.error.dispose();
            finish();
            return Promise.resolve(failed(_sandboxFailure(err, limits)));
        }
        first.value.dispose();

        return Promise.resolve().then(step).then(function (result) {
            finish();
            return result;
        }, function (err) {
            finish();
            return failed((err && err.message) || String(err));
        });
    }

    function runSandboxedPreScript(opts) { return runSandboxedScript('pre', opts); }
    function runSandboxedPostScript(opts) { return runSandboxedScript('post', opts); }
