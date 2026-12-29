    // ---- Helpers ----
    function $(sel, parent) { return (parent || document).querySelector(sel); }
    function $$(sel, parent) { return [...(parent || document).querySelectorAll(sel)]; }

    // #686 — HTML boolean attributes. For these, PRESENCE is what counts and
    // the value is ignored, so `setAttribute('disabled', false)` disables the
    // element — the exact opposite of what the caller wrote. A call site that
    // wrote `disabled: someCondition` was silently getting the inverse.
    //
    // Deliberately an allow-list rather than "skip every false". `spellcheck`,
    // `draggable`, `contenteditable`, `translate` and every `aria-*` are
    // ENUMERATED attributes: for them the literal string "false" is meaningful
    // and dropping the attribute changes the answer. Eight call sites rely on
    // `spellcheck: false` to keep red squiggles out of JSON editors and token
    // fields, so those must keep going through setAttribute.
    const BOOLEAN_ATTRS = new Set([
        'allowfullscreen', 'async', 'autofocus', 'autoplay', 'checked',
        'controls', 'default', 'defer', 'disabled', 'formnovalidate', 'hidden',
        'inert', 'ismap', 'itemscope', 'loop', 'multiple', 'muted', 'nomodule',
        'novalidate', 'open', 'playsinline', 'readonly', 'required',
        'reversed', 'selected'
    ]);

    // A colour from stored or imported data (workspace, environment,
    // preset) goes into style attributes and SVG markup. Only plain colour
    // values pass: #rgb, #rgba, #rrggbb, #rrggbbaa, a CSS colour keyword,
    // or one of Bowire's own var(--bowire-…) tokens. Anything else, such as
    // "red; background-image:url(…)" or a quote that closes an attribute,
    // becomes the fallback.
    function safeColor(value, fallback) {
        if (typeof value !== 'string') return fallback;
        var v = value.trim();
        if (/^#(?:[0-9a-f]{3,4}|[0-9a-f]{6}|[0-9a-f]{8})$/i.test(v)) return v;
        if (/^[a-z]{3,20}$/i.test(v)) return v;
        if (/^var\(--bowire-[a-z0-9-]+\)$/.test(v)) return v;
        return fallback;
    }

    // Keyboard guards shared by the document-level shortcut handler
    // (init.js) and the request editors (render-main.js).
    //
    // isPlainKeypress - a single-key shortcut ('r' repeats the last call,
    // 'f' flips Form/JSON, 'j'/'k' walk the method list) means the key on
    // its own. With Ctrl, Cmd or Alt held it is the browser's or the OS's
    // chord: Ctrl+R is reload, and answering it by re-sending the last
    // request - a POST or a DELETE as readily as a GET - is not what
    // anyone pressing it asked for. Shift stays allowed: '?' needs it.
    function isPlainKeypress(e) {
        return !(e.ctrlKey || e.metaKey || e.altKey);
    }

    // isExecuteChord - Ctrl+Enter / Cmd+Enter.
    function isExecuteChord(e) {
        return e.key === 'Enter' && (e.ctrlKey || e.metaKey);
    }

    // claimExecuteChord - for an editor that runs the request itself on
    // Ctrl+Enter. The document listener runs it on the same chord, and a
    // keydown the editor only preventDefault()s still bubbles there, so
    // the request went out twice. Stopping the event here leaves exactly
    // one caller. Returns true when the event was the chord.
    function claimExecuteChord(e) {
        if (!isExecuteChord(e)) return false;
        e.preventDefault();
        e.stopPropagation();
        return true;
    }

    function el(tag, attrs, ...children) {
        const e = document.createElement(tag);
        if (attrs) {
            for (const [k, v] of Object.entries(attrs)) {
                // Skip undefined/null so the caller can use conditional
                // expressions like `readOnly: locked ? 'readonly' : undefined`
                // without accidentally setting the attribute to the
                // literal string "undefined" (which makes inputs locked,
                // anchors disabled, &c).
                if (v === undefined || v === null) continue;
                if (k === 'className') e.className = v;
                else if (k === 'textContent') e.textContent = v;
                else if (k === 'innerHTML') e.innerHTML = v;
                else if (k.startsWith('on')) e.addEventListener(k.slice(2).toLowerCase(), v);
                else if (k === 'dataset') Object.assign(e.dataset, v);
                // #686 — `disabled: false` must mean "not disabled", not
                // `disabled="false"` (which disables). Only true boolean
                // attributes are skipped; everything else still stringifies,
                // which is what enumerated attributes need.
                else if (v === false && BOOLEAN_ATTRS.has(k.toLowerCase())) continue;
                // #1110 — a textarea's text is its value property; a `value`
                // attribute is ignored, so the box showed empty, and morphdom
                // syncs a re-rendered one from that property.
                else if (k === 'value' && e.tagName === 'TEXTAREA') e.value = v;
                else e.setAttribute(k, v);
            }
        }
        // Children may be: a Node, a string, null/undefined (skip),
        // or an array of any of the above. Arrays come from
        // .map(...) callers — without the unwrap branch, appendChild
        // throws TypeError and the parent never renders. The same
        // shape works fine in JSX-style frameworks; matching it here
        // keeps el() idiomatic for callers that build conditional
        // children lists.
        function appendChildren(node, list) {
            for (const c of list) {
                if (Array.isArray(c)) appendChildren(node, c);
                else if (typeof c === 'string') node.appendChild(document.createTextNode(c));
                else if (c) node.appendChild(c);
            }
        }
        appendChildren(e, children);
        return e;
    }

    /**
     * Build the ?serverUrl=... query fragment. Pass an explicit url to target
     * a specific server, otherwise the primary (first in serverUrls) is used.
     * Returns "" when no URL is available — embedded mode falls through to
     * whatever the host resolved.
     */
    // #1149 — a service's short name in lists and headers. A proto-style
    // full name drops its package (`harbor.HarborService` → `HarborService`);
    // a name a plugin gave as a whole (`Socket.IO`, `Akka.Actor.Tap`) stays
    // as it is. With the package known only that prefix is dropped. Without
    // it (a favourite or a history entry stores only the name) a last token
    // shorter than four characters is taken for part of the name, not a type.
    // #1153 — the label of a source in the sidebar: host and path of a URL
    // that has a host (http://localhost:4310/a.yaml -> localhost:4310/a.yaml),
    // anything else as it was given. A local path is not a URL: the browser
    // reads the drive letter of C:/docs/a.yaml as a scheme and its pathname
    // as /C:/docs/a.yaml.
    function sourceUrlLabel(url) {
        if (!url) return url || '';
        if (/^[A-Za-z]:[\\/]/.test(url)) return url;
        try {
            var u = new URL(url);
            if (!u.host) return url;
            return u.host + (u.pathname && u.pathname !== '/' ? u.pathname : '');
        } catch {
            return url;
        }
    }

    function serviceDisplayName(name, pkg) {
        if (!name) return name || '';
        if (pkg) return name.startsWith(pkg + '.') ? name.slice(pkg.length + 1) : name;
        var last = name.slice(name.lastIndexOf('.') + 1);
        return last.length >= 4 ? last : name;
    }

    function serverUrlParam(prefix, url) {
        var resolved = serverUrlValue(url);
        if (!resolved) return '';
        var sep = prefix ? '&' : '?';
        return sep + 'serverUrl=' + encodeURIComponent(resolved);
    }

    /**
     * The server URL a call goes to — `url`, or the primary server URL — with
     * {{var}} placeholders substituted, so users can use {{baseUrl}} in the URL
     * field. Empty when there is none; bowire.invoke.v1 then calls the host
     * itself.
     */
    function serverUrlValue(url) {
        var u = url ?? getPrimaryServerUrl();
        return u ? substituteVars(u) : '';
    }

    /**
     * Build the workspace half of a query — `workspaceId`, plus `storageRoot`
     * for a git-native workspace. Empty when no workspace is active, which is
     * the ordinary case for the CLI and for an embedded host that never
     * adopted workspaces.
     *
     * Pass `prefix: true` when the URL already carries a query.
     *
     * Why discovery and invoke need it, and did not have it: the server enters
     * the per-workspace scope from these two query parameters, on every route
     * (BowireApiEndpoints, #640). Settings pages sent them and worked; the two
     * calls that actually reach a plugin did not, so `DiscoverAsync` and
     * `InvokeAsync` ran with no workspace and every plugin setting fell back
     * to its declared default. The feature looked wired from the settings page
     * and did nothing where it was meant to apply — a SOAP call with
     * `defaultSoapVersion = 1.2` set on the workspace still went out as 1.1.
     * Uploaded schemas (#654) resolve through the same scope, so they have to
     * travel together: a schema uploaded in one workspace and a discovery that
     * names none would read two different directories.
     */
    function workspaceParam(prefix) {
        var wsId = (typeof activeWorkspaceId === 'string' && activeWorkspaceId) ? activeWorkspaceId : '';
        if (!wsId) return '';
        var ws = (typeof activeWorkspace === 'function') ? activeWorkspace() : null;
        var sep = prefix ? '&' : '?';
        return sep + 'workspaceId=' + encodeURIComponent(wsId)
            + (ws && ws.storageRoot ? '&storageRoot=' + encodeURIComponent(ws.storageRoot) : '');
    }

    /**
     * What a batch of schema uploads actually did, as a message.
     *
     * The drop zone used to count the files it *posted* and announce them as
     * imported, in green, without reading a single response. So dropping a
     * `.proto` with a syntax error said "1 .proto imported" and imported
     * nothing; so did an empty file, which the server refuses with 400; so
     * did a server error. The one case the operator most needs to hear about
     * was the one dressed up as success.
     *
     * `results` are `{ name, kind, displayName, ok, status, imported, reason }`.
     * `kind` and `displayName` are what the server decided the file is
     * (#994) and null for a refused one. `imported` is the service count the
     * importing plugin returns, and null for OpenAPI, which is stored raw
     * and only parsed later during discovery. `reason` is the server's own
     * sentence for a refusal.
     *
     * A `.proto` gives names only (#991): its services fill the sidebar and
     * cannot be called without the server's reflection. The summary says so
     * whenever a `.proto` was among the files, because the import itself
     * succeeded and nothing else would tell the operator before the first
     * call fails.
     */
    function summariseSchemaUpload(results) {
        var rows = results || [];
        if (rows.length === 0) return { text: '', level: 'info' };

        var failed = rows.filter(function (r) { return !r.ok; });
        if (failed.length > 0) {
            var names = failed.map(function (r) { return r.name; }).join(', ');
            // One refusal with a reason: the reason is the useful part. A
            // descriptor set compiled without its imports is refused with the
            // name of the missing file, and "could not import" would hide it.
            var why = failed.length === 1 ? failed[0].reason : null;
            return {
                level: 'error',
                text: why
                    ? t('sidebar.upload.failedWhy', { names: names, reason: why })
                    : t('sidebar.upload.failed', { names: names }),
            };
        }

        // Files the server read but found no service in. Not an error: they
        // arrived and are stored. But calling that an import would be the
        // same lie in a quieter voice.
        var empty = rows.filter(function (r) { return r.imported === 0; });
        if (empty.length === rows.length) {
            return {
                level: 'warning',
                text: t('sidebar.upload.noServices', {
                    names: empty.map(function (r) { return r.name; }).join(', '),
                }),
            };
        }

        // One part per kind, in the order the kinds first appear.
        var order = [], counts = {}, labels = {};
        rows.forEach(function (r) {
            var kind = r.kind || 'openapi';
            if (!counts[kind]) { counts[kind] = 0; order.push(kind); }
            counts[kind]++;
            labels[kind] = r.displayName || kind;
        });
        var parts = order.map(function (kind) {
            if (kind === 'protoset') return t('sidebar.upload.descriptorSets', { count: String(counts[kind]) });
            if (kind === 'proto') return counts[kind] + ' .proto';
            if (kind === 'openapi') return counts[kind] + ' OpenAPI';
            return counts[kind] + ' ' + labels[kind];
        });
        var services = rows.reduce(function (sum, r) { return sum + (r.imported || 0); }, 0);

        var imported = t('sidebar.upload.imported', {
            files: parts.join(' + '),
            services: String(services),
        });
        return {
            level: 'success',
            text: counts.proto > 0 ? imported + ' ' + t('sidebar.upload.protoNamesOnly') : imported,
        };
    }

    /**
     * The schema kinds this host imports (#994), as `/api/schema/kinds`
     * lists them: `{ kind, displayName, extensions, plugin }`. Which plugins
     * are loaded decides it, so the file picker and the drop zone's hint are
     * built from this rather than from a list written here.
     *
     * Until the host has answered, the one kind every host reads.
     */
    var schemaImportKinds = [
        { kind: 'proto', displayName: 'Protobuf source (names only)', extensions: ['.proto'], plugin: 'proto' },
    ];

    /**
     * Ask the host what it imports. Not awaited by its callers: the drop
     * zone shows what is known and is drawn again when the answer differs.
     * `get` is injectable so this can be exercised without a browser.
     */
    async function loadSchemaImportKinds(get) {
        var fetchKinds = get || function (url) { return fetch(url); };
        try {
            var resp = await fetchKinds(config.prefix + '/api/schema/kinds');
            if (!resp || !resp.ok) return;
            var body = await resp.json();
            if (!body || !Array.isArray(body.kinds) || body.kinds.length === 0) return;
            var changed = JSON.stringify(body.kinds) !== JSON.stringify(schemaImportKinds);
            schemaImportKinds = body.kinds;
            if (changed && typeof render === 'function') render();
        } catch {
            // The picker then offers what it offered before; an upload still
            // reaches the server, which decides the kind either way.
        }
    }

    /** The file picker's filter, for every surface that opens one. */
    function schemaUploadAccept() {
        var seen = {}, extensions = [];
        schemaImportKinds.forEach(function (k) {
            (k.extensions || []).forEach(function (e) {
                if (!seen[e]) { seen[e] = true; extensions.push(e); }
            });
        });
        return extensions.join(',');
    }

    /**
     * What can be dropped here, as one line: each kind with the extensions
     * it arrives under. A kind's name is the format's own and is not
     * translated, except where the catalogue has an entry for it.
     */
    function schemaUploadHint() {
        return schemaImportKinds.map(function (k) {
            // t() hands back the key itself for one the catalogue lacks.
            var name = t('sidebar.upload.kind.' + k.kind);
            if (name === 'sidebar.upload.kind.' + k.kind) name = k.displayName;
            return name + ' (' + (k.extensions || []).join(', ') + ')';
        }).join('  ·  ');
    }

    /**
     * Post each file to the upload route and report what came back. The
     * server decides what a file is, from its name and, where the name does
     * not settle it, its content. `post` is injectable so the summary above
     * can be exercised without a browser.
     */
    async function uploadSchemaFiles(files, post) {
        var send = post || function (url, body) {
            return fetch(url, { method: 'POST', body: body });
        };
        var results = [];
        for (var file of files) {
            // As bytes, whatever the file holds: a descriptor set read as
            // text would be re-encoded on the way out and arrive as
            // something else, and the browser cannot tell which kind it is.
            var content = await file.arrayBuffer();
            var endpoint = '/api/schema/upload?name='
                + encodeURIComponent(file.name) + workspaceParam(true);

            var ok = false, status = 0, imported = null, reason = null, kind = null, displayName = null;
            try {
                var resp = await send(config.prefix + endpoint, content);
                status = resp.status;
                ok = resp.ok;
                var body = await resp.json().catch(function () { return null; });
                if (ok) {
                    if (body && typeof body.imported === 'number') imported = body.imported;
                    if (body && typeof body.kind === 'string') kind = body.kind;
                    if (body && typeof body.displayName === 'string') displayName = body.displayName;
                } else if (body && typeof body.detail === 'string') {
                    reason = body.detail;
                }
            } catch {
                // A network failure is a failure to import, and the operator
                // has to hear it in the same breath as the successes.
                ok = false;
            }
            results.push({
                name: file.name, kind: kind, displayName: displayName,
                ok: ok, status: status, imported: imported, reason: reason,
            });
        }
        return results;
    }

    /**
     * Per-service variant: routes invocations to the URL the service was
     * discovered from. Multi-URL setups depend on this so a method from
     * "https://api-a.com" doesn't accidentally fire against "https://api-b.com".
     *
     * #253 — when a `method` is passed, the per-method invocation-URL
     * override (resolveInvocationUrl, invocation-url.js) gets to redirect
     * the call to a different host than the schema came from. Callers that
     * pass no method (or before that slice loads) keep the plain
     * discovery-URL behaviour.
     */
    function serverUrlParamForService(service, prefix, method) {
        return serverUrlParam(prefix, _serviceUrl(service, method));
    }

    /** {@link serverUrlParamForService} as the bare URL, for a bowire.invoke.v1 call's serverUrl. */
    function serverUrlForService(service, method) {
        return serverUrlValue(_serviceUrl(service, method));
    }

    function _serviceUrl(service, method) {
        if (method && typeof resolveInvocationUrl === 'function') return resolveInvocationUrl(service, method);
        return service && service.originUrl;
    }

    function grpcStatusClass(status) {
        switch (status) {
            case 'OK': case 'Completed': return 'ok';
            case 'Streaming': case 'Connected': return 'streaming';
            case 'Cancelled': return 'warning';
            case 'NotFound': case 'Unimplemented': case 'InvalidArgument':
            case 'FailedPrecondition': case 'OutOfRange': case 'AlreadyExists':
                return 'warning';
            case 'DeadlineExceeded': case 'ResourceExhausted': case 'Unavailable':
            case 'Aborted':
                return 'caution';
            case 'Internal': case 'Unknown': case 'DataLoss': case 'Unauthenticated':
            case 'PermissionDenied': case 'Error': case 'NetworkError':
                return 'error';
            default: return 'unknown';
        }
    }

    // #117 - NOT translated, deliberately. These are the canonical gRPC
    // status names from the spec (INVALID_ARGUMENT, NOT_FOUND) and the
    // HTTP reason phrases from the RFC. A German "404 Nicht gefunden"
    // would break the connection to the specification and to every other
    // tool the operator compares against. Protocol vocabulary stays in
    // the protocol's language.
    function grpcStatusLabel(status) {
        switch (status) {
            case 'OK': return 'OK';
            case 'Cancelled': return 'CANCELLED';
            case 'InvalidArgument': return 'INVALID_ARGUMENT';
            case 'NotFound': return 'NOT_FOUND';
            case 'AlreadyExists': return 'ALREADY_EXISTS';
            case 'PermissionDenied': return 'PERMISSION_DENIED';
            case 'ResourceExhausted': return 'RESOURCE_EXHAUSTED';
            case 'FailedPrecondition': return 'FAILED_PRECONDITION';
            case 'OutOfRange': return 'OUT_OF_RANGE';
            case 'Unimplemented': return 'UNIMPLEMENTED';
            case 'DeadlineExceeded': return 'DEADLINE_EXCEEDED';
            case 'Unavailable': return 'UNAVAILABLE';
            case 'DataLoss': return 'DATA_LOSS';
            case 'Unauthenticated': return 'UNAUTHENTICATED';
            default: return status;
        }
    }

    function downloadResponse(format) {
        var S = activeState();
        var methodName = selectedMethod ? selectedMethod.name : 'response';
        var text, filename, mimeType;

        if (format === 'proto') {
            // Proto binary: fetch raw bytes from server
            if (!S.responseData && S.streamMessages.length === 0) { toast(t('download.noResponse'), 'info'); return; }
            // For proto binary, we'd need the raw bytes from the server.
            // Since we only have JSON, convert back (best effort).
            toast(t('download.protoUnsupported'), 'info');
            return;
        }

        // JSON format
        if (S.streamMessages.length > 0) {
            var msgs = S.streamMessages.map(function (m) {
                try { return JSON.parse(m.data || '{}'); } catch { return m.data; }
            });
            text = JSON.stringify(msgs, null, 2);
            filename = methodName + '-responses.json';
        } else if (S.responseData) {
            try { text = JSON.stringify(JSON.parse(S.responseData), null, 2); } catch { text = S.responseData; }
            filename = methodName + '.json';
        } else {
            toast(t('download.noResponse'), 'info');
            return;
        }

        var blob = new Blob([text], { type: 'application/json' });
        var a = document.createElement('a');
        a.href = URL.createObjectURL(blob);
        a.download = filename;
        a.click();
        URL.revokeObjectURL(a.href);
        toast(t('download.done', { name: filename }), 'success');
    }

    function formatBytes(bytes) {
        if (bytes === 0) return '0 B';
        if (bytes < 1024) return bytes + ' B';
        if (bytes < 1048576) return (bytes / 1024).toFixed(1) + ' KB';
        return (bytes / 1048576).toFixed(1) + ' MB';
    }

    function formatJson(json) {
        try {
            return JSON.stringify(JSON.parse(json), null, 2);
        } catch {
            return json;
        }
    }

    // Cheap inline JSON validation for the request editors. Empty input
    // is treated as valid (the user is mid-edit, not actively wrong).
    // Returns { ok: bool, error: string|null }. The status line under
    // the editor uses this and the .ok / .error class to flip colour
    // and pin a parser hint when something is broken.
    function validateJsonText(text) {
        var trimmed = (text || '').trim();
        if (!trimmed) return { ok: true, error: null, empty: true };
        try {
            JSON.parse(trimmed);
            return { ok: true, error: null, empty: false };
        } catch (e) {
            return { ok: false, error: e.message || 'Invalid JSON', empty: false };
        }
    }

    // Pairs a textarea with its status element so the validation feedback
    // updates as the user types. Used for both the single-message and
    // multi-message JSON editors. The initial validation pass runs once
    // synchronously so the status reflects the textarea's starting value
    // (template / restored state) without waiting for an input event.
    function attachJsonValidator(textarea, statusEl) {
        function update() {
            var result = validateJsonText(textarea.value);
            statusEl.classList.remove('ok', 'error', 'empty');
            if (result.empty) {
                statusEl.classList.add('empty');
                statusEl.textContent = '';
            } else if (result.ok) {
                statusEl.classList.add('ok');
                statusEl.textContent = t('helpers.validJson');
            } else {
                statusEl.classList.add('error');
                statusEl.textContent = '\u26A0 ' + result.error;
            }
        }
        textarea.addEventListener('input', update);
        update();
    }

    function highlightJson(json) {
        var formatted;
        try {
            formatted = JSON.stringify(JSON.parse(json), null, 2);
        } catch {
            return escapeHtml(json);
        }
        return formatted.replace(
            /("(?:\\.|[^"\\])*")\s*:|("(?:\\.|[^"\\])*")|([-+]?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?)|(\btrue\b|\bfalse\b)|(\bnull\b)/g,
            function (match, key, str, num, bool_, null_) {
                if (key) return '<span class="bowire-json-key">' + escapeHtml(key) + '</span>:';
                if (str) return '<span class="bowire-json-string">' + escapeHtml(str) + '</span>';
                if (num) return '<span class="bowire-json-number">' + escapeHtml(num) + '</span>';
                if (bool_) return '<span class="bowire-json-boolean">' + escapeHtml(bool_) + '</span>';
                if (null_) return '<span class="bowire-json-null">' + escapeHtml(null_) + '</span>';
                return escapeHtml(match);
            }
        );
    }

    // Walks a parsed JSON value and emits the same syntax-highlighted
    // markup as highlightJson(), but each key and leaf carries a
    // data-json-path attribute. The response-pane click handler copies
    // that path as a ${response.X} chaining variable so the user can
    // paste it straight into the next request body.
    //
    // Path format matches walkJsonPath() in prologue.js: dot-separated
    // keys for both objects and array indices (no brackets). That's the
    // syntax the chaining engine accepts, so what the user sees in the
    // toast is exactly what they can paste.
    function highlightJsonInteractive(rawText) {
        var parsed;
        try {
            parsed = typeof rawText === 'string' ? JSON.parse(rawText) : rawText;
        } catch {
            return escapeHtml(String(rawText));
        }
        return walkJsonForRender(parsed, '', 0);
    }

    function walkJsonForRender(value, path, indent) {
        var pad = '';
        for (var p = 0; p < indent; p++) pad += '  ';
        var nextPad = pad + '  ';
        var pathAttr = ' data-json-path="' + escapeHtml(path) + '"';

        if (value === null) {
            return '<span class="bowire-json-null bowire-json-pickable"' + pathAttr + '>null</span>';
        }
        if (typeof value === 'string') {
            return '<span class="bowire-json-string bowire-json-pickable"' + pathAttr + '>'
                + escapeHtml(JSON.stringify(value)) + '</span>';
        }
        if (typeof value === 'number') {
            return '<span class="bowire-json-number bowire-json-pickable"' + pathAttr + '>'
                + escapeHtml(String(value)) + '</span>';
        }
        if (typeof value === 'boolean') {
            return '<span class="bowire-json-boolean bowire-json-pickable"' + pathAttr + '>'
                + (value ? 'true' : 'false') + '</span>';
        }
        if (Array.isArray(value)) {
            if (value.length === 0) return '[]';
            var aparts = [];
            for (var i = 0; i < value.length; i++) {
                var childPath = path ? path + '.' + i : String(i);
                aparts.push(nextPad + walkJsonForRender(value[i], childPath, indent + 1));
            }
            return '[\n' + aparts.join(',\n') + '\n' + pad + ']';
        }
        if (typeof value === 'object') {
            var keys = Object.keys(value);
            if (keys.length === 0) return '{}';
            var oparts = [];
            for (var k = 0; k < keys.length; k++) {
                var ckey = keys[k];
                var ckpath = path ? path + '.' + ckey : ckey;
                oparts.push(nextPad
                    + '<span class="bowire-json-key bowire-json-pickable" data-json-path="'
                    + escapeHtml(ckpath) + '">'
                    + escapeHtml(JSON.stringify(ckey))
                    + '</span>: '
                    + walkJsonForRender(value[ckey], ckpath, indent + 1));
            }
            return '{\n' + oparts.join(',\n') + '\n' + pad + '}';
        }
        return escapeHtml(String(value));
    }

    function escapeHtml(s) {
        // Full attribute-safe escape — covers `"` and `'` in addition
        // to the three structural characters. Without those two an
        // attacker who controls a JSON path or value could break out
        // of a `data-json-path="…"` wrapper and inject extra
        // attributes / event handlers.
        return s
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    // Collapsible tree view of a JSON value. Uses native <details> /
    // <summary> elements so the browser handles open/close state with
    // zero JS — only the leaf rendering and the data-json-path
    // attributes are ours. Each node carries the same path as
    // highlightJsonInteractive(), so the response-pane click handler
    // can copy ${response.X} chaining variables from either view.
    function renderJsonTree(rawText) {
        var parsed;
        try {
            parsed = typeof rawText === 'string' ? JSON.parse(rawText) : rawText;
        } catch {
            return '<pre class="bowire-json-tree-fallback">' + escapeHtml(String(rawText)) + '</pre>';
        }
        return '<div class="bowire-json-tree">' + treeNodeHtml(parsed, '', null, true) + '</div>';
    }

    function treeNodeHtml(value, path, label, openByDefault) {
        // Leaf values render as a single coloured row with the path
        // attached, just like the inline highlighter — clicking still
        // copies the chaining variable.
        function leafSpan(cls, text, p) {
            return '<span class="' + cls + ' bowire-json-pickable" data-json-path="'
                + escapeHtml(p) + '">' + escapeHtml(text) + '</span>';
        }
        function labelHtml(p) {
            if (label === null || label === undefined) return '';
            return '<span class="bowire-json-tree-label bowire-json-pickable" data-json-path="'
                + escapeHtml(p) + '">' + escapeHtml(JSON.stringify(label)) + '</span>'
                + '<span class="bowire-json-tree-colon">: </span>';
        }

        if (value === null) {
            return '<div class="bowire-json-tree-row">' + labelHtml(path)
                + leafSpan('bowire-json-null', 'null', path) + '</div>';
        }
        if (typeof value === 'string') {
            return '<div class="bowire-json-tree-row">' + labelHtml(path)
                + leafSpan('bowire-json-string', JSON.stringify(value), path) + '</div>';
        }
        if (typeof value === 'number') {
            return '<div class="bowire-json-tree-row">' + labelHtml(path)
                + leafSpan('bowire-json-number', String(value), path) + '</div>';
        }
        if (typeof value === 'boolean') {
            return '<div class="bowire-json-tree-row">' + labelHtml(path)
                + leafSpan('bowire-json-boolean', value ? 'true' : 'false', path) + '</div>';
        }
        // Arrays + objects render as IDE-style collapsible blocks:
        //   collapsed:  "label": [ … ]              (or { … })
        //   expanded:   "label": [
        //                 ...children...
        //               ]                          (closing bracket below)
        // The "3 items"/"3 keys" meta moves out of the inline text
        // into the summary's title attribute — visible on hover, not
        // competing with the JSON itself.
        function containerSummary(openBracket, closeBracket, metaText) {
            return '<summary class="bowire-json-tree-summary" title="' + escapeHtml(metaText) + '">'
                + labelHtml(path)
                + '<span class="bowire-json-tree-bracket">' + openBracket + '</span>'
                + '<span class="bowire-json-tree-ellipsis">' + ' … ' + '</span>'
                + '<span class="bowire-json-tree-bracket bowire-json-tree-bracket-closed">'
                + closeBracket + '</span>'
                + '</summary>';
        }
        function containerClose(closeBracket) {
            return '<div class="bowire-json-tree-row bowire-json-tree-close">'
                + '<span class="bowire-json-tree-bracket">' + closeBracket + '</span></div>';
        }

        if (Array.isArray(value)) {
            var openAttr = openByDefault ? ' open' : '';
            var len = value.length;
            var meta = len + (len === 1 ? ' item' : ' items');
            var summary = containerSummary('[', ']', meta);
            if (len === 0) {
                // Empty array — collapse marker doesn't apply, just
                // print "[]" inline. Stays consistent with the
                // expanded form where children list would be empty.
                return '<div class="bowire-json-tree-row">' + labelHtml(path)
                    + '<span class="bowire-json-tree-bracket">[]</span></div>';
            }
            var children = '';
            for (var i = 0; i < len; i++) {
                var childPath = path ? path + '.' + i : String(i);
                children += treeNodeHtml(value[i], childPath, i, false);
            }
            return '<details class="bowire-json-tree-node"' + openAttr + '>' + summary
                + '<div class="bowire-json-tree-children">' + children + '</div>'
                + containerClose(']')
                + '</details>';
        }
        if (typeof value === 'object') {
            var keys = Object.keys(value);
            var openAttr2 = openByDefault ? ' open' : '';
            var meta2 = keys.length + (keys.length === 1 ? ' key' : ' keys');
            var summary2 = containerSummary('{', '}', meta2);
            if (keys.length === 0) {
                return '<div class="bowire-json-tree-row">' + labelHtml(path)
                    + '<span class="bowire-json-tree-bracket">{}</span></div>';
            }
            var children2 = '';
            for (var k = 0; k < keys.length; k++) {
                var ckey = keys[k];
                var ckpath = path ? path + '.' + ckey : ckey;
                children2 += treeNodeHtml(value[ckey], ckpath, ckey, false);
            }
            return '<details class="bowire-json-tree-node"' + openAttr2 + '>' + summary2
                + '<div class="bowire-json-tree-children">' + children2 + '</div>'
                + containerClose('}')
                + '</details>';
        }
        return '<div class="bowire-json-tree-row">' + escapeHtml(String(value)) + '</div>';
    }

    // ---- #302 — Hoppscotch-parity JSON viewer ------------------------------
    //
    // Returns an HTMLElement that renders a JSON document as a vertical
    // stack of lines, each with:
    //   - a sticky line-number gutter on the left,
    //   - a code line carrying syntax-highlighted content,
    //   - per-path data attributes so the breadcrumb + path-copy can
    //     resolve which JSON node the caret currently sits on.
    //
    // Object / array openers carry a click-to-toggle chevron next to the
    // opening bracket — collapsing replaces the children + closing bracket
    // with a `… N items` preview on the same line. Toggle state lives in
    // the optional `togglesByPath` Set the caller threads through opts;
    // when not supplied the viewer keeps its own anonymous state.
    //
    // opts:
    //   togglesByPath  Set<string>  paths that are collapsed (default open)
    //   onToggle       (path,collapsed)=>void
    //   onSelectLine   (lineInfo)=>void  fired on click — lineInfo carries
    //                                   `path` (deepest data-json-path on
    //                                   the line) for the breadcrumb.
    //   wrap           bool — when true, lines wrap at the pane width;
    //                  when false (default) they overflow horizontally.
    function renderJsonViewer(rawText, opts) {
        opts = opts || {};
        var parsed;
        var parseFailed = false;
        try {
            parsed = typeof rawText === 'string' ? JSON.parse(rawText) : rawText;
        } catch {
            parseFailed = true;
        }
        var viewer = el('div', {
            className: 'bowire-json-viewer' + (opts.wrap ? ' is-wrap' : ''),
            tabIndex: '0'
        });
        if (parseFailed || parsed === undefined) {
            // Fallback — render the raw text inline with line numbers but
            // no collapse / path metadata. Operator can still scroll +
            // search; the breadcrumb just stays empty.
            var rawLines = String(rawText == null ? '' : rawText).split(/\r?\n/);
            for (var rl = 0; rl < rawLines.length; rl++) {
                viewer.appendChild(_jsonViewerLineEl(rl + 1, _jsonViewerEscape(rawLines[rl]), '', opts));
            }
            return viewer;
        }
        var togglesByPath = opts.togglesByPath instanceof Set ? opts.togglesByPath : new Set();
        var state = {
            lineNo: 0,
            togglesByPath: togglesByPath,
            wrap: !!opts.wrap,
            onToggle: typeof opts.onToggle === 'function' ? opts.onToggle : null,
            lines: []  // accumulator of {lineNo, html, path}
        };
        function _rebuildViewerLines() {
            state.lineNo = 0;
            state.lines = [];
            _jsonViewerWalk(state, parsed, '', /*indent*/ 0, /*labelPrefix*/ '', /*trailingComma*/ false);
            viewer.textContent = '';
            for (var i = 0; i < state.lines.length; i++) {
                var ln = state.lines[i];
                viewer.appendChild(_jsonViewerLineEl(
                    ln.lineNo, ln.html, ln.path || '', opts,
                    ln.collapsePath, ln.collapsed));
            }
            // Every line is new, so everything a decorator stamped on
            // the old ones — the semantic badges, the map widget's
            // coord paths — is gone. The host that decorated the tree
            // left a redecorate hook on the tree root; run it, or a
            // single expand would end the hover-sync until the next
            // frame happened to re-render the viewer.
            for (var host = viewer; host; host = host.parentNode) {
                if (typeof host.__bowireRedecorate === 'function') {
                    try { host.__bowireRedecorate(); } catch (e) { console.error('[bowire-json-viewer] redecorate', e); }
                    break;
                }
            }
        }
        _rebuildViewerLines();
        // Expose a rebuild hook + the live togglesByPath Set on the
        // viewer node itself so toolbar/Expand-all/Collapse-all and the
        // map widget's "click pin → expand parents + scroll" path can
        // mutate state and re-render in-place without going through a
        // full workbench render() (which would tear down the map's
        // WebGL canvas). Both viewers in the standalone Tool need this
        // because the streaming detail body is recreated on every
        // frame switch and the lookup must resolve at event-time.
        viewer.__bowireRebuildViewerLines = _rebuildViewerLines;
        viewer.__bowireTogglesByPath = state.togglesByPath;
        // Click-to-collapse: the chevron (now in the gutter, Hoppscotch
        // style) AND any opener-line body click both toggle. The viewer
        // delegates at the root so morphdom re-renders don't drop the
        // handler. The chevron and the line carry the same
        // data-collapse-path / data-collapse-line-path attribute; we
        // sniff in priority order so a click in the gutter is read as
        // chevron-click first.
        viewer.addEventListener('click', function (e) {
            var chev = e.target.closest && e.target.closest('.bowire-json-viewer-gutter-chev[data-collapse-path]');
            var lineToggle = !chev && e.target.closest
                && e.target.closest('.bowire-json-viewer-line[data-collapse-line-path]');
            // Suppress line-body toggle when the click was on the
            // line-number itself — the gutter belongs to the chevron
            // contract; selecting a line number for copy/inspect
            // shouldn't collapse the node.
            if (lineToggle && e.target.closest('.bowire-json-viewer-gutter-no')) {
                return;
            }
            if (chev || lineToggle) {
                var p = (chev || lineToggle).getAttribute(
                    chev ? 'data-collapse-path' : 'data-collapse-line-path') || '';
                if (state.togglesByPath.has(p)) state.togglesByPath.delete(p);
                else state.togglesByPath.add(p);
                // Rebuild in-place so the viewer is self-contained — no
                // upstream render() needed. The optional onToggle callback
                // still fires for callers that want to persist the open
                // state across full re-renders (request-builder.js does
                // this via rv.togglesByPath).
                _rebuildViewerLines();
                if (state.onToggle) state.onToggle(p, state.togglesByPath.has(p));
                return;  // selection handler runs only when neither toggle target was hit
            }
            // Otherwise let the caller resolve which JSON node was clicked
            // so it can update its breadcrumb. We pass the deepest line
            // that carries a data-json-path attribute.
            if (typeof opts.onSelectLine === 'function') {
                var row = e.target.closest && e.target.closest('.bowire-json-viewer-line');
                if (!row) return;
                var path = row.getAttribute('data-line-path') || '';
                opts.onSelectLine({ path: path, lineNo: parseInt(row.getAttribute('data-line-no') || '0', 10) });
            }
        });
        // Track caret movement via keyboard nav too — Arrow-up/Arrow-down
        // through the viewer (when it has focus) should also refresh the
        // breadcrumb. Cheap delegation: read the current row from the
        // active element / selection.
        viewer.addEventListener('keyup', function (e) {
            if (typeof opts.onSelectLine !== 'function') return;
            if (e.key !== 'ArrowUp' && e.key !== 'ArrowDown') return;
            var sel = window.getSelection && window.getSelection();
            if (!sel || sel.rangeCount === 0) return;
            var node = sel.anchorNode;
            if (!node) return;
            var row = node.nodeType === 1 ? node : node.parentElement;
            row = row && row.closest && row.closest('.bowire-json-viewer-line');
            if (!row) return;
            opts.onSelectLine({
                path: row.getAttribute('data-line-path') || '',
                lineNo: parseInt(row.getAttribute('data-line-no') || '0', 10)
            });
        });
        return viewer;
    }

    function _jsonViewerLineEl(lineNo, html, path, opts, collapsePath, collapsed) {
        var row = document.createElement('div');
        row.className = 'bowire-json-viewer-line';
        row.setAttribute('data-line-no', String(lineNo));
        if (path !== undefined && path !== null) row.setAttribute('data-line-path', path);
        // Lines that ARE collapsible (object/array opener lines) carry
        // the toggle path on the row too so a click on the JSON body
        // toggles in addition to the gutter chevron — Hoppscotch
        // parity. Operator feedback: 'that you can alternatively
        // simply click on the node to open it should be kept, just
        // move the open/close symbol into the vertical band.'
        if (collapsePath) row.setAttribute('data-collapse-line-path', collapsePath);

        var gutter = document.createElement('span');
        gutter.className = 'bowire-json-viewer-gutter';

        // Line number — right-aligned inside its own slot so the chevron
        // sits flush at the gutter's right edge regardless of how wide
        // the line number is.
        var lineNoEl = document.createElement('span');
        lineNoEl.className = 'bowire-json-viewer-gutter-no';
        lineNoEl.textContent = String(lineNo);
        gutter.appendChild(lineNoEl);

        // Chevron slot — always present so the gutter column width
        // stays stable across lines, but only rendered as an
        // interactive chevron on opener lines. Hoppscotch puts the
        // collapse toggle in the gutter so every node's chevron lines
        // up on the same vertical column.
        var chevSlot = document.createElement('span');
        chevSlot.className = 'bowire-json-viewer-gutter-chev';
        if (collapsePath) {
            chevSlot.classList.add(collapsed ? 'is-collapsed' : 'is-open');
            chevSlot.setAttribute('data-collapse-path', collapsePath);
            chevSlot.setAttribute('title', collapsed ? t('common.expand') : t('common.collapse'));
            chevSlot.textContent = collapsed ? '▶' : '▼';
        }
        gutter.appendChild(chevSlot);

        var code = document.createElement('span');
        code.className = 'bowire-json-viewer-code';
        code.innerHTML = html;
        row.appendChild(gutter);
        row.appendChild(code);
        return row;
    }

    function _jsonViewerEscape(s) {
        // Escape the five HTML special chars. The viewer interpolates
        // this output BOTH into text bodies AND into double-quoted
        // attribute values (data-json-path="…"), so leaving out " + '
        // — as v1 did — opened a CodeQL js/incomplete-html-attribute-
        // sanitization warning (alerts #1762, #1763) where a JSON
        // key containing " could break out of the attribute.
        return String(s == null ? '' : s)
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    // Walk the parsed JSON, accumulating one line entry per source line in
    // the pretty-printed output. The walker prints openers/closers on
    // separate lines (canonical 2-space pretty-print shape) so the line
    // numbers line up with what an operator would see in `jq` output.
    //
    // `labelPrefix` is the rendered key + colon when this value is an
    // object property; '' for array elements / the root value.
    // `trailingComma` true when this value's closing line needs a comma.
    function _jsonViewerWalk(state, value, path, indent, labelPrefix, trailingComma) {
        var pad = '';
        for (var p = 0; p < indent; p++) pad += '  ';
        var nextPad = pad + '  ';
        var comma = trailingComma ? ',' : '';

        // Leaf — single line.
        if (value === null || typeof value !== 'object') {
            var leaf = _jsonViewerLeafHtml(value, path);
            _pushJsonLine(state, pad + labelPrefix + leaf + comma, path);
            return;
        }

        // Array / object: opener line + (children OR ellipsis-preview) +
        // closer line. Collapsed state replaces the body with `… N items`.
        var isArr = Array.isArray(value);
        var keys = isArr ? null : Object.keys(value);
        var len = isArr ? value.length : keys.length;
        var openBracket = isArr ? '[' : '{';
        var closeBracket = isArr ? ']' : '}';
        var noun = isArr
            ? (len === 1 ? 'item' : 'items')
            : (len === 1 ? 'key' : 'keys');

        // Empty container — collapse to single-line `[]` / `{}`.
        if (len === 0) {
            _pushJsonLine(state,
                pad + labelPrefix + '<span class="bowire-json-viewer-bracket">'
                + openBracket + closeBracket + '</span>' + comma, path);
            return;
        }

        var collapsed = state.togglesByPath.has(path || '__root__');
        var chevPath = path || '__root__';

        // Chevron moved into the gutter (Hoppscotch parity) — line
        // builder now reads collapsePath + collapsed off the line
        // entry and renders the icon in a fixed gutter slot. The
        // opener bracket no longer carries the inline chev span.
        if (collapsed) {
            // Single-line preview replaces the children + closing bracket.
            var preview = pad + labelPrefix
                + '<span class="bowire-json-viewer-bracket">' + openBracket + '</span>'
                + '<span class="bowire-json-viewer-collapsed-preview"> … '
                + len + ' ' + noun + ' </span>'
                + '<span class="bowire-json-viewer-bracket">' + closeBracket + '</span>'
                + comma;
            _pushJsonLine(state, preview, path, chevPath, true);
            return;
        }

        // Expanded — opener line, recursive children, closer line.
        _pushJsonLine(state,
            pad + labelPrefix
            + '<span class="bowire-json-viewer-bracket">' + openBracket + '</span>',
            path, chevPath, false);
        if (isArr) {
            for (var i = 0; i < len; i++) {
                var childPath = path ? path + '.' + i : String(i);
                _jsonViewerWalk(state, value[i], childPath, indent + 1, '', i < len - 1);
            }
        } else {
            for (var k = 0; k < len; k++) {
                var ckey = keys[k];
                var ckpath = path ? path + '.' + ckey : ckey;
                var keyLabel = '<span class="bowire-json-key bowire-json-pickable" data-json-path="'
                    + _jsonViewerEscape(ckpath) + '">'
                    + _jsonViewerEscape(JSON.stringify(ckey)) + '</span>: ';
                _jsonViewerWalk(state, value[ckey], ckpath, indent + 1, keyLabel, k < len - 1);
            }
        }
        _pushJsonLine(state,
            pad + '<span class="bowire-json-viewer-bracket">' + closeBracket + '</span>' + comma,
            path);
    }

    function _jsonViewerLeafHtml(value, path) {
        var pathAttr = ' data-json-path="' + _jsonViewerEscape(path) + '"';
        if (value === null) {
            return '<span class="bowire-json-null bowire-json-pickable"' + pathAttr + '>null</span>';
        }
        if (typeof value === 'string') {
            return '<span class="bowire-json-string bowire-json-pickable"' + pathAttr + '>'
                + _jsonViewerEscape(JSON.stringify(value)) + '</span>';
        }
        if (typeof value === 'number') {
            return '<span class="bowire-json-number bowire-json-pickable"' + pathAttr + '>'
                + _jsonViewerEscape(String(value)) + '</span>';
        }
        if (typeof value === 'boolean') {
            return '<span class="bowire-json-boolean bowire-json-pickable"' + pathAttr + '>'
                + (value ? 'true' : 'false') + '</span>';
        }
        return _jsonViewerEscape(String(value));
    }

    function _pushJsonLine(state, html, path, collapsePath, collapsed) {
        state.lineNo += 1;
        state.lines.push({
            lineNo: state.lineNo,
            html: html,
            path: path || '',
            // Opener lines (object / array) carry a collapsePath +
            // collapsed flag so the line renderer can emit a chevron
            // in the gutter (Hoppscotch parity, operator request).
            collapsePath: collapsePath || null,
            collapsed: !!collapsed
        });
    }

    /**
     * Walk a parsed value and return a Set of every container path so
     * a Collapse-all action can fill togglesByPath in one shot. Empty
     * path is represented via the '__root__' sentinel matching the
     * walker in renderJsonViewer. Used by every JSON-viewer toolbar
     * (standalone Tool + embedded request-builder); request-builder.js
     * still keeps its own `_allContainerPaths` shim that delegates to
     * this util.
     */
    function bowireAllContainerPaths(raw) {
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

    /**
     * Convert a JSONPath-with-brackets (`$.foo[0].bar` or `foo[0].bar`)
     * to the dot-only chain form (`foo.0.bar`) the JSON viewer's
     * `data-line-path` / `data-json-path` attributes use. Idempotent
     * on already-chain-form input. Stripping a leading `$.` is part
     * of the contract because every JSONPath the framework hands the
     * viewer side carries the root marker, while the viewer itself
     * never emits it.
     *
     * Without this conversion the map → JSON reverse hover never
     * matched on responses with arrays (situationObjects[N]) — the
     * dispatched parentPath retained `[0]` and the selector
     * `[data-line-path="foo[0].bar"]` missed the actual viewer rows
     * (which carry `foo.0.bar`).
     */
    function bowireJsonPathToChainPath(p) {
        if (typeof p !== 'string' || !p) return '';
        var s = p;
        if (s.indexOf('$.') === 0) s = s.substring(2);
        else if (s === '$') return '';
        // foo[0] → foo.0; foo[0][1] → foo.0.1.
        s = s.replace(/\[(\d+)\]/g, '.$1');
        // Drop accidental leading '.' that the substitution can
        // introduce when the path was '$[0]' rather than '$.[0]'
        // (rare, but the detector is allowed to emit it).
        if (s.charAt(0) === '.') s = s.substring(1);
        return s;
    }

    /**
     * Build a JSON-viewer toolbar (Expand-all / Collapse-all / Wrap /
     * Search / Copy / Download) for the standalone-Tool response
     * panes. Pairs with the viewer built by `renderJsonViewer`.
     *
     * Wrap and search mutate per-viewer state stashed on the wrapper
     * itself — local to each instance so the streaming-detail body
     * (recreated per frame) doesn't leak state into the unary body
     * and vice-versa. Expand / Collapse mutate the live togglesByPath
     * Set the viewer published on `viewer.__bowireTogglesByPath`,
     * then call `viewer.__bowireRebuildViewerLines()` so the viewer
     * re-renders in place — no workbench render() call, the map's
     * WebGL canvas survives intact.
     *
     * Returns a wrapper element containing the toolbar + the viewer.
     * Caller appends this wrapper exactly where it would have appended
     * the viewer; the toolbar is keyed on the same morphdom node.
     *
     * opts:
     *   raw        — original raw text / parsed object — used for
     *                Copy + Download + Collapse-all walker.
     *   downloadName — base filename (no extension) for the Download
     *                  action. Defaults to 'response'.
     *   contentType — optional Content-Type string; picks the
     *                 download extension when present (json / xml /
     *                 html / bin) — falls back to .json on
     *                 looks-like-JSON sniff.
     */
    function bowireRenderJsonViewerWithToolbar(viewer, opts) {
        opts = opts || {};
        var raw = opts.raw;
        var wrapper = el('div', { className: 'bowire-json-viewer-wrap' });

        // Per-instance state — survives in-place mutations because we
        // hand the actual viewer + toolbar around the same wrapper.
        var local = {
            wrap: !!viewer.classList.contains('is-wrap'),
            searchOpen: false,
            search: ''
        };

        var toolbar = el('div', { className: 'bowire-json-toolbar' });

        // Search bar — collapsed by default, expands inline when
        // the Search button toggles or Ctrl/Cmd+F is pressed inside
        // the viewer. The input keeps focus across keystrokes
        // because no render() runs.
        var searchBar = el('div', {
            className: 'bowire-json-toolbar-search-bar'
        });
        searchBar.style.display = 'none';
        var searchInput = el('input', {
            type: 'text',
            placeholder: t('search.placeholder'),
            className: 'bowire-json-toolbar-search-input',
            onInput: function (e) {
                local.search = e.target.value;
                _applyJsonSearch(viewer, local.search);
                _resetJsonSearchCursor(viewer);
            },
            onKeyDown: function (e) {
                if (e.key === 'Escape') {
                    e.preventDefault();
                    closeSearch();
                } else if (e.key === 'Enter') {
                    e.preventDefault();
                    _stepJsonSearch(viewer, e.shiftKey ? -1 : 1);
                }
            }
        });
        searchBar.appendChild(searchInput);
        searchBar.appendChild(el('button', {
            type: 'button',
            className: 'bowire-json-toolbar-search-close',
            title: t('search.close'),
            textContent: '×',
            onClick: function () { closeSearch(); }
        }));

        function openSearch() {
            local.searchOpen = true;
            searchBar.style.display = '';
            searchBtn.classList.add('is-on');
            try { searchInput.focus(); searchInput.select(); } catch {}
        }
        function closeSearch() {
            local.searchOpen = false;
            local.search = '';
            searchInput.value = '';
            searchBar.style.display = 'none';
            searchBtn.classList.remove('is-on');
            _applyJsonSearch(viewer, '');
            _resetJsonSearchCursor(viewer);
        }

        // Capture Ctrl/Cmd+F from the viewer so the toolbar's search
        // beats the browser's native find-in-page when the operator's
        // focus is on the JSON tree.
        viewer.addEventListener('keydown', function (e) {
            if ((e.ctrlKey || e.metaKey) && (e.key === 'f' || e.key === 'F')) {
                e.preventDefault();
                openSearch();
            }
        });

        // ---- buttons ----
        var expandBtn = _jsonToolbarBtn('⤢', t('json.expandAll'), false, function () {
            var toggles = viewer.__bowireTogglesByPath;
            if (!(toggles instanceof Set)) return;
            toggles.clear();
            if (typeof viewer.__bowireRebuildViewerLines === 'function') {
                viewer.__bowireRebuildViewerLines();
            }
            if (local.search) _applyJsonSearch(viewer, local.search);
        });
        var collapseBtn = _jsonToolbarBtn('⊟', t('json.collapseAll'), false, function () {
            var toggles = viewer.__bowireTogglesByPath;
            if (!(toggles instanceof Set)) return;
            var all = bowireAllContainerPaths(raw);
            toggles.clear();
            all.forEach(function (p) { toggles.add(p); });
            if (typeof viewer.__bowireRebuildViewerLines === 'function') {
                viewer.__bowireRebuildViewerLines();
            }
            if (local.search) _applyJsonSearch(viewer, local.search);
        });
        var wrapBtn = _jsonToolbarBtn('↩', t('json.wrapLines'), local.wrap, function () {
            local.wrap = !local.wrap;
            viewer.classList.toggle('is-wrap', local.wrap);
            wrapBtn.classList.toggle('is-on', local.wrap);
        });
        var searchBtn = _jsonToolbarBtn('⌕', t('json.search'), false, function () {
            if (local.searchOpen) closeSearch();
            else openSearch();
        });
        var copyBtn = _jsonToolbarBtn('⧉', t('json.copyBody'), false, function () {
            try {
                var txt = typeof raw === 'string'
                    ? raw
                    : JSON.stringify(raw, null, 2);
                navigator.clipboard.writeText(txt).then(
                    function () {
                        if (typeof toast === 'function') {
                            toast(t('clipboard.responseCopied'), 'success');
                        }
                    },
                    function () {
                        if (typeof toast === 'function') {
                            toast(t('clipboard.failed'), 'error');
                        }
                    }
                );
            } catch (_) { /* clipboard errors get swallowed */ }
        });
        var downloadBtn = _jsonToolbarBtn('⬇', t('json.download'), false, function () {
            _downloadJsonViewerBody(raw, opts);
        });

        toolbar.appendChild(expandBtn);
        toolbar.appendChild(collapseBtn);
        toolbar.appendChild(wrapBtn);
        toolbar.appendChild(searchBtn);
        toolbar.appendChild(el('span', {
            className: 'bowire-json-toolbar-spacer'
        }));
        toolbar.appendChild(copyBtn);
        toolbar.appendChild(downloadBtn);

        wrapper.appendChild(toolbar);
        wrapper.appendChild(searchBar);
        wrapper.appendChild(viewer);
        return wrapper;
    }

    function _jsonToolbarBtn(glyph, title, on, onClick) {
        return el('button', {
            type: 'button',
            className: 'bowire-json-toolbar-btn' + (on ? ' is-on' : ''),
            title: title,
            'aria-label': title,
            textContent: glyph,
            onClick: onClick
        });
    }

    /**
     * Apply case-insensitive search highlights to the viewer rows
     * matching `needle`. Empty needle clears all highlights.
     */
    function _applyJsonSearch(viewer, needle) {
        var n = (needle || '').toLowerCase();
        var rows = viewer.querySelectorAll('.bowire-json-viewer-line');
        for (var i = 0; i < rows.length; i++) {
            var row = rows[i];
            var text = (row.textContent || '').toLowerCase();
            if (n && text.indexOf(n) >= 0) row.classList.add('is-search-match');
            else row.classList.remove('is-search-match');
        }
    }

    function _resetJsonSearchCursor(viewer) {
        viewer.__bowireSearchCursor = -1;
    }

    /**
     * Step to the next / previous search-match row and scroll it into
     * view. Wraps around at the ends so the operator can cycle without
     * thinking about bounds.
     */
    function _stepJsonSearch(viewer, dir) {
        var rows = viewer.querySelectorAll('.bowire-json-viewer-line.is-search-match');
        if (rows.length === 0) return;
        var cur = typeof viewer.__bowireSearchCursor === 'number'
            ? viewer.__bowireSearchCursor : -1;
        cur = cur + dir;
        if (cur < 0) cur = rows.length - 1;
        if (cur >= rows.length) cur = 0;
        viewer.__bowireSearchCursor = cur;
        try { rows[cur].scrollIntoView({ behavior: 'smooth', block: 'center' }); }
        catch { rows[cur].scrollIntoView(); }
    }

    /**
     * Canonical "save this string to a file" helper (#182). The workbench
     * repeats the Blob → a[download] → click → revoke idiom in ~10 places;
     * new download sites should call this instead of inlining an 11th copy.
     * Uses the append-to-body + deferred-cleanup shape that dodges the
     * Firefox revoke race.
     */
    function downloadTextFile(content, filename, mime) {
        try {
            var blob = new Blob([content == null ? '' : String(content)],
                { type: (mime || 'text/plain') + ';charset=utf-8' });
            var url = URL.createObjectURL(blob);
            var a = document.createElement('a');
            a.href = url;
            a.download = filename || 'download.txt';
            document.body.appendChild(a);
            a.click();
            setTimeout(function () {
                try { document.body.removeChild(a); URL.revokeObjectURL(url); } catch {}
            }, 0);
        } catch (_) {
            if (typeof toast === 'function') toast(t('download.failed'), 'error');
        }
    }

    /**
     * Trigger a browser download of the response body. Caller may
     * pass a base filename + content-type hint; otherwise we sniff
     * for JSON shape and fall back to .txt.
     */
    function _downloadJsonViewerBody(raw, opts) {
        if (raw == null) {
            if (typeof toast === 'function') toast(t('download.nothing'), 'info');
            return;
        }
        var contentType = (opts && opts.contentType) ? String(opts.contentType).toLowerCase() : '';
        var ext = 'txt', mime = 'text/plain';
        if (contentType.indexOf('json') >= 0)      { ext = 'json'; mime = 'application/json'; }
        else if (contentType.indexOf('xml') >= 0)  { ext = 'xml';  mime = 'application/xml'; }
        else if (contentType.indexOf('html') >= 0) { ext = 'html'; mime = 'text/html'; }
        else {
            var s = typeof raw === 'string' ? raw : '';
            if (s && (s.charAt(0) === '{' || s.charAt(0) === '[')) {
                ext = 'json'; mime = 'application/json';
            } else if (typeof raw === 'object') {
                ext = 'json'; mime = 'application/json';
            }
        }
        var body = typeof raw === 'string' ? raw : (function () {
            try { return JSON.stringify(raw, null, 2); }
            catch (_) { return String(raw); }
        })();
        var name = ((opts && opts.downloadName) || 'response') + '.' + ext;
        try {
            var blob = new Blob([body], { type: mime + ';charset=utf-8' });
            var url = URL.createObjectURL(blob);
            var a = document.createElement('a');
            a.href = url;
            a.download = name;
            document.body.appendChild(a);
            a.click();
            setTimeout(function () {
                try { document.body.removeChild(a); URL.revokeObjectURL(url); } catch {}
            }, 0);
        } catch (_) {
            if (typeof toast === 'function') toast(t('download.failed'), 'error');
        }
    }

    /**
     * Smooth-scroll the JSON viewer to the row whose chain-form path
     * matches `chainPath`. Auto-expands every collapsed ancestor on
     * the path so the target line is actually rendered before the
     * scroll. Returns true when a row was found, false otherwise so
     * callers can fall back / toast on miss.
     *
     * The viewer must have been built by renderJsonViewer (carries
     * `__bowireRebuildViewerLines` + `__bowireTogglesByPath`).
     * Designed for the map widget's "click pin → centre JSON" path
     * but kept kind-agnostic — image / chart / audio viewers can
     * reuse it the same way without core importing them.
     */
    function bowireScrollJsonViewerToPath(viewer, chainPath) {
        if (!viewer || !chainPath) return false;
        var toggles = viewer.__bowireTogglesByPath;
        var rebuild = viewer.__bowireRebuildViewerLines;
        if (toggles instanceof Set && typeof rebuild === 'function') {
            // Walk every prefix of the target path and unhide any
            // ancestor that was collapsed. The walker's '__root__'
            // sentinel covers the case where the root itself is the
            // collapsed container.
            var prefixes = ['__root__'];
            var segs = chainPath.split('.');
            for (var i = 0; i < segs.length - 1; i++) {
                prefixes.push(segs.slice(0, i + 1).join('.'));
            }
            var dirty = false;
            for (var p = 0; p < prefixes.length; p++) {
                if (toggles.has(prefixes[p])) {
                    toggles.delete(prefixes[p]);
                    dirty = true;
                }
            }
            if (dirty) rebuild();
        }
        // CSS.escape is universally available in every browser we
        // target (Chromium 46+, Firefox 31+, Safari 10+). The fallback
        // is defence-in-depth for synthetic test environments + escapes
        // every char CSS attribute selectors actually treat as special,
        // not just " — CodeQL alert #1778 (js/incomplete-sanitization).
        var safe = (typeof CSS !== 'undefined' && CSS.escape)
            ? CSS.escape(chainPath)
            : chainPath.replace(/[!"#$%&'()*+,./:;<=>?@[\\\]^`{|}~]/g, '\\$&');
        var row = viewer.querySelector('[data-line-path="' + safe + '"]');
        if (!row) return false;
        try { row.scrollIntoView({ behavior: 'smooth', block: 'center' }); }
        catch { row.scrollIntoView(); }
        // Brief amber flash so the eye lands on the target line.
        row.classList.add('is-coord-scroll-flash');
        setTimeout(function () {
            row.classList.remove('is-coord-scroll-flash');
        }, 1400);
        return true;
    }

    // Render an object dictionary as a `Key: value` list — used by the
    // Headers tab in the response viewer (Phase D groundwork). Returns a
    // DOM element, never null.
    function renderHeaderList(headers) {
        var wrap = el('div', { className: 'bowire-response-headers' });
        if (!headers || typeof headers !== 'object') {
            wrap.appendChild(el('div', {
                className: 'bowire-response-empty',
                textContent: t('headers.none')
            }));
            return wrap;
        }
        var keys = Object.keys(headers);
        if (keys.length === 0) {
            wrap.appendChild(el('div', {
                className: 'bowire-response-empty',
                textContent: t('headers.none')
            }));
            return wrap;
        }
        keys.sort(function (a, b) { return a.localeCompare(b); });
        var table = el('div', { className: 'bowire-response-headers-table' });
        for (var i = 0; i < keys.length; i++) {
            var k = keys[i];
            var v = headers[k];
            table.appendChild(el('div', { className: 'bowire-response-headers-row' },
                el('div', { className: 'bowire-response-headers-key',
                    textContent: k }),
                el('div', { className: 'bowire-response-headers-val',
                    textContent: Array.isArray(v) ? v.join(', ') : String(v == null ? '' : v) })
            ));
        }
        wrap.appendChild(table);
        return wrap;
    }

    // Estimate response body size — used by the status meta strip + the
    // download filename hint. Counts UTF-8 bytes when the body is a
    // string, falls back to JSON stringify for object inputs.
    function jsonViewerByteLength(raw) {
        try {
            var s = typeof raw === 'string' ? raw : JSON.stringify(raw);
            if (!s) return 0;
            // Cheap UTF-8 size: Blob constructor handles encoding for us.
            return new Blob([s]).size;
        } catch (_) {
            return 0;
        }
    }

    function formatByteSize(bytes) {
        if (bytes == null || isNaN(bytes)) return '';
        if (bytes < 1024) return bytes + ' B';
        if (bytes < 1024 * 1024) return (bytes / 1024).toFixed(1).replace(/\.0$/, '') + ' kB';
        return (bytes / (1024 * 1024)).toFixed(2).replace(/\.00$/, '') + ' MB';
    }

    // Map HTTP status numbers to short phrases for the status meta strip.
    // Covers the codes operators actually run into; falls back to "" for
    // anything we don't recognise so the chip stays just a number.
    function httpStatusPhrase(status) {
        if (status === null || status === undefined) return '';
        var n = parseInt(status, 10);
        if (isNaN(n)) return '';
        var phrases = {
            200: 'OK', 201: 'Created', 202: 'Accepted', 204: 'No Content',
            301: 'Moved Permanently', 302: 'Found', 304: 'Not Modified',
            307: 'Temporary Redirect', 308: 'Permanent Redirect',
            400: 'Bad Request', 401: 'Unauthorized', 403: 'Forbidden',
            404: 'Not Found', 405: 'Method Not Allowed', 408: 'Request Timeout',
            409: 'Conflict', 410: 'Gone', 415: 'Unsupported Media Type',
            422: 'Unprocessable Entity', 429: 'Too Many Requests',
            500: 'Internal Server Error', 501: 'Not Implemented',
            502: 'Bad Gateway', 503: 'Service Unavailable', 504: 'Gateway Timeout'
        };
        return phrases[n] || '';
    }

    /**
     * initResizer — orientation-aware request|response pane resizer.
     *
     * Reads the parent .bowire-content's [data-split] attribute to
     * decide whether the divider is horizontal (request|response,
     * vertical bar, ew-resize) or vertical (request over response,
     * horizontal bar, ns-resize).
     *
     * Wires:
     *   - drag-to-resize with min-pane size 200 px / 120 px (h/v),
     *   - two edge maximize toggles (leading + trailing chevrons),
     *   - localStorage persistence per orientation under
     *     bowire_pane_ratio:<orientation> (a 0..1 leading-fraction),
     *   - a ResizeObserver on the parent so re-renders that change
     *     [data-split] re-read the axis,
     *   - ARIA: role="separator" + aria-orientation + aria-valuemin/
     *     max/now on the divider for keyboard / AT consumers.
     *
     * Idempotent — calling initResizer on the same divider twice is a
     * no-op. The marker is an expando property rather than a dataset
     * attribute, because morphdom strips attributes the fresh tree does
     * not carry.
     */
    // #250 — a divider between two neighbouring panes. It trades room
    // between exactly those two; with three panes the third keeps its size.
    // The axis follows the row: side by side it moves on x, stacked on y.
    // Sizes are shares of the row, so a window resize keeps the proportion
    // rather than one pane's pixels. Persisted per workspace through
    // setPaneSplit. Wired once per divider node; the ids are stable across
    // renders and morphdom keeps the node, so the flag on it keeps the
    // listeners from stacking.
    function initPanesDivider(divider) {
        if (!divider || divider.__bowirePanesWired) return;
        divider.__bowirePanesWired = true;
        var dragging = false;
        var leading = null, trailing = null, column = false;
        var start = 0, span = 0;
        var onMove = function (e) {
            if (!dragging || !leading || !trailing || span <= 0) return;
            var pos = column ? e.clientY : e.clientX;
            var share = ((pos - start) / span) * 100;
            share = Math.max(0, Math.min(100, share));
            // Live preview on the two nodes; the model is written on release.
            var lb = parseFloat(leading.style.flexBasis) || 0;
            var tb = parseFloat(trailing.style.flexBasis) || 0;
            var pair = lb + tb;
            if (pair > 0) {
                var min = Math.min(PANE_MIN_WIDTH_PCT, pair / 2);
                var w = Math.max(min, Math.min(pair - min, pair * share / 100));
                leading.style.flexBasis = w + '%';
                trailing.style.flexBasis = (pair - w) + '%';
            }
            divider.__bowirePanesShare = share;
        };
        var onUp = function () {
            if (!dragging) return;
            dragging = false;
            document.body.classList.remove('bowire-panes-resizing', 'bowire-panes-resizing-column');
            document.removeEventListener('mousemove', onMove);
            document.removeEventListener('mouseup', onUp);
            var paneId = leading && leading.dataset ? leading.dataset.paneId : null;
            if (paneId && typeof divider.__bowirePanesShare === 'number') {
                setPaneSplit(paneId, divider.__bowirePanesShare);
            }
        };
        divider.addEventListener('mousedown', function (e) {
            if (e.button !== 0) return;
            e.preventDefault();
            e.stopPropagation();
            leading = divider.previousElementSibling;
            trailing = divider.nextElementSibling;
            if (!leading || !trailing) return;
            column = !!(divider.parentNode && divider.parentNode.classList.contains('bowire-panes-column'));
            // The pair's extent on screen, from the leading pane's start to
            // the trailing pane's end — the pointer is read against that,
            // not against the whole row, because only these two move.
            var a = leading.getBoundingClientRect();
            var b = trailing.getBoundingClientRect();
            start = column ? a.top : a.left;
            span = column ? (b.bottom - a.top) : (b.right - a.left);
            dragging = true;
            document.body.classList.add(column ? 'bowire-panes-resizing-column' : 'bowire-panes-resizing');
            document.addEventListener('mousemove', onMove);
            document.addEventListener('mouseup', onUp);
        });
        // Double-click: the two neighbours share their room evenly.
        divider.addEventListener('dblclick', function () {
            var lead = divider.previousElementSibling;
            var paneId = lead && lead.dataset ? lead.dataset.paneId : null;
            if (paneId) { setPaneSplit(paneId, 50); render(); }
        });
    }

    function initResizer(divider, leadingPane, trailingPane) {
        if (!divider || !leadingPane || !trailingPane) return;
        // Expando property, not a dataset attribute: morphdom keeps the
        // node and strips any attribute the fresh tree lacks, so a
        // data-* marker set after render is gone by the next one and
        // every render stacked another two listeners plus a
        // ResizeObserver and a MutationObserver on the parent.
        if (divider._bowireResizerWired) return;
        divider._bowireResizerWired = true;

        var parent = divider.parentElement;

        // --- Lazily add the two edge maximize toggles + ARIA chrome ---
        // The chevron icon source matches the sidebar splitter's
        // edge-toggle (>) so the family reads as one design.
        var CHEVRON_SVG = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M9 18l6-6-6-6"/></svg>';
        function _ensureToggles() {
            if (divider.querySelector('.bowire-pane-divider-edge-toggle-leading')) return;
            var leading = document.createElement('button');
            leading.type = 'button';
            leading.className = 'bowire-pane-divider-edge-toggle bowire-pane-divider-edge-toggle-leading';
            leading.setAttribute('data-action', 'max-leading');
            leading.setAttribute('aria-label', t('helpers.maxRequestAria'));
            leading.title = t('helpers.maxRequest');
            leading.innerHTML = '<span>' + CHEVRON_SVG + '</span>';
            var trailing = document.createElement('button');
            trailing.type = 'button';
            trailing.className = 'bowire-pane-divider-edge-toggle bowire-pane-divider-edge-toggle-trailing';
            trailing.setAttribute('data-action', 'max-trailing');
            trailing.setAttribute('aria-label', t('helpers.maxResponseAria'));
            trailing.title = t('helpers.maxResponse');
            trailing.innerHTML = '<span>' + CHEVRON_SVG + '</span>';
            divider.appendChild(leading);
            divider.appendChild(trailing);
        }
        _ensureToggles();

        // --- Orientation helpers (re-read on resize / re-render) ----
        function _orientation() {
            var p = divider.parentElement;
            return (p && p.getAttribute('data-split') === 'vertical')
                ? 'vertical' : 'horizontal';
        }
        // #250 — per-workspace, because the right request/response
        // balance is a property of what you are looking at: a workspace
        // full of large JSON responses wants a different divider than one
        // driving a handful of scalar calls. Still orientation-scoped —
        // the same divider drags two different ways and the two values
        // are not interchangeable.
        function _storageKey() {
            var base = 'bowire_pane_ratio:' + _orientation();
            return (typeof wsKey === 'function') ? wsKey(base) : base;
        }
        // One-time carry-over from the global key this used before it was
        // workspace-scoped, so an operator's existing divider does not
        // jump back to the default on upgrade. BOTH orientations move, not
        // just the one showing now — otherwise flipping the split later
        // would find the other value already deleted.
        function _migrateGlobalRatio() {
            if (typeof wsKey !== 'function') return;
            ['vertical', 'horizontal'].forEach(function (orientation) {
                var legacy = 'bowire_pane_ratio:' + orientation;
                var scoped = wsKey(legacy);
                ['', ':maxed'].forEach(function (suffix) {
                    try {
                        var old = localStorage.getItem(legacy + suffix);
                        if (old === null) return;
                        if (localStorage.getItem(scoped + suffix) === null) {
                            localStorage.setItem(scoped + suffix, old);
                        }
                        localStorage.removeItem(legacy + suffix);
                    } catch { /* ignore */ }
                });
            });
        }
        _migrateGlobalRatio();
        function _minSize() {
            return _orientation() === 'vertical' ? 120 : 200;
        }
        function _applyAria() {
            divider.setAttribute('role', 'separator');
            divider.setAttribute('aria-orientation',
                _orientation() === 'vertical' ? 'horizontal' : 'vertical');
            divider.setAttribute('aria-valuemin', '0');
            divider.setAttribute('aria-valuemax', '100');
        }
        function _setAriaValue(ratio) {
            divider.setAttribute('aria-valuenow', String(Math.round(ratio * 100)));
        }

        // --- Maximize state — persisted per orientation. The pane CSS
        // classes (.is-leading-maxed / .is-trailing-maxed) collapse the
        // opposite pane to 0 + clear the inline flex on the panes so
        // the CSS !important rules can take over.
        //
        // Each helper re-reads the parent at call time rather than using
        // the closure-captured `parent`. Morphdom can preserve the
        // divider DOM node but re-mount it under a fresh parent — the
        // captured reference then points at a detached element and the
        // class toggle has no visual effect. Operator: 'split movement
        // with click also only works the first time; the second time,
        // after you have restored the size, nothing happens on a click
        // on the chevron.' Fresh-read fixes the third-click dead
        // state. ---
        function _liveParent() {
            return divider && divider.parentElement;
        }
        function _isLeadingMaxed() {
            var p = _liveParent();
            return !!(p && p.classList.contains('is-leading-maxed'));
        }
        function _isTrailingMaxed() {
            var p = _liveParent();
            return !!(p && p.classList.contains('is-trailing-maxed'));
        }
        function _clearMaxed() {
            var p = _liveParent();
            if (!p) return;
            p.classList.remove('is-leading-maxed', 'is-trailing-maxed');
            try { localStorage.removeItem(_storageKey() + ':maxed'); } catch { /* ignore */ }
        }
        function _setMaxed(which) {
            var p = _liveParent();
            if (!p) return;
            // Clear inline pane sizes so the CSS class rules win.
            leadingPane.style.flex = '';
            leadingPane.style.width = '';
            leadingPane.style.height = '';
            trailingPane.style.flex = '';
            trailingPane.style.width = '';
            trailingPane.style.height = '';
            p.classList.remove('is-leading-maxed', 'is-trailing-maxed');
            if (which === 'leading') p.classList.add('is-leading-maxed');
            else if (which === 'trailing') p.classList.add('is-trailing-maxed');
            try { localStorage.setItem(_storageKey() + ':maxed', which); } catch { /* ignore */ }
        }

        // --- Ratio persistence + apply. Ratio is the leading pane's
        // share (0..1). Falls back to 0.5 on first load. ---
        function _loadRatio() {
            try {
                var raw = localStorage.getItem(_storageKey());
                if (raw == null) return 0.5;
                var v = parseFloat(raw);
                if (!isFinite(v) || v <= 0 || v >= 1) return 0.5;
                return v;
            } catch { return 0.5; }
        }
        function _saveRatio(ratio) {
            try { localStorage.setItem(_storageKey(), String(ratio)); } catch { /* ignore */ }
        }
        function _applyRatio(ratio) {
            var orientation = _orientation();
            // Inline px-based widths drive the actual size; the CSS
            // grows / shrinks the panes inside the flex row.
            if (orientation === 'horizontal') {
                var totalW = leadingPane.offsetWidth + trailingPane.offsetWidth;
                if (totalW <= 0) {
                    // Layout not measurable yet — fall back to flex-basis percentages.
                    leadingPane.style.flex = ratio + ' 1 0';
                    trailingPane.style.flex = (1 - ratio) + ' 1 0';
                    leadingPane.style.width = '';
                    trailingPane.style.width = '';
                } else {
                    var newL = Math.max(_minSize(), Math.min(totalW - _minSize(), ratio * totalW));
                    leadingPane.style.flex = 'none';
                    leadingPane.style.width = newL + 'px';
                    trailingPane.style.flex = 'none';
                    trailingPane.style.width = (totalW - newL) + 'px';
                }
            } else {
                var totalH = leadingPane.offsetHeight + trailingPane.offsetHeight;
                if (totalH <= 0) {
                    leadingPane.style.flex = ratio + ' 1 0';
                    trailingPane.style.flex = (1 - ratio) + ' 1 0';
                    leadingPane.style.height = '';
                    trailingPane.style.height = '';
                } else {
                    var newT = Math.max(_minSize(), Math.min(totalH - _minSize(), ratio * totalH));
                    leadingPane.style.flex = 'none';
                    leadingPane.style.height = newT + 'px';
                    trailingPane.style.flex = 'none';
                    trailingPane.style.height = (totalH - newT) + 'px';
                }
            }
            _setAriaValue(ratio);
        }
        function _clearInlineSizes() {
            leadingPane.style.flex = '';
            leadingPane.style.width = '';
            leadingPane.style.height = '';
            trailingPane.style.flex = '';
            trailingPane.style.width = '';
            trailingPane.style.height = '';
        }

        // --- Drag handlers ---
        var startCoord = 0;
        var startLeading = 0;
        var startTrailing = 0;
        var isDragging = false;
        var dragAxis = 'horizontal';

        function onPointerDown(e) {
            // Don't start a drag from the edge-toggle buttons.
            if (e.target && e.target.closest && e.target.closest('.bowire-pane-divider-edge-toggle')) {
                return;
            }
            // Clicking the bar while a pane is maxed should restore
            // before allowing a fresh drag from a known geometry.
            if (_isLeadingMaxed() || _isTrailingMaxed()) {
                _clearMaxed();
                _applyRatio(_loadRatio());
            }
            isDragging = true;
            dragAxis = _orientation();
            if (dragAxis === 'horizontal') {
                startCoord = e.clientX;
                startLeading = leadingPane.offsetWidth;
                startTrailing = trailingPane.offsetWidth;
                document.body.style.cursor = 'ew-resize';
            } else {
                startCoord = e.clientY;
                startLeading = leadingPane.offsetHeight;
                startTrailing = trailingPane.offsetHeight;
                document.body.style.cursor = 'ns-resize';
            }
            divider.classList.add('dragging');
            if (parent) parent.classList.add('is-resizing');
            document.body.style.userSelect = 'none';
            document.addEventListener('mousemove', onPointerMove);
            document.addEventListener('mouseup', onPointerUp);
            e.preventDefault();
        }

        function onPointerMove(e) {
            if (!isDragging) return;
            var total = startLeading + startTrailing;
            if (total <= 0) return;
            var min = _minSize();
            if (dragAxis === 'horizontal') {
                var dx = e.clientX - startCoord;
                var newL = Math.max(min, Math.min(total - min, startLeading + dx));
                leadingPane.style.flex = 'none';
                leadingPane.style.width = newL + 'px';
                trailingPane.style.flex = 'none';
                trailingPane.style.width = (total - newL) + 'px';
                _setAriaValue(newL / total);
            } else {
                var dy = e.clientY - startCoord;
                var newT = Math.max(min, Math.min(total - min, startLeading + dy));
                leadingPane.style.flex = 'none';
                leadingPane.style.height = newT + 'px';
                trailingPane.style.flex = 'none';
                trailingPane.style.height = (total - newT) + 'px';
                _setAriaValue(newT / total);
            }
        }

        function onPointerUp() {
            if (!isDragging) return;
            isDragging = false;
            divider.classList.remove('dragging');
            if (parent) parent.classList.remove('is-resizing');
            document.body.style.cursor = '';
            document.body.style.userSelect = '';
            document.removeEventListener('mousemove', onPointerMove);
            document.removeEventListener('mouseup', onPointerUp);
            // Persist the new ratio.
            var ratio;
            if (dragAxis === 'horizontal') {
                var tot = leadingPane.offsetWidth + trailingPane.offsetWidth;
                ratio = tot > 0 ? leadingPane.offsetWidth / tot : 0.5;
            } else {
                var tot2 = leadingPane.offsetHeight + trailingPane.offsetHeight;
                ratio = tot2 > 0 ? leadingPane.offsetHeight / tot2 : 0.5;
            }
            _saveRatio(ratio);
        }

        // --- Edge-toggle clicks ---
        function onToggleClick(e) {
            var btn = e.target && e.target.closest && e.target.closest('.bowire-pane-divider-edge-toggle');
            if (!btn) return;
            e.stopPropagation();
            e.preventDefault();
            var action = btn.getAttribute('data-action');
            // Toggle behaviour — if the requested side is already maxed
            // we restore the saved ratio instead.
            if (action === 'max-leading') {
                if (_isLeadingMaxed()) {
                    _clearMaxed();
                    _applyRatio(_loadRatio());
                } else {
                    _setMaxed('leading');
                }
            } else if (action === 'max-trailing') {
                if (_isTrailingMaxed()) {
                    _clearMaxed();
                    _applyRatio(_loadRatio());
                } else {
                    _setMaxed('trailing');
                }
            }
        }

        divider.addEventListener('mousedown', onPointerDown);
        divider.addEventListener('click', onToggleClick);

        // --- Initial state — apply persisted ratio + maxed-side ---
        _applyAria();
        var ratio = _loadRatio();
        _applyRatio(ratio);
        try {
            var maxed = localStorage.getItem(_storageKey() + ':maxed');
            if (maxed === 'leading' || maxed === 'trailing') {
                _setMaxed(maxed);
            }
        } catch { /* ignore */ }

        // --- Segmented view-switcher hook (B). The statusbar switcher
        // (Request-full / Split / Response-full) drives the SAME maxed
        // state the edge-toggle chevrons + splitter-drag use — no new
        // state model, just a second, more discoverable control surface.
        // Rebound on every render (initResizer runs per-render in a rAF)
        // so the closure always points at the live divider / panes. ---
        window.__bowirePaneView = {
            getMode: function () {
                if (_isLeadingMaxed()) return 'leading';
                if (_isTrailingMaxed()) return 'trailing';
                return 'split';
            },
            setMode: function (mode) {
                if (mode === 'leading') _setMaxed('leading');
                else if (mode === 'trailing') _setMaxed('trailing');
                else { _clearMaxed(); _applyRatio(_loadRatio()); }
                if (typeof syncPaneViewSwitcher === 'function') syncPaneViewSwitcher();
            }
        };
        if (typeof syncPaneViewSwitcher === 'function') syncPaneViewSwitcher();

        // --- React to orientation flips at runtime. The workbench
        // toggle stores splitMode in localStorage + calls render(); the
        // new content node has [data-split] set inline but our inline
        // px-widths are stale (they're in the old axis). On every
        // observed parent size change, if the data-split differs from
        // what we last applied for, clear inline sizes + re-apply the
        // saved ratio for the new axis. ---
        var lastOrientation = _orientation();
        function _reapplyForOrientation() {
            var cur = _orientation();
            if (cur !== lastOrientation) {
                lastOrientation = cur;
                _clearInlineSizes();
                _applyAria();
                _applyRatio(_loadRatio());
                // Re-pick the per-orientation maxed-side too.
                try {
                    parent.classList.remove('is-leading-maxed', 'is-trailing-maxed');
                    var maxed2 = localStorage.getItem(_storageKey() + ':maxed');
                    if (maxed2 === 'leading' || maxed2 === 'trailing') {
                        _setMaxed(maxed2);
                    }
                } catch { /* ignore */ }
            }
        }
        if (parent && typeof ResizeObserver !== 'undefined') {
            try {
                var ro = new ResizeObserver(function () { _reapplyForOrientation(); });
                ro.observe(parent);
            } catch { /* ignore */ }
        }
        // Mutation observer catches the data-split flip even when the
        // parent's size doesn't change (e.g. the toggle happens but the
        // container box is identical because the panes just rotate).
        if (parent && typeof MutationObserver !== 'undefined') {
            try {
                var mo = new MutationObserver(function () { _reapplyForOrientation(); });
                mo.observe(parent, { attributes: true, attributeFilter: ['data-split'] });
            } catch { /* ignore */ }
        }
    }

    function shortType(type) {
        switch (type) {
            case 'Unary': return 'U';
            case 'ServerStreaming': return 'SS';
            case 'ClientStreaming': return 'CS';
            case 'Duplex': return 'DX';
            // AsyncAPI operations carry a direction (`send` from the
            // application toward the broker, `receive` from the broker
            // toward the application). Arrows make the polarity readable
            // at a glance — leftward for "broker → us", rightward for
            // "us → broker".
            case 'asyncapi-send': return '→'; // →
            case 'asyncapi-receive': return '←'; // ←
            default: return type;
        }
    }

    /**
     * Returns the badge text for a method. REST methods (which carry an
     * httpMethod annotation) show the HTTP verb instead of "U" so the user
     * can scan a list of REST endpoints and tell GET from POST at a glance.
     */
    function methodBadgeText(method) {
        if (method && method.httpMethod) return method.httpMethod;
        return shortType(method && method.methodType);
    }

    /**
     * #47 — the text that identifies a method in a sidebar row, honouring
     * the sticky label mode. In 'route' mode an endpoint that has an HTTP
     * path shows the path; everything else keeps its method name, because
     * a name is all a plain gRPC / MQTT / WebSocket method has.
     *
     * The verb is deliberately NOT prefixed here. The badge at the end of
     * the row already carries it (see methodBadgeText), and rendering
     * "GET" at both ends of one row buys the reader nothing.
     *
     * `fallbackName` covers the favorites list, where a row can outlive
     * the service it points at and no method object is available.
     */
    function methodRowLabel(method, fallbackName) {
        var name = (method && method.name) || fallbackName || '';
        if (methodLabelMode !== 'route') return name;
        return (method && method.httpPath) || name;
    }

    /**
     * #47 — companion tooltip. Route mode takes the method name off the
     * row, so the tooltip has to carry it; otherwise there is no way back
     * to the name short of flipping the mode. Name mode keeps the tooltip
     * exactly as it was before #47.
     */
    function methodRowTitle(method, fallbackName) {
        var name = (method && method.name) || fallbackName || '';
        var summary = (method && (method.summary || method.description)) || '';
        if (methodLabelMode !== 'route' || !(method && method.httpPath)) {
            return summary || name;
        }
        return summary ? name + '\n' + summary : name;
    }

    /**
     * Returns a "data-type" value for the method badge. REST verbs get their
     * own bucket so the CSS can color them per-verb.
     */
    function methodBadgeType(method) {
        if (method && method.httpMethod) return 'HTTP_' + method.httpMethod;
        return method && method.methodType;
    }

    /**
     * #122 — direction axis: maps a method (or step descriptor) to one
     * of warm / cool / duplex / neutral. CSS picks up the value via
     * data-direction on the badge / row / step affordance and resolves
     * it to the corresponding --bowire-direction-* variable.
     *
     * Mapping intent (see issue body):
     *   warm    = client → server (mutation, send, publish, request kick-off)
     *   cool    = server → client (read, response, server-stream, subscribe-incoming)
     *   duplex  = bidirectional (duplex stream, websocket, hub method)
     *   neutral = metadata-only / unclassified / fallback
     */
    function methodDirection(method) {
        if (!method) return 'neutral';
        // REST verbs first — most explicit signal.
        var verb = (method.httpMethod || '').toUpperCase();
        if (verb === 'GET' || verb === 'HEAD' || verb === 'OPTIONS') return 'cool';
        if (verb === 'POST' || verb === 'PUT' || verb === 'PATCH' || verb === 'DELETE') return 'warm';

        // gRPC / streaming method types.
        switch (method.methodType) {
            case 'Unary':           return 'warm';      // client initiates
            case 'ServerStreaming': return 'cool';      // server emits
            case 'ClientStreaming': return 'warm';      // client emits
            case 'Duplex':          return 'duplex';
            case 'asyncapi-send':   return 'warm';
            case 'asyncapi-receive':return 'cool';
        }

        // Pub/Sub-shaped sources (MQTT publish vs subscribe, NATS pub vs sub).
        var op = (method.operation || method.kind || '').toLowerCase();
        if (op === 'publish' || op === 'send' || op === 'pub') return 'warm';
        if (op === 'subscribe' || op === 'receive' || op === 'sub') return 'cool';

        // GraphQL operation kinds.
        if (op === 'query') return 'cool';
        if (op === 'mutation') return 'warm';
        if (op === 'subscription') return 'cool';

        return 'neutral';
    }

    function methodBadgeLabel(type) {
        switch (type) {
            case 'Unary': return 'Unary';  // i18n-exempt: protocol vocabulary: the word names something outside Bowire's own text
            case 'ServerStreaming': return 'Server Stream';  // i18n-exempt: protocol vocabulary: the word names something outside Bowire's own text
            case 'ClientStreaming': return 'Client Stream';  // i18n-exempt: protocol vocabulary: the word names something outside Bowire's own text
            case 'Duplex': return 'Duplex';  // i18n-exempt: protocol vocabulary: the word names something outside Bowire's own text
            case 'asyncapi-send': return 'AsyncAPI Send';  // i18n-exempt: protocol vocabulary: the word names something outside Bowire's own text
            case 'asyncapi-receive': return 'AsyncAPI Receive';  // i18n-exempt: protocol vocabulary: the word names something outside Bowire's own text
            default: return type;
        }
    }

    /**
     * Normalise an error response body into the {title, detail, links,
     * extensions} shape every error renderer in the workbench wants
     * (#88). Accepts:
     *
     *   - RFC 7807 problem+json: { type, title, status, detail, instance, ... }
     *   - Plain string:          surfaced as the title
     *   - null/undefined:        a generic fallback
     *
     * Returns null when there's nothing error-shaped in the input.
     * Callers should use the result like:
     *
     *   var problem = normalizeProblem(body);
     *   if (problem) renderProblem(problem, container);
     */
    function normalizeProblem(body) {
        if (body === null || body === undefined) return null;
        if (typeof body === 'string') {
            return { title: body, detail: null, links: [], extensions: {} };
        }
        if (typeof body !== 'object') return null;

        if (typeof body.title !== 'string' || !body.title) return null;

        var extensions = {};
        for (var k in body) {
            if (!Object.prototype.hasOwnProperty.call(body, k)) continue;
            if (k === 'type' || k === 'title' || k === 'status' ||
                k === 'detail' || k === 'instance' || k === 'links') continue;
            extensions[k] = body[k];
        }
        return {
            type: body.type || null,
            title: body.title,
            detail: body.detail || null,
            status: body.status || null,
            instance: body.instance || null,
            links: Array.isArray(body.links) ? body.links : [],
            extensions: extensions,
        };
    }

    /**
     * One-line helper for toast / button-text / inline-text error
     * contexts (#91). Returns just the title of a problem+json body
     * (or a generic fallback) — no DOM, no card. Use for cases where a
     * single string is all that fits; use renderProblem when you have
     * room for the full structured card. Defensive: never throws.
     */
    function problemTitle(body, fallback) {
        if (typeof body === 'string' && body) return body;
        var p = normalizeProblem(body);
        if (p && p.title) return p.title;
        return fallback || 'Request failed';
    }

    /**
     * #243 — Rich error-detail formatter for console entries on failed
     * invocations. The plain {@link problemTitle} returns a single
     * line (usually just "Error" or the problem+json title), which is
     * useless when the actual signal — status code, response body,
     * exception message — lives further down in the result object.
     * Build a multi-line block that surfaces every available signal,
     * truncated to 4 KB so a giant response doesn't drown the console.
     *
     * Lines emitted (skipped when the field is empty):
     *   <title or fallback>
     *   Status: <httpStatus>  <statusReason>
     *   Detail: <problem+json detail>
     *   Body: <response body, truncated>
     *   Exception: <errorType>: <errorMessage>
     *   Stack: <first relevant frame>
     *
     * Each signal is keyed off the BowireInvokeResult shape returned
     * from a failed invoke call (bowireCallProblem). Defensive: a result that's just a plain string
     * falls through to a single-line block carrying the string.
     */
    function richErrorDetail(result, fallback) {
        // i18n-exempt (whole function): what it composes is the server's own
        // problem+json — its title and detail, under that document's field names
        // (status, detail, type, instance). None of it is Bowire's text. The one
        // sentence that is Bowire's, the fallback title, arrives already resolved
        // from the caller (#739).
        var lines = [];
        if (typeof result === 'string' && result) {
            return result;
        }
        var title = problemTitle(result, fallback);
        if (title) lines.push(title);
        if (result && typeof result === 'object') {
            // A problem object carries a bare
            // `status` field carrying the HTTP code (see
            // BowireEndpointHelpers.Problem). Try that first, then fall
            // back to the *_code/*Status aliases for test doubles /
            // future endpoints.
            // problem+json's `status` is always present (server helper
            // requires it). Accept number OR numeric-string ("502")
            // since JSON.parse can deserialize either depending on
            // upstream serializer config. Fall through to the *_code
            // aliases for non-problem+json producers.
            var rawStatus = result.status;
            var statusCode = 0;
            if (typeof rawStatus === 'number' && rawStatus > 0) {
                statusCode = rawStatus;
            } else if (typeof rawStatus === 'string' && /^\d+$/.test(rawStatus)) {
                statusCode = parseInt(rawStatus, 10);
            } else {
                statusCode = result.status_code || result.statusCode
                    || result.httpStatus || result.http_status || 0;
            }
            var statusReason = result.status_reason || result.statusReason || '';
            if (statusCode) {
                lines.push('Status: ' + statusCode + (statusReason ? ' ' + statusReason : ''));
            }
            if (result.detail && result.detail !== result.title) {
                lines.push('Detail: ' + String(result.detail));
            }
            // problem+json carries a `type` URI and `instance` —
            // surface both inline so the operator can copy/click
            // without expanding the entry to inspect the raw body.
            if (result.type && result.type !== 'about:blank' && result.type !== result.title) {
                lines.push('Type: ' + String(result.type));
            }
            if (result.reason) {
                lines.push('Reason: ' + String(result.reason));
            }
            if (result.instance) {
                lines.push('At: ' + String(result.instance));
            }
            // Some endpoints return the response body even on failure
            // (4xx with a problem+json body, 5xx with a stack trace).
            // Show it so the operator can see the server's verbatim
            // message instead of guessing.
            if (result.response !== undefined && result.response !== null) {
                var bodyText = typeof result.response === 'string'
                    ? result.response
                    : JSON.stringify(result.response);
                if (bodyText && bodyText !== '{}') {
                    if (bodyText.length > 4096) {
                        bodyText = bodyText.substring(0, 4096) + '… (' + (bodyText.length - 4096) + ' more bytes truncated)';
                    }
                    lines.push('Body: ' + bodyText);
                }
            }
            var errType = result.errorType || result.error_type || result.exceptionType || result.exception_type;
            var errMsg = result.errorMessage || result.error_message || result.exception || result.error;
            if (errType || errMsg) {
                lines.push('Exception: ' + (errType ? errType + ': ' : '') + (errMsg || '(no message)'));
            }
            var stack = result.stackTrace || result.stack_trace;
            if (stack && typeof stack === 'string') {
                // Filter MS framework frames (high signal-to-noise:
                // Bowire / plugin frames first; framework internals
                // are noise unless we're debugging the framework
                // itself).
                var frames = stack.split('\n')
                    .map(function (s) { return s.trim(); })
                    .filter(function (s) {
                        if (!s) return false;
                        if (s.indexOf('at System.') === 0) return false;
                        if (s.indexOf('at Microsoft.') === 0) return false;
                        if (s.indexOf('at Internal.') === 0) return false;
                        return true;
                    });
                if (frames.length > 0) {
                    lines.push('Stack: ' + frames.slice(0, 3).join(' / '));
                }
            }
        }
        return lines.length > 0 ? lines.join('\n') : (fallback || 'Request failed');
    }

    /**
     * Render an empty-state card (#121). Reusable across every pane
     * that can be empty so the operator gets a consistent "what's
     * possible from here" shape instead of a literal "No X" string.
     *
     * opts:
     *   icon      — optional svg-icon id (Bowire icon catalog) for
     *               the large centred glyph above the headline.
     *               Falls back to a neutral dot.
     *   headline  — short string naming the gap ("No recordings yet").
     *   body      — optional longer text explaining the pane's purpose.
     *   actions   — array of { label, onClick, primary? } objects;
     *               renders as one button per entry. Pass [] for no
     *               buttons (rare — most empty states have at least
     *               one obvious next step).
     *   hintKey   — optional key for a permanently dismissible
     *               first-time hint. When set + not yet dismissed,
     *               the body text shows with a small "Got it" dismiss
     *               link below. Routed through the central hint-dismiss
     *               store (#169) so Settings → "Hints and warnings"
     *               can restore it.
     *   hintLabel — human-readable description for the Settings row.
     *               Defaults to opts.headline, then opts.hintKey.
     *
     * Returns a DOM node the caller appendChilds into the pane.
     * No state ownership — caller decides when the card mounts.
     */
    // ---- #115 Drawer-Primitive ----
    //
    // Shared widget for every right-side workbench drawer (Assistant,
    // Help, Tests, Activity, future Inspector, …). renderUnifiedRightDrawer
    // (render-env-auth.js) delegates here for the single-tab path; new
    // drawer surfaces are one renderDrawer({...}) call instead of a
    // copy-paste-and-rename of the chrome.
    //
    // Options:
    //   id          — root element id (required for morphdom keying)
    //   className   — optional extra CSS classes on the root
    //   title       — header label, plain string
    //   titleAccessory — optional DOM node placed right of the title
    //                    (e.g. AI's live status dot)
    //   closeTitle  — tooltip for the close button (defaults to 'Close')
    //   closeAriaLabel — aria-label for the close button
    //   ariaLabel   — aria-label for the drawer root
    //   onClose     — function called when the close button is clicked
    //   content     — DOM node OR a function returning one. Functions
    //                 let the caller defer content building until the
    //                 drawer is actually being rendered (the Assistant
    //                 panel is non-trivial to assemble).
    function renderDrawer(opts) {
        opts = opts || {};
        var drawer = el('div', {
            id: opts.id,
            className: 'bowire-drawer' + (opts.className ? ' ' + opts.className : ''),
            role: 'complementary',
            'aria-label': opts.ariaLabel || opts.title || 'Drawer'
        });

        var titleRow = el('div', { className: 'bowire-drawer-title-row' },
            el('span', { className: 'bowire-drawer-title', textContent: opts.title || '' }),
            opts.titleAccessory || null
        );

        var header = el('div', { className: 'bowire-drawer-header' },
            titleRow,
            el('button', {
                className: 'bowire-drawer-close',
                title: opts.closeTitle || 'Close',
                'aria-label': opts.closeAriaLabel || ('Close ' + (opts.title || 'drawer')),
                innerHTML: svgIcon('close'),
                onClick: function () {
                    if (typeof opts.onClose === 'function') opts.onClose();
                }
            })
        );
        drawer.appendChild(header);

        var contentWrap = el('div', { className: 'bowire-drawer-content' });
        var content;
        try {
            content = (typeof opts.content === 'function') ? opts.content() : opts.content;
        } catch (e) {
            console.warn('[drawer] content render failed', e);
            content = el('p', {
                className: 'bowire-drawer-empty',
                textContent: t('drawer.renderFailed')
            });
        }
        if (content) contentWrap.appendChild(content);
        drawer.appendChild(contentWrap);

        return drawer;
    }

    // Generic alert bar — info / warning / error severity, optional
    // dismiss X, optional inline action button. Mounts as a full-width
    // strip; callers append it to the top of a pane / drawer body so it
    // sits like a status banner under the local header.
    //
    // opts:
    //   severity   — 'info' | 'warning' | 'error' (default 'info')
    //   text       — the message text
    //   actionLabel — optional button label (e.g. 'Enable in Settings')
    //   onAction   — onClick for the action button
    //   dismissKey — session-only dismiss; bar reappears next reload.
    //   permanentDismissKey — permanent dismiss; bar stays gone until
    //                the operator re-enables it from Settings →
    //                General → "Hints and warnings". When set the
    //                close affordance becomes a split control: X
    //                dismisses for the session, the chevron next to it
    //                offers "Don't show again".
    //   dismissLabel — human-readable description for the Settings
    //                row. Defaults to the key itself, which is ugly —
    //                callers should always provide this.
    function renderAlertBar(opts) {
        opts = opts || {};
        // Either dismiss key can suppress the bar at render-time. The
        // permanent key wins if both are set (legacy callers that pass
        // dismissKey only continue to behave as before via the same
        // store; the helper just reads + writes via isHintDismissed /
        // dismissHint instead of poking sessionStorage directly).
        var primaryKey = opts.permanentDismissKey || opts.dismissKey;
        if (primaryKey && typeof isHintDismissed === 'function'
            && isHintDismissed(primaryKey)) return null;
        var severity = (opts.severity === 'warning' || opts.severity === 'error') ? opts.severity : 'info';
        var bar = el('div', {
            className: 'bowire-alert-bar bowire-alert-bar-' + severity,
            role: severity === 'error' ? 'alert' : 'status'
        });
        bar.appendChild(el('span', { className: 'bowire-alert-bar-dot' }));
        bar.appendChild(el('span', {
            className: 'bowire-alert-bar-text',
            textContent: opts.text || ''
        }));
        if (opts.actionLabel && typeof opts.onAction === 'function') {
            bar.appendChild(el('button', {
                type: 'button',
                className: 'bowire-alert-bar-action',
                textContent: opts.actionLabel,
                onClick: opts.onAction
            }));
        }
        // Inline toggle support — same chrome as the Settings toggle
        // switch. Use when the alert's primary call-to-action is to
        // flip a single boolean (e.g. "AI is observe-only" → flip the
        // master Allow toggle without navigating to Settings).
        if (opts.inlineToggle && typeof opts.inlineToggle.onChange === 'function') {
            var iv = !!opts.inlineToggle.value;
            // Heuristic: an inline toggle on an alert bar usually
            // mirrors the condition the bar is warning about (e.g.
            // "AI is observe-only" with a toggle to allow invocation).
            // Flipping the toggle to its "resolve" state should fade
            // the bar out so the operator visibly perceives the
            // resolution instead of a snap-disappear. Set
            // dismissOnToggleTo=true to enable this; default off
            // means the bar stays put after the flip.
            var dismissOn = opts.inlineToggle.dismissOnToggleTo;
            var toggle = el('button', {
                type: 'button',
                className: 'bowire-settings-toggle bowire-alert-bar-toggle' + (iv ? ' on' : ''),
                'aria-pressed': iv ? 'true' : 'false',
                title: opts.inlineToggle.title || (iv ? t('common.toggleOn') : t('common.toggleOff')),
                onClick: function () {
                    iv = !iv;
                    toggle.classList.toggle('on', iv);
                    toggle.setAttribute('aria-pressed', iv ? 'true' : 'false');
                    var dot = toggle.querySelector('.bowire-settings-toggle-dot');
                    if (dot) dot.style.transform = iv ? 'translateX(16px)' : 'translateX(0)';
                    opts.inlineToggle.onChange(iv);
                    if (dismissOn !== undefined && iv === !!dismissOn) {
                        // The bar text described the OLD state ("X is
                        // in mode Y"). Swap to the resolved-state
                        // wording so the operator can read what just
                        // happened during the fade. Brief delay before
                        // the fade starts so the new text registers
                        // before the banner disappears.
                        var textEl = bar.querySelector('.bowire-alert-bar-text');
                        if (textEl && opts.inlineToggle.dismissText) {
                            textEl.textContent = opts.inlineToggle.dismissText;
                        }
                        setTimeout(function () { _fadeOutAlertBar(bar); }, 520);
                    }
                }
            },
                el('span', {
                    className: 'bowire-settings-toggle-dot',
                    style: iv ? 'transform:translateX(16px)' : ''
                })
            );
            bar.appendChild(toggle);
        }
        // Close affordance. Three shapes:
        //  - dismissKey only → single X (session-only).
        //  - permanentDismissKey only → split control: X dismisses for
        //    the session, chevron opens a tiny menu with "Don't show
        //    again" which dismisses permanently and stamps the entry in
        //    the dismissed-hints store so Settings can restore it.
        //  - both set → permanent wins as the bar's identity. Both
        //    actions write under the SAME primaryKey (the permanent
        //    one), just with different scope, so the next render-time
        //    isHintDismissed(primaryKey) check actually sees the
        //    session dismiss too. Without this the X writes one key
        //    while the render-check reads another and the bar stays
        //    mounted across renders.
        if (opts.dismissKey || opts.permanentDismissKey) {
            var sessionKey = primaryKey;
            var permKey = opts.permanentDismissKey;
            var closeWrap = el('div', { className: 'bowire-alert-bar-close-wrap' });
            closeWrap.appendChild(el('button', {
                type: 'button',
                className: 'bowire-alert-bar-close',
                title: t('hint.hideSession'),
                'aria-label': t('hint.hideSession'),
                innerHTML: svgIcon('close'),
                onClick: function (e) {
                    // Stop the click from bubbling to any ancestor
                    // handler that would re-render the panel — a
                    // render() between the click and the CSS fade
                    // would tear the bar out via morphdom diff
                    // before the dismissing class transitions, and
                    // the dismiss would look like a snap.
                    if (e && typeof e.stopPropagation === 'function') e.stopPropagation();
                    if (typeof dismissHint === 'function') {
                        dismissHint(sessionKey, 'session', opts.dismissLabel);
                    } else {
                        try { sessionStorage.setItem(sessionKey, '1'); } catch { /* ignore */ }
                    }
                    _fadeOutAlertBar(bar);
                }
            }));
            if (permKey) {
                var menuOpen = false;
                var menu = el('div', {
                    className: 'bowire-alert-bar-close-menu',
                    role: 'menu',
                    style: 'display:none'
                });
                menu.appendChild(el('button', {
                    type: 'button',
                    role: 'menuitem',
                    className: 'bowire-alert-bar-close-menu-item',
                    textContent: t('hint.dontShowAgain'),
                    onClick: function (e) {
                        if (e && typeof e.stopPropagation === 'function') e.stopPropagation();
                        if (typeof dismissHint === 'function') {
                            dismissHint(permKey, 'permanent', opts.dismissLabel);
                        } else {
                            try { localStorage.setItem(permKey, '1'); } catch { /* ignore */ }
                        }
                        _fadeOutAlertBar(bar);
                    }
                }));
                var chevron = el('button', {
                    type: 'button',
                    className: 'bowire-alert-bar-close-chevron',
                    title: t('hint.moreOptions'),
                    'aria-label': t('hint.moreOptions'),
                    'aria-haspopup': 'menu',
                    'aria-expanded': 'false',
                    innerHTML: svgIcon('chevronDown'),
                    onClick: function (e) {
                        if (e && typeof e.stopPropagation === 'function') e.stopPropagation();
                        menuOpen = !menuOpen;
                        menu.style.display = menuOpen ? '' : 'none';
                        chevron.setAttribute('aria-expanded', menuOpen ? 'true' : 'false');
                    }
                });
                closeWrap.appendChild(chevron);
                closeWrap.appendChild(menu);
            }
            bar.appendChild(closeWrap);
        }
        return bar;
    }

    // Smooth-fade helper for renderAlertBar. CSS handles the actual
    // opacity + max-height animation; this just sets the dismissing
    // class and removes the node when the transition ends, falling
    // back to a timeout so a missing transitionend (e.g. reduced-
    // motion users) doesn't leave the node stuck in the DOM.
    // #166 — single-source-of-truth list of keyboard shortcuts in the
    // workbench. Adding a new binding means adding it here AND to the
    // handler in init.js — the sheet is the public face, the handler
    // is the wiring. Grouped categories so the sheet reads as
    // "here's what you can do" instead of an alphabetised dump.
    // The table holds catalogue keys, not sentences: it is built once at load,
    // and the sheet resolves each key when it paints, so a language switch
    // reaches it.
    var BOWIRE_KEYBINDINGS = [
        { group: 'shortcuts.group.execution', binds: [
            { keys: ['Ctrl/Cmd', 'Enter'], action: 'shortcuts.action.execute' },
            { keys: ['Ctrl/Cmd', 'S'], action: 'shortcuts.action.save' },
            { keys: ['R'], action: 'shortcuts.action.repeat' },
        ]},
        { group: 'shortcuts.group.history', binds: [
            { keys: ['Ctrl/Cmd', 'Z'], action: 'shortcuts.action.undo' },
            { keys: ['Ctrl/Cmd', 'Shift', 'Z'], action: 'shortcuts.action.redo' },  // i18n-exempt: key names on the keyboard
        ]},
        { group: 'shortcuts.group.navigation', binds: [
            { keys: ['Ctrl/Cmd', 'K'], action: 'shortcuts.action.palette' },
            { keys: ['Ctrl/Cmd', 'T'], action: 'shortcuts.action.newTab' },
            { keys: ['Ctrl/Cmd', 'L'], action: 'shortcuts.action.requestBar' },
            { keys: ['Ctrl/Cmd', 'W'], action: 'shortcuts.action.closeTab' },
            { keys: ['Ctrl/Cmd', '1-9'], action: 'shortcuts.action.switchTab' },
            { keys: ['Ctrl', 'Tab'], action: 'shortcuts.action.nextTab' },
            { keys: ['Ctrl', 'Shift', 'Tab'], action: 'shortcuts.action.previousTab' },  // i18n-exempt: key names on the keyboard
        ]},
        { group: 'shortcuts.group.workspace', binds: [
            { keys: ['Ctrl/Cmd', 'Shift', 'U'], action: 'shortcuts.action.addSource' },  // i18n-exempt: key names on the keyboard
        ]},
        { group: 'shortcuts.group.layout', binds: [
            { keys: ['Ctrl/Cmd', 'B'], action: 'shortcuts.action.sidebar' },
            { keys: ['F1'], action: 'shortcuts.action.help' },
            { keys: ['Ctrl/Cmd', 'Shift', 'A'], action: 'shortcuts.action.assistant' },  // i18n-exempt: key names on the keyboard
            { keys: ['Ctrl/Cmd', 'Alt', '\\'], action: 'shortcuts.action.splitDirection' },  // i18n-exempt: key names on the keyboard
            { keys: ['Ctrl/Cmd', '\\'], action: 'shortcuts.action.splitRight' },
            { keys: ['Ctrl/Cmd', 'Shift', 'F'], action: 'shortcuts.action.focusMode' },  // i18n-exempt: key names on the keyboard
        ]},
        { group: 'shortcuts.group.system', binds: [
            { keys: ['Ctrl/Cmd', '/'], action: 'shortcuts.action.sheet' },
            { keys: ['Esc'], action: 'shortcuts.action.escape' },
        ]},
    ];

    function renderShortcutSheet() {
        if (typeof shortcutSheetOpen === 'undefined' || !shortcutSheetOpen) return null;
        var modal = el('div', {
            className: 'bowire-shortcut-modal',
            role: 'dialog',
            'aria-modal': 'true',
            'aria-label': t('shortcuts.aria')
        });
        var header = el('div', { className: 'bowire-shortcut-header' });
        header.appendChild(el('span', {
            className: 'bowire-shortcut-title',
            textContent: t('shortcuts.heading')
        }));
        header.appendChild(el('button', {
            type: 'button',
            className: 'bowire-drawer-close bowire-shortcut-close',
            title: t('shortcuts.close'),
            'aria-label': t('common.close'),
            innerHTML: svgIcon('close'),
            onClick: function () {
                shortcutSheetOpen = false;
                render();
            }
        }));
        modal.appendChild(header);

        var body = el('div', { className: 'bowire-shortcut-body' });
        BOWIRE_KEYBINDINGS.forEach(function (g) {
            var section = el('div', { className: 'bowire-shortcut-section' });
            section.appendChild(el('div', {
                className: 'bowire-shortcut-section-title',
                textContent: t(g.group)
            }));
            var rows = el('div', { className: 'bowire-shortcut-rows' });
            g.binds.forEach(function (b) {
                var row = el('div', { className: 'bowire-shortcut-row' });
                var chord = el('span', { className: 'bowire-shortcut-chord' });
                b.keys.forEach(function (k, i) {
                    if (i > 0) chord.appendChild(el('span', {
                        className: 'bowire-shortcut-chord-plus', textContent: '+'
                    }));
                    chord.appendChild(el('kbd', {
                        className: 'bowire-shortcut-key', textContent: k
                    }));
                });
                row.appendChild(chord);
                row.appendChild(el('span', {
                    className: 'bowire-shortcut-action', textContent: t(b.action)
                }));
                rows.appendChild(row);
            });
            section.appendChild(rows);
            body.appendChild(section);
        });
        modal.appendChild(body);

        var backdrop = el('div', {
            className: 'bowire-shortcut-backdrop',
            onClick: function (e) {
                if (e.target === e.currentTarget) {
                    shortcutSheetOpen = false;
                    render();
                }
            }
        });
        backdrop.appendChild(modal);
        return backdrop;
    }

    function _fadeOutAlertBar(bar) {
        if (!bar || bar.classList.contains('bowire-alert-bar-dismissing')) return;
        bar.classList.add('bowire-alert-bar-dismissing');
        var done = false;
        function finish() {
            if (done) return;
            done = true;
            if (bar.parentNode) bar.parentNode.removeChild(bar);
            // After the fade completes, re-render so badges and
            // counters that reflect dismissable state (topbar AI
            // hint badge, &c) pick up the new count. Done AFTER
            // the fade so the dismissing-class transition runs to
            // completion before morphdom touches the subtree.
            if (typeof render === 'function') {
                try { render(); } catch { /* ignore */ }
            }
        }
        bar.addEventListener('transitionend', finish);
        // Fallback timeout slightly longer than the CSS transition
        // (520 ms) so a missing transitionend (reduced-motion, page
        // backgrounded mid-fade, &c) still cleans up the node.
        setTimeout(finish, 900);
    }

    function renderEmptyCard(opts) {
        opts = opts || {};
        var card = el('div', { className: 'bowire-empty-card' });

        // Large centred icon. Neutral by default; callers can pass an
        // icon id that matches the pane's identity (recording, mock,
        // collection, etc.) for stronger semantic anchoring.
        var iconEl = el('div', { className: 'bowire-empty-card-icon' });
        if (opts.icon && typeof svgIcon === 'function') {
            iconEl.innerHTML = svgIcon(opts.icon);
        } else {
            iconEl.textContent = '•';
        }
        card.appendChild(iconEl);

        if (opts.headline) {
            card.appendChild(el('h3', {
                className: 'bowire-empty-card-headline',
                textContent: opts.headline,
            }));
        }

        // Hint visibility — show by default; suppress when the user
        // has previously dismissed it. Routed through the central
        // hint-dismiss store so Settings can restore it (#169).
        var hintDismissed = false;
        if (opts.hintKey) {
            if (typeof isHintDismissed === 'function') {
                hintDismissed = isHintDismissed(opts.hintKey);
            } else {
                try { hintDismissed = localStorage.getItem(opts.hintKey) === '1'; } catch { /* ignore */ }
            }
        }
        if (opts.body && !hintDismissed) {
            var bodyEl = el('p', { className: 'bowire-empty-card-body', textContent: opts.body });
            card.appendChild(bodyEl);
            if (opts.hintKey) {
                var hintLabel = opts.hintLabel || opts.headline || opts.hintKey;
                var dismiss = el('button', {
                    type: 'button',
                    className: 'bowire-empty-card-dismiss',
                    textContent: t('hint.gotIt'),
                    onClick: function () {
                        if (typeof dismissHint === 'function') {
                            dismissHint(opts.hintKey, 'permanent', hintLabel);
                        } else {
                            try { localStorage.setItem(opts.hintKey, '1'); } catch { /* ignore */ }
                        }
                        bodyEl.remove();
                        dismiss.remove();
                    }
                });
                card.appendChild(dismiss);
            }
        }

        var actions = Array.isArray(opts.actions) ? opts.actions : [];
        if (actions.length > 0) {
            var actionsRow = el('div', { className: 'bowire-empty-card-actions' });
            actions.forEach(function (a) {
                if (!a) return;
                // #281 — actions can carry an optional stable id so
                // the guided tour can target the button without
                // resorting to brittle nth-child selectors.
                // Disabled actions mirror the rail-strip disabled
                // pattern from commit 327fbe8: greyed + cursor:not-
                // allowed + tooltip surfaces the reason. onClick is
                // suppressed so keyboard / pointer / programmatic
                // activation all no-op consistently.
                var btnProps = {
                    type: 'button',
                    className: 'bowire-empty-card-action'
                        + (a.primary ? ' bowire-empty-card-action-primary' : '')
                        + (a.disabled ? ' bowire-empty-card-action-disabled' : ''),
                    onClick: a.disabled ? null : a.onClick,
                    textContent: a.label,
                };
                if (a.id) btnProps.id = a.id;
                if (a.disabled) {
                    btnProps.disabled = 'disabled';
                    btnProps['aria-disabled'] = 'true';
                }
                if (a.title) btnProps.title = a.title;
                actionsRow.appendChild(el('button', btnProps));
            });
            card.appendChild(actionsRow);
        }

        return card;
    }

    // Shared workspace-prerequisite empty state. Every workspace-dependent
    // rail (Recordings / Mocks / Collections / Flows / Benchmarks /
    // Compose) renders THIS when the operator clicks the rail without an
    // active workspace, instead of being silently redirected to Home.
    // Operator feedback: the previous toast-and-redirect bounced the
    // operator out of the rail they just chose. Pattern B keeps them in
    // the rail and lets the rail's own pane explain the prereq + offer
    // the create-CTA.
    //
    // Each rail passes its own icon + label + a one-sentence body
    // describing what the rail does so the prereq card still reads
    // rail-specific (not a generic blank "create workspace" screen the
    // operator can't tell apart from one rail to the next).
    //
    // Signature:
    //   renderWorkspacePrereqEmpty({
    //     icon:     svg-icon id (recording / mock / folder / flow /
    //               chart / compose) — matches the rail strip glyph.
    //     railLabel: 'Recordings' / 'Mocks' / etc — same string the
    //                rail strip uses. Goes into the headline.
    //     railBody: one-sentence rail summary. e.g. "Recordings capture
    //               sequences of live calls you can replay or convert
    //               to mocks." Why-a-workspace text is appended by this
    //               helper so callers stay terse.
    //   })
    //
    // Wraps in a `bowire-main-pad` so the card centres via the
    // `:has(> .bowire-empty-card:only-child)` rule, same shape as every
    // other rail's empty state. Returns the wrapper element; callers
    // appendChild into the rail's main shell.
    function renderWorkspacePrereqEmpty(opts) {
        opts = opts || {};
        var pad = el('div', { className: 'bowire-main-pad' });
        var bodyPrefix = opts.railBody ? (opts.railBody + ' ') : '';
var railName = opts.railLabel || t('prereq.thisRail');
        pad.appendChild(renderEmptyCard({
            icon: opts.icon || 'workspace',
            headline: t('prereq.headline', { rail: railName }),
            body: bodyPrefix + t('prereq.body', { rail: railName }),
            actions: [
                {
                    id: 'bowire-prereq-create-ws-btn',
                    label: t('common.createWorkspace'),
                    primary: true,
                    onClick: function () {
                        if (typeof openCreateWorkspaceDialog === 'function') {
                            openCreateWorkspaceDialog(function (ws) {
                                if (ws && typeof activeWorkspaceId !== 'undefined') {
                                    activeWorkspaceId = ws.id;
                                }
                                if (typeof render === 'function') render();
                                if (typeof window !== 'undefined'
                                    && typeof window.bowireFireTourEvent === 'function') {
                                    window.bowireFireTourEvent('workspace-created');
                                }
                            });
                        }
                    }
                },
                {
                    id: 'bowire-prereq-tour-btn',
                    label: t('common.takeTour'),
                    onClick: function () {
                        if (typeof window !== 'undefined'
                            && typeof window.bowireStartCreateWorkspaceTour === 'function') {
                            window.bowireStartCreateWorkspaceTour({ force: true });
                        }
                    }
                },
                {
                    label: t('common.manageWorkspaces'),
                    onClick: function () {
                        railMode = 'workspaces';
                        try { localStorage.setItem('bowire_rail_mode', 'workspaces'); } catch { /* ignore */ }
                        if (typeof workspaceTreeSelection !== 'undefined') {
                            workspaceTreeSelection = { kind: 'workspaces-overview' };
                        }
                        if (typeof render === 'function') render();
                    }
                }
            ]
        }));
        return pad;
    }

    /**
     * Render a tree (#192) — MudBlazor TreeView / NavMenu shape. Used
     * for the Workspaces rail (and later Settings) so navigation reads
     * as "workspace → sources → URL" instead of "rail → flat list →
     * detail pane".
     *
     * Node shape:
     *   {
     *     id:        stable string (used as expansion key)
     *     icon:      optional svg-icon id from the catalog
     *     label:     row text
     *     badge:     optional small right-aligned count/label
     *     accent:    optional CSS color for the leading dot (workspace
     *                color, env tint, …). Mutually exclusive with icon.
     *     active:    bold + accent-tinted (workspace is currently active)
     *     selected:  highlighted (the currently focused node)
     *     expandable: boolean — chevron renders only if true
     *     expanded:  boolean — initial open state. Caller owns persistence.
     *     onClick:   primary action. Tree itself never re-renders; the
     *                caller decides what selection means.
     *     onToggle:  fires when the chevron is clicked. Use this to
     *                flip expanded state in the caller's store and call
     *                render(). If absent, onClick is also used to toggle.
     *     onAdd:     optional — renders a hover-visible '+' on the row.
     *     onContext: optional — right-click handler (rename / delete / …).
     *     children:  array of nested nodes
     *   }
     *
     * opts:
     *   ariaLabel: accessibility label for the tree role
     *
     * Returns a DOM node the caller appendChilds into the sidebar.
     */
    // Shared header row for the mode-sidebars (Mocks, Benchmarks,
    // Flows, etc.). One title on the left + N action buttons on the
    // right. Every action renders with the .bowire-env-add-btn shape
    // so the rail-mode sidebars all carry an identical control strip
    // instead of each surface hand-rolling its own header.
    //
    // opts.title: string shown left
    // opts.actions: [{ title, ariaLabel, icon, label, onClick }, …]
    //   icon → svg glyph, label → text (use either, not both). Null
    //   entries are skipped so callers can express conditional actions
    //   inline (`condition ? {…} : null`).
    // Unified sidebar toolbar — same shape across every rail's
    // sidebar so operators don't have to relearn the affordances per
    // mode. Two states:
    //   - default: title + primary action (accent button) +
    //     secondary icon actions + optional overflow ⋮ menu
    //   - selection: count + bulk-action icons + clear (×)
    // Selection-mode is offered when opts.selection is set with a
    // non-zero count; the caller still owns the selection store.
    //
    // opts.title          : section heading (string)
    // opts.primary        : { icon, label, title, onClick } — accent button
    // opts.actions        : [{ icon, title, onClick, danger?, disabled? }, ...]
    // opts.overflow       : [{ label, icon?, onClick, danger?, separator? }, ...]
    // opts.selection      : { count, actions:[{...}], onClear }
    function renderSidebarToolbar(opts) {
        opts = opts || {};
        var sel = opts.selection;
        if (sel && sel.count > 0) {
            var selRow = el('div', { className: 'bowire-sidebar-toolbar is-selection' });
            selRow.appendChild(el('span', {
                className: 'bowire-sidebar-toolbar-count',
                textContent: sel.count + ' selected'
            }));
            selRow.appendChild(el('span', { className: 'bowire-sidebar-toolbar-spacer' }));
            (sel.actions || []).forEach(function (a) {
                if (!a) return;
                selRow.appendChild(_renderToolbarIconBtn(a));
            });
            selRow.appendChild(_renderToolbarIconBtn({
                icon: 'close',
                title: t('selection.clear'),
                onClick: sel.onClear || function () {}
            }));
            return selRow;
        }

        var row = el('div', { className: 'bowire-sidebar-toolbar' });
        if (typeof opts.onTitleClick === 'function') {
            row.appendChild(el('button', {
                type: 'button',
                className: 'bowire-sidebar-toolbar-title bowire-sidebar-toolbar-title-link',
                title: opts.titleClickTitle
                    || t('sidebar.openOverview', { what: opts.title || '' }),
                'aria-label': opts.titleClickTitle
                    || t('sidebar.openOverview', { what: opts.title || '' }),
                textContent: opts.title || '',
                onClick: opts.onTitleClick
            }));
        } else {
            row.appendChild(el('span', { className: 'bowire-sidebar-toolbar-title', textContent: opts.title || '' }));
        }
        row.appendChild(el('span', { className: 'bowire-sidebar-toolbar-spacer' }));
        if (opts.primary) {
            var p = opts.primary;
            row.appendChild(el('button', {
                type: 'button',
                className: 'bowire-sidebar-toolbar-primary',
                title: p.title || p.label || 'Add',
                'aria-label': p.title || p.label || 'Add',
                disabled: p.disabled ? true : undefined,
                onClick: p.onClick
            },
                p.icon ? el('span', { innerHTML: svgIcon(p.icon) }) : null,
                p.label ? el('span', { textContent: p.label }) : null
            ));
        }
        (opts.actions || []).forEach(function (a) {
            if (!a) return;
            row.appendChild(_renderToolbarIconBtn(a));
        });
        if (Array.isArray(opts.overflow) && opts.overflow.length > 0) {
            row.appendChild(el('button', {
                type: 'button',
                className: 'bowire-sidebar-toolbar-btn',
                title: t('menu.moreActions'),
                'aria-label': t('menu.moreActions'),
                'aria-haspopup': 'menu',
                onClick: function (e) {
                    e.stopPropagation();
                    showContextMenu(e.clientX, e.clientY, opts.overflow);
                }
            }, el('span', { innerHTML: svgIcon('dots') })));
        }

        // #276 — Optional second-row strip below the toolbar for
        // search + sort. When opts.search or opts.sort is set, the
        // function returns a wrapper containing the title row + the
        // filter row so callers can still append it as a single
        // sidebar child. opts.search: { value, placeholder?, onInput }.
        // opts.sort: { value, options: [{value,label}], onChange }.
        if (opts.search || opts.sort) {
            var wrap = el('div', { className: 'bowire-sidebar-toolbar-wrap' });
            wrap.appendChild(row);
            var filterRow = el('div', { className: 'bowire-sidebar-filterbar' });
            if (opts.search) {
                var searchHost = el('label', {
                    className: 'bowire-sidebar-filterbar-search'
                });
                searchHost.appendChild(el('span', {
                    className: 'bowire-sidebar-filterbar-search-icon',
                    innerHTML: svgIcon('search'),
                    'aria-hidden': 'true'
                }));
                searchHost.appendChild(el('input', {
                    type: 'search',
                    className: 'bowire-sidebar-filterbar-search-input',
                    placeholder: opts.search.placeholder || 'Search…',
                    value: opts.search.value || '',
                    autocomplete: 'off',
                    spellcheck: 'false',
                    // Search-palette: opt out of var-chip / autocomplete
                    // overlays so the field stays a plain filter.
                    'data-bowire-no-vars-chip': '1',
                    'data-bowire-no-vars-ac': '1',
                    onInput: function (e) {
                        if (typeof opts.search.onInput === 'function') {
                            opts.search.onInput(e.target.value);
                        }
                    }
                }));
                filterRow.appendChild(searchHost);
            }
            if (opts.sort && Array.isArray(opts.sort.options) && opts.sort.options.length > 0) {
                // Two render paths: cycling icon-button (when every
                // option carries an .icon) or the legacy native-select
                // fallback. The icon-button advances the mode on each
                // click — current-mode glyph + tooltip name the active
                // mode AND the next-on-click mode so the operator
                // doesn't have to memorise the cycle order.
                var allHaveIcons = opts.sort.options.every(function (o) { return o.icon; });
                if (allHaveIcons) {
                    var curIdx = 0;
                    for (var i = 0; i < opts.sort.options.length; i++) {
                        if (opts.sort.options[i].value === opts.sort.value) { curIdx = i; break; }
                    }
                    var curOpt = opts.sort.options[curIdx];
                    var nextOpt = opts.sort.options[(curIdx + 1) % opts.sort.options.length];
                    var sortBtn = el('button', {
                        type: 'button',
                        className: 'bowire-sidebar-filterbar-sort-btn',
                        title: t('sort.btnTitle', {
                            what: opts.sort.title || t('sort.fallbackTitle'),
                            current: curOpt.label,
                            next: nextOpt.label
                        }),
                        'aria-label': t('sort.btnAria', {
                            what: opts.sort.title || t('sort.fallbackTitle'),
                            current: curOpt.label
                        }),
                        innerHTML: svgIcon(curOpt.icon),
                        onClick: function () {
                            if (typeof opts.sort.onChange === 'function') {
                                opts.sort.onChange(nextOpt.value);
                            }
                        }
                    });
                    filterRow.appendChild(sortBtn);
                } else {
                    var sortHost = el('label', {
                        className: 'bowire-sidebar-filterbar-sort',
                        title: opts.sort.title || 'Sort'
                    });
                    var sortSel = el('select', {
                        className: 'bowire-sidebar-filterbar-sort-select',
                        'aria-label': opts.sort.title || 'Sort',
                        onChange: function (e) {
                            if (typeof opts.sort.onChange === 'function') {
                                opts.sort.onChange(e.target.value);
                            }
                        }
                    });
                    opts.sort.options.forEach(function (o) {
                        var optEl = el('option', {
                            value: o.value,
                            textContent: o.label
                        });
                        if (o.value === opts.sort.value) optEl.selected = true;
                        sortSel.appendChild(optEl);
                    });
                    sortHost.appendChild(sortSel);
                    filterRow.appendChild(sortHost);
                }
            }
            wrap.appendChild(filterRow);
            return wrap;
        }

        return row;
    }
    function _renderToolbarIconBtn(a) {
        return el('button', {
            type: 'button',
            className: 'bowire-sidebar-toolbar-btn'
                + (a.danger ? ' is-danger' : '')
                + (a.active ? ' is-active' : ''),
            title: a.title,
            'aria-label': a.ariaLabel || a.title,
            disabled: a.disabled ? true : undefined,
            onClick: a.onClick
        }, a.icon ? el('span', { innerHTML: svgIcon(a.icon) }) : el('span', { textContent: a.label || '?' }));
    }

    function renderSidebarHeader(opts) {
        opts = opts || {};
        var row = el('div', { className: 'bowire-env-list-header' });
        if (typeof opts.onTitleClick === 'function') {
            // Title becomes a real button → operator can click the
            // section heading to navigate to that section's overview
            // (workspaces tree → Workspaces overview).
            row.appendChild(el('button', {
                type: 'button',
                className: 'bowire-env-list-header-title-link',
                title: opts.titleClickTitle || ('Open ' + (opts.title || '') + ' overview'),
                'aria-label': opts.titleClickTitle || ('Open ' + (opts.title || '') + ' overview'),
                textContent: opts.title || '',
                onClick: opts.onTitleClick
            }));
        } else {
            row.appendChild(el('span', { textContent: opts.title || '' }));
        }
        (opts.actions || []).forEach(function (a) {
            if (!a) return;
            var attrs = {
                className: 'bowire-env-add-btn',
                title: a.title,
                'aria-label': a.ariaLabel || a.title,
                onClick: a.onClick
            };
            if (a.icon) attrs.innerHTML = svgIcon(a.icon);
            else if (a.label) attrs.textContent = a.label;
            row.appendChild(el('button', attrs));
        });
        return row;
    }

    // Shared list-item shape for the mode-sidebars. accent dot or icon
    // up front, name in the middle, optional meta on the right, optional
    // hover-delete affordance after that. Click selects the row;
    // onDelete (if given) fires without bubbling to the row click.
    //
    // opts.id: stable DOM id so morphdom keys by entity, not position
    // opts.icon: glyph for the lead slot (mutually exclusive with accent)
    // opts.accent: CSS color for the dot in the lead slot
    // opts.name: row label
    // opts.meta: short trailing meta string
    // opts.selected: boolean → adds the .selected modifier
    // opts.onClick: row-level click handler
    // opts.onDelete: optional delete handler — renders a trash button
    // opts.deleteTitle: tooltip + aria-label for the delete button
    // ---- Context menu ----
    // Floating panel triggered on right-click. Items: { label, onClick,
    // disabled?, danger?, separator? }. The first non-separator click
    // dismisses + dispatches; any outside-click dismisses without firing
    // anything. Multiple open menus replace each other so the
    // last-opened wins. Mounted directly on document.body so a sidebar
    // overflow-hidden parent doesn't clip it.
    var _bowireOpenContextMenu = null;
    function _closeContextMenu() {
        if (_bowireOpenContextMenu && _bowireOpenContextMenu.parentNode) {
            _bowireOpenContextMenu.parentNode.removeChild(_bowireOpenContextMenu);
        }
        _bowireOpenContextMenu = null;
        document.removeEventListener('click', _closeContextMenu, true);
        document.removeEventListener('contextmenu', _onDocContextMenu, true);
        document.removeEventListener('keydown', _onMenuKey, true);
    }
    function _onDocContextMenu(e) {
        // Don't close on right-clicks that would themselves spawn a
        // fresh menu — the new openContextMenu call already cleans up
        // the previous one before mounting.
        _closeContextMenu();
    }
    function _onMenuKey(e) {
        if (e.key === 'Escape') _closeContextMenu();
    }
    function showContextMenu(clientX, clientY, items) {
        if (!Array.isArray(items) || items.length === 0) return;
        _closeContextMenu();
        var menu = document.createElement('div');
        menu.className = 'bowire-context-menu';
        menu.style.position = 'fixed';
        // Pin off-screen first; we measure + reposition after mount so
        // the menu never clips the viewport.
        menu.style.left = '-9999px';
        menu.style.top = '-9999px';
        items.forEach(function (item) {
            if (item.separator) {
                var sep = document.createElement('div');
                sep.className = 'bowire-context-menu-separator';
                menu.appendChild(sep);
                return;
            }
            var row = document.createElement('button');
            row.type = 'button';
            row.className = 'bowire-context-menu-item'
                + (item.danger ? ' danger' : '')
                + (item.disabled ? ' disabled' : '')
                + (item.icon || item.meta || item.indicator ? ' bowire-context-menu-item-rich' : '');
            // Tooltip only on rich items (icon/meta/explicit title) so
            // the truncated label still surfaces the full text. Plain
            // text items skip the tooltip to avoid redundancy.
            if (item.title) row.title = item.title;
            else if (item.icon || item.meta || item.indicator) row.title = item.label || '';
            if (item.icon) {
                var iconEl = document.createElement('span');
                iconEl.className = 'bowire-context-menu-item-icon';
                iconEl.innerHTML = svgIcon(item.icon);
                row.appendChild(iconEl);
            }
            if (item.indicator) {
                var ind = document.createElement('span');
                ind.className = 'bowire-context-menu-item-indicator is-' + item.indicator;
                ind.setAttribute('aria-label', item.indicator);
                row.appendChild(ind);
            }
            var lbl = document.createElement('span');
            lbl.className = 'bowire-context-menu-item-label';
            lbl.textContent = item.label;
            row.appendChild(lbl);
            if (item.meta) {
                var meta = document.createElement('span');
                meta.className = 'bowire-context-menu-item-meta';
                meta.textContent = item.meta;
                row.appendChild(meta);
            }
            if (item.disabled) row.setAttribute('disabled', 'disabled');
            row.onclick = function (ev) {
                ev.stopPropagation();
                if (item.disabled) return;
                _closeContextMenu();
                try { item.onClick(ev); } catch (e) { console.warn('[bowire] context-menu handler failed', e); }
            };
            menu.appendChild(row);
        });
        document.body.appendChild(menu);
        // Reposition so the menu fits the viewport.
        var rect = menu.getBoundingClientRect();
        var vw = window.innerWidth;
        var vh = window.innerHeight;
        var left = Math.min(clientX, vw - rect.width - 4);
        var top = Math.min(clientY, vh - rect.height - 4);
        if (left < 4) left = 4;
        if (top < 4) top = 4;
        menu.style.left = left + 'px';
        menu.style.top = top + 'px';
        _bowireOpenContextMenu = menu;
        // Defer the dismiss-listener install by one tick so the very
        // click that opened the menu doesn't immediately close it.
        setTimeout(function () {
            document.addEventListener('click', _closeContextMenu, true);
            document.addEventListener('contextmenu', _onDocContextMenu, true);
            document.addEventListener('keydown', _onMenuKey, true);
        }, 0);
    }

    // ---- Tab-strip overflow (More popover) ----
    // Generic horizontal-overflow handler for tab strips. When tabs no
    // longer fit, the trailing items move into a "▾ N" popover button.
    // Visible tabs stay inline-clickable; overflow tabs preserve their
    // ENTIRE DOM (icons, close-X, active state, badges) — the popover
    // just re-parents them into a stacked surface and forwards clicks
    // through the original tab.click() so existing handlers fire
    // unmodified.
    //
    // Usage:
    //   bowireWireTabOverflow(stripEl, {
    //       tabSelector: '.my-tab',      // required — what to consider a tab
    //       fixedSelector: '.my-spawn',  // optional — children kept ALWAYS visible
    //       label: 'More'                // optional — chevron-button title prefix
    //   });
    //
    // The helper is idempotent: it marks the strip with an expando
    // property (NOT a dataset attribute — morphdom strips those, see the
    // guard below) and re-runs only the layout pass on later calls. Safe
    // to call from every render() pass.
    //
    // Visual contract:
    //   - The "▾ N" chevron sits flex:0 0 auto at the right end (before any
    //     `fixedSelector` siblings, so a "+" spawn-new-tab button stays the
    //     right-most affordance).
    //   - When the active tab is hidden, the chevron carries
    //     .has-active-overflow so the operator sees their selection is
    //     tucked away.
    //   - Clicking the chevron opens a popover under it; rows are real
    //     `<button>`s that forward the click to the original tab.
    //   - Esc + outside-click close the popover.
    var _bowireOpenOverflowPopover = null;
    function _bowireCloseOverflowPopover() {
        if (_bowireOpenOverflowPopover) {
            try { _bowireOpenOverflowPopover.remove(); } catch { /* detached */ }
            _bowireOpenOverflowPopover = null;
            document.removeEventListener('click', _bowireOnOverflowDocClick, true);
            document.removeEventListener('keydown', _bowireOnOverflowKey, true);
            window.removeEventListener('resize', _bowireCloseOverflowPopover);
        }
    }
    function _bowireOnOverflowDocClick(e) {
        if (!_bowireOpenOverflowPopover) return;
        if (_bowireOpenOverflowPopover.contains(e.target)) return;
        var trigger = _bowireOpenOverflowPopover._trigger;
        if (trigger && trigger.contains(e.target)) return;
        _bowireCloseOverflowPopover();
    }
    function _bowireOnOverflowKey(e) {
        if (e.key === 'Escape') _bowireCloseOverflowPopover();
    }

    function bowireWireTabOverflow(stripEl, opts) {
        if (!stripEl) return;
        opts = opts || {};
        var tabSelector = opts.tabSelector;
        if (!tabSelector) return;
        var fixedSelector = opts.fixedSelector || null;
        var labelPrefix = opts.label || t('common.more');

        // Idempotency marker — an expando PROPERTY, not a dataset
        // attribute. morphdom preserves this node across renders but
        // syncs its attributes against the freshly built tree, and this
        // marker is set imperatively AFTER a render, so the fresh tree
        // never carries it and morphAttrs removes it every time. The
        // guard therefore never held: each render re-wired the strip and
        // left another ResizeObserver + MutationObserver registered,
        // with `stripEl._bowireOverflowRO` simply overwritten so the
        // previous one was unreachable but still live. Their callback
        // forces synchronous layout and the MutationObserver watches
        // childList — which every render mutates — so the cost of a
        // render grew with the number of renders already performed.
        //
        // Properties survive morphdom untouched, which is the whole
        // point. The class is re-asserted on every call for the same
        // reason: it is a class the fresh tree does not know about, so
        // morphdom strips it too.
        stripEl.classList.add('bowire-has-overflow-wired');
        if (stripEl._bowireOverflowWired) {
            _bowireOverflowRelayout(stripEl);
            return;
        }
        stripEl._bowireOverflowWired = true;

        // Chevron trigger — a real button so keyboard focus + a11y come for
        // free. Carries the count badge inside; CSS hides it when empty.
        var chevron = document.createElement('button');
        chevron.type = 'button';
        chevron.className = 'bowire-tab-overflow-trigger';
        chevron.setAttribute('aria-label', labelPrefix);
        chevron.title = labelPrefix;
        chevron.dataset.overflowTrigger = '1';
        chevron.innerHTML =
            '<span class="bowire-tab-overflow-chevron">'
            + '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polyline points="6 9 12 15 18 9"/></svg>'
            + '</span>'
            + '<span class="bowire-tab-overflow-count" data-overflow-count></span>';
        chevron.addEventListener('click', function (e) {
            e.stopPropagation();
            if (_bowireOpenOverflowPopover && _bowireOpenOverflowPopover._trigger === chevron) {
                _bowireCloseOverflowPopover();
                return;
            }
            _bowireOpenOverflowPopoverFor(stripEl, chevron, tabSelector);
        });
        // Hidden by default — _bowireOverflowRelayout reveals it when needed.
        chevron.style.display = 'none';

        // Insert BEFORE any fixed siblings (e.g. the "+" spawn-new-tab button)
        // so they stay right-most. Walk forward through the fixed selector if
        // provided, else just append.
        if (fixedSelector) {
            var firstFixed = stripEl.querySelector(fixedSelector);
            if (firstFixed && firstFixed.parentNode === stripEl) {
                stripEl.insertBefore(chevron, firstFixed);
            } else {
                stripEl.appendChild(chevron);
            }
        } else {
            stripEl.appendChild(chevron);
        }

        // Stash the config on the strip so the relayout pass + the
        // MutationObserver (children added by re-render) can read it
        // without a closure roundtrip.
        stripEl._bowireOverflowConfig = {
            tabSelector: tabSelector,
            fixedSelector: fixedSelector,
            chevron: chevron
        };

        // ResizeObserver on the strip + its parent — width changes from
        // pane-splitter drags, sidebar collapse, &c. all bounce through
        // here. MutationObserver picks up render-time child swaps.
        if (typeof ResizeObserver !== 'undefined') {
            var ro = new ResizeObserver(function () {
                _bowireOverflowRelayout(stripEl);
            });
            ro.observe(stripEl);
            if (stripEl.parentElement) ro.observe(stripEl.parentElement);
            stripEl._bowireOverflowRO = ro;
        }
        if (typeof MutationObserver !== 'undefined') {
            var mo = new MutationObserver(function () {
                // Re-insert chevron before any newly-rendered fixed sibling
                // if morphdom moved children around.
                var cfg = stripEl._bowireOverflowConfig;
                if (cfg && cfg.chevron && cfg.chevron.parentNode !== stripEl) {
                    if (cfg.fixedSelector) {
                        var firstFixed = stripEl.querySelector(cfg.fixedSelector);
                        if (firstFixed) stripEl.insertBefore(cfg.chevron, firstFixed);
                        else stripEl.appendChild(cfg.chevron);
                    } else {
                        stripEl.appendChild(cfg.chevron);
                    }
                }
                _bowireOverflowRelayout(stripEl);
            });
            mo.observe(stripEl, { childList: true });
            stripEl._bowireOverflowMO = mo;
        }

        // Initial layout pass on the next frame so the strip has settled
        // into its flex slot.
        // #696 — stays on a frame: measures tab widths; a hidden tab reports zero boxes.
        requestAnimationFrame(function () { _bowireOverflowRelayout(stripEl); });
    }

    // Layout pass — measures, hides tabs that don't fit, updates the
    // chevron's count + active-overflow accent. Pure DOM mutation, no
    // state callbacks, so calling from a ResizeObserver doesn't loop.
    function _bowireOverflowRelayout(stripEl) {
        var cfg = stripEl && stripEl._bowireOverflowConfig;
        if (!cfg) return;
        var chevron = cfg.chevron;
        var tabSelector = cfg.tabSelector;
        var fixedSelector = cfg.fixedSelector;

        // Reset visibility on every tab so we measure from a clean slate.
        var allTabs = stripEl.querySelectorAll(tabSelector);
        for (var i = 0; i < allTabs.length; i++) {
            allTabs[i].style.display = '';
            allTabs[i].classList.remove('is-in-overflow');
        }
        chevron.style.display = 'none';
        chevron.classList.remove('has-active-overflow');

        // Force a layout sync before measuring (reading offsetWidth flushes).
        // eslint-disable-next-line no-unused-vars
        var _flush = stripEl.offsetWidth;

        var stripRect = stripEl.getBoundingClientRect();
        var available = stripEl.clientWidth;
        if (available <= 0) return;

        // Reserve space for the chevron itself (we only know its width once
        // it's visible at least once — fall back to a conservative 40 px).
        // And for any always-visible fixed siblings to the right of where
        // the chevron sits.
        chevron.style.display = '';
        var chevronWidth = chevron.getBoundingClientRect().width || 36;
        chevron.style.display = 'none';
        var fixedWidth = 0;
        if (fixedSelector) {
            var fixed = stripEl.querySelectorAll(fixedSelector);
            for (var f = 0; f < fixed.length; f++) {
                fixedWidth += fixed[f].getBoundingClientRect().width;
            }
        }

        // First pass — does everything fit WITHOUT the chevron? Sum the
        // widths of every tab + fixed sibling. If it fits, we're done.
        var totalTabsWidth = 0;
        for (var ti = 0; ti < allTabs.length; ti++) {
            totalTabsWidth += allTabs[ti].getBoundingClientRect().width;
        }
        // Account for any styled gap between flex children.
        var styles = window.getComputedStyle(stripEl);
        var gap = parseFloat(styles.columnGap || styles.gap || '0') || 0;
        var gapTotal = gap * Math.max(0, allTabs.length + (fixedSelector ? 1 : 0) - 1);

        if (totalTabsWidth + fixedWidth + gapTotal <= available + 0.5) {
            // Everything fits — chevron stays hidden.
            return;
        }

        // Doesn't fit — reserve chevron + fixed space, walk tabs L→R, hide
        // tabs past the budget. The first hidden tab AND every later tab
        // get .is-in-overflow + display: none. Walking left-to-right
        // preserves the natural reading order in the popover.
        var budget = available - chevronWidth - fixedWidth - gapTotal;
        var consumed = 0;
        var overflowCount = 0;
        var activeHidden = false;
        for (var v = 0; v < allTabs.length; v++) {
            var tab = allTabs[v];
            var tw = tab.getBoundingClientRect().width;
            if (consumed + tw > budget) {
                tab.style.display = 'none';
                tab.classList.add('is-in-overflow');
                overflowCount++;
                if (tab.classList.contains('active')) activeHidden = true;
                continue;
            }
            consumed += tw;
        }

        if (overflowCount > 0) {
            chevron.style.display = '';
            var countEl = chevron.querySelector('[data-overflow-count]');
            if (countEl) countEl.textContent = String(overflowCount);
            if (activeHidden) chevron.classList.add('has-active-overflow');
        }
    }

    // Build + position the popover next to the chevron. Rows mirror the
    // hidden tabs' inline content (cloned so the operator sees the same
    // icon/badge/close-X), and clicking a row forwards through the
    // ORIGINAL tab's click event so existing handlers fire — no need to
    // re-resolve state, no need to fork the click logic per strip.
    function _bowireOpenOverflowPopoverFor(stripEl, chevron, tabSelector) {
        _bowireCloseOverflowPopover();
        var hidden = stripEl.querySelectorAll(tabSelector + '.is-in-overflow');
        if (hidden.length === 0) return;

        var pop = document.createElement('div');
        pop.className = 'bowire-tab-overflow-popover';
        pop._trigger = chevron;

        for (var i = 0; i < hidden.length; i++) {
            (function (origTab) {
                var row = document.createElement('button');
                row.type = 'button';
                row.className = 'bowire-tab-overflow-row'
                    + (origTab.classList.contains('active') ? ' is-active' : '');
                // Mirror the tab's title so hovering the row gives the
                // same tooltip as the inline tab.
                if (origTab.title) row.title = origTab.title;

                // Clone the visible content of the tab. We DON'T clone the
                // close button — overflow popover rows get their own
                // close affordance because the cloned button's listener
                // would be dead (cloneNode loses event listeners).
                var clone = origTab.cloneNode(true);
                clone.removeAttribute('id');
                clone.style.display = '';
                clone.style.pointerEvents = 'none';
                clone.classList.remove('is-in-overflow');
                // Strip the cloned close button — we re-attach a live one
                // below that's wired to the ORIGINAL tab's close handler.
                var clonedClose = clone.querySelector('.bowire-request-tab-close, .bowire-tab-close');
                if (clonedClose) clonedClose.remove();
                row.appendChild(clone);

                // Live close button — forwards to the original tab's close,
                // looked up at click time.
                var origClose = origTab.querySelector('.bowire-request-tab-close, .bowire-tab-close');
                if (origClose) {
                    var closeBtn = document.createElement('button');
                    closeBtn.type = 'button';
                    closeBtn.className = 'bowire-tab-overflow-row-close';
                    closeBtn.setAttribute('aria-label', t('common.close'));
                    closeBtn.title = origClose.title || 'Close';
                    closeBtn.innerHTML = origClose.innerHTML;
                    closeBtn.addEventListener('click', function (e) {
                        e.stopPropagation();
                        _bowireCloseOverflowPopover();
                        try { origClose.click(); } catch { /* detached */ }
                    });
                    row.appendChild(closeBtn);
                }

                row.addEventListener('click', function (e) {
                    e.stopPropagation();
                    _bowireCloseOverflowPopover();
                    // Forward the click to the original tab so its existing
                    // handler fires — keeps switch logic in one place.
                    try { origTab.click(); } catch { /* detached */ }
                });
                pop.appendChild(row);
            })(hidden[i]);
        }

        document.body.appendChild(pop);

        // Position below the chevron, viewport-clamped. fixed-position so
        // it survives the strip's overflow:hidden.
        var rect = chevron.getBoundingClientRect();
        var popRect = pop.getBoundingClientRect();
        var vw = window.innerWidth;
        var vh = window.innerHeight;
        var left = Math.min(rect.right - popRect.width, vw - popRect.width - 4);
        if (left < 4) left = 4;
        var top = rect.bottom + 4;
        if (top + popRect.height > vh - 4) {
            // Flip above if it'd clip below.
            top = rect.top - popRect.height - 4;
            if (top < 4) top = 4;
        }
        pop.style.position = 'fixed';
        pop.style.left = left + 'px';
        pop.style.top = top + 'px';

        _bowireOpenOverflowPopover = pop;
        // Defer listener install by one tick so the very click that
        // opened the popover doesn't immediately close it.
        setTimeout(function () {
            document.addEventListener('click', _bowireOnOverflowDocClick, true);
            document.addEventListener('keydown', _bowireOnOverflowKey, true);
            window.addEventListener('resize', _bowireCloseOverflowPopover);
        }, 0);
    }

    // #362 — shared sort options for the sidebar filterbar so every
    // list rail cycles Name → Created with the same glyphs the
    // Workspaces reference uses. Rails that lack a created-timestamp
    // just filter with the alpha option.
    // #117 — the theme preference is stored as 'auto' / 'dark' / 'light', and
    // three surfaces put that stored value in front of a person: the Settings
    // select, the topbar tooltip ("Theme: dark — click for light") and the app
    // drawer's trailing hint. The select had the mapping inline, so the other
    // two showed the raw value and the tooltip put an English word inside a
    // German sentence. One function, so a fourth reader cannot get it wrong.
    //
    // An unknown value passes through: a preference this build does not know
    // is better read as itself than as a blank.
    function themeLabel(pref) {
        if (pref === 'auto') return t('settings.theme.auto');
        if (pref === 'dark') return t('settings.theme.dark');
        if (pref === 'light') return t('settings.theme.light');
        return pref;
    }

    // #117 — getters, not values. The table is built once at load and
    // setLocale does not reload, so a resolved label would show the boot
    // language for the rest of the session.
    var BOWIRE_LIST_SORT_OPTIONS = [
        { value: 'name',    get label() { return t('sort.name'); }, icon: 'sortAlpha' },
        { value: 'created', get label() { return t('sort.newest'); }, icon: 'calendar' }
    ];

    // #362 — one filter+sort pass shared by every list rail so search
    // and sort behave identically everywhere. `nameOf` extracts the
    // searchable/sortable label; `createdOf` (optional) the creation
    // timestamp for the 'created' mode. Non-mutating (returns a new
    // array); a blank filter / unknown sort passes the list through in
    // its original order.
    function applyListFilterSort(items, opts) {
        opts = opts || {};
        var nameOf = opts.nameOf || function (x) { return x && x.name; };
        var out = Array.isArray(items) ? items.slice() : [];
        var q = (opts.filter || '').trim().toLowerCase();
        if (q) {
            out = out.filter(function (x) {
                return String(nameOf(x) || '').toLowerCase().indexOf(q) >= 0;
            });
        }
        if (opts.sort === 'name') {
            out.sort(function (a, b) {
                return String(nameOf(a) || '').localeCompare(String(nameOf(b) || ''));
            });
        } else if (opts.sort === 'created' && typeof opts.createdOf === 'function') {
            out.sort(function (a, b) { return (opts.createdOf(b) || 0) - (opts.createdOf(a) || 0); });
        }
        return out;
    }

    // #362 — one drag id shared across the app (only one drag at a
    // time). Module-scope, not a closure capture, so morphdom-preserved
    // rows resolve the dragged item correctly across re-renders.
    var _listReorderDragId = null;

    // #362 — attach manual drag-reorder to a flat-list row. `itemId`
    // identifies the row; `onMove(dragId, targetId, after)` performs the
    // array move (before targetId, or after it when `after` is true).
    // The drop position keys off the hovered row's vertical midpoint so
    // dropping on the top/bottom half inserts before/after. Visual
    // feedback (is-dragging / is-drop-before / is-drop-after) is pure
    // box-shadow — no reflow.
    function attachListReorder(row, itemId, onMove) {
        row.setAttribute('draggable', 'true');
        row.addEventListener('dragstart', function (e) {
            _listReorderDragId = itemId;
            if (e.dataTransfer) {
                e.dataTransfer.effectAllowed = 'move';
                try { e.dataTransfer.setData('text/plain', itemId); } catch (_) { /* ignore */ }
            }
            row.classList.add('is-dragging');
        });
        row.addEventListener('dragend', function () {
            _listReorderDragId = null;
            row.classList.remove('is-dragging');
        });
        row.addEventListener('dragover', function (e) {
            if (!_listReorderDragId || _listReorderDragId === itemId) return;
            e.preventDefault();
            if (e.dataTransfer) e.dataTransfer.dropEffect = 'move';
            var rect = row.getBoundingClientRect();
            var after = (e.clientY - rect.top) > rect.height / 2;
            row.classList.toggle('is-drop-before', !after);
            row.classList.toggle('is-drop-after', after);
        });
        row.addEventListener('dragleave', function () {
            row.classList.remove('is-drop-before', 'is-drop-after');
        });
        row.addEventListener('drop', function (e) {
            e.preventDefault();
            row.classList.remove('is-drop-before', 'is-drop-after');
            if (!_listReorderDragId || _listReorderDragId === itemId) return;
            var rect = row.getBoundingClientRect();
            var after = (e.clientY - rect.top) > rect.height / 2;
            onMove(_listReorderDragId, itemId, after);
        });
    }

    // #362 — move the element with id==dragId to sit before (or after)
    // targetId inside `arr`, in place. `idOf` extracts an item's id.
    // No-op when the drag id isn't found.
    function moveInArrayById(arr, dragId, targetId, after, idOf) {
        idOf = idOf || function (x) { return x && x.id; };
        var from = arr.findIndex(function (x) { return idOf(x) === dragId; });
        if (from < 0) return false;
        var moved = arr.splice(from, 1)[0];
        var to = arr.findIndex(function (x) { return idOf(x) === targetId; });
        if (to < 0) to = arr.length;
        if (after) to += 1;
        arr.splice(to, 0, moved);
        return true;
    }

    // #363 — make a row carry a cross-rail drag payload (a MIME type +
    // a JSON object) so it can be dropped on a rail-strip icon. Sets
    // effectAllowed to 'copyMove' so it composes with an in-list
    // reorder drag on the same row (reorder wants 'move', rail-strip
    // drop wants 'copy'). Safe to call after attachListReorder.
    function makeCrossRailDraggable(row, mime, payload) {
        row.setAttribute('draggable', 'true');
        row.addEventListener('dragstart', function (e) {
            if (!e.dataTransfer) return;
            try {
                e.dataTransfer.setData(mime, JSON.stringify(payload));
                e.dataTransfer.effectAllowed = 'copyMove';
            } catch (_) { /* ignore */ }
        });
    }

    // #362 — the shared sort options prefixed with a Manual (drag) mode.
    // Rails that support drag-reorder use this so the grip glyph +
    // 'Manual' label read identically everywhere.
    // #117 — getters, not values. The table is built once at load and
    // setLocale does not reload, so a resolved label would show the boot
    // language for the rest of the session.
    var BOWIRE_LIST_SORT_OPTIONS_WITH_MANUAL = [
        { value: 'manual', get label() { return t('sort.manual'); }, icon: 'grip' }
    ];

    function renderSidebarListItem(opts) {
        opts = opts || {};
        var rowAttrs = {
            id: opts.id,
            className: 'bowire-env-list-item'
                + (opts.active ? ' active' : '')
                + (opts.selected ? ' selected' : ''),
            onClick: opts.onClick
        };
        if (typeof opts.onContextMenu === 'function') {
            rowAttrs.onContextMenu = opts.onContextMenu;
        }
        var row = el('div', rowAttrs);
        if (opts.icon) {
            row.appendChild(el('span', { className: 'bowire-env-sidebar-icon', innerHTML: svgIcon(opts.icon) }));
        } else if (opts.accent) {
            row.appendChild(el('span', {
                className: 'bowire-env-color-dot' + (opts.pulse ? ' is-pulsing' : ''),
                style: 'background:' + safeColor(opts.accent, 'var(--bowire-accent)')
            }));
        }
        row.appendChild(el('span', { className: 'bowire-env-list-item-name', textContent: opts.name || '' }));
        row.appendChild(el('span', { style: 'flex:1' }));
        if (opts.meta) {
            row.appendChild(el('span', { className: 'bowire-env-list-item-meta', textContent: opts.meta }));
        }

        // House-pattern parity with the tree (#276) so every flat-list
        // rail can offer the same per-row affordances the Workspaces
        // sidebar does:
        //   opts.tools[]  — hover-revealed action buttons
        //                   ({ icon, title, danger?, disabled?, onClick }),
        //                   null entries dropped so callers can inline
        //                   conditionals. Reuses the tree-tool styling.
        //   opts.onDelete — kept as the convenience shorthand for the
        //                   single most-common tool (trash); it renders
        //                   as one more hover tool after tools[].
        //   opts.activeIndicator / opts.isActive — reserved-width slot so
        //                   the active row's ✓ and inactive rows' hidden
        //                   slot line up (no column shift on selection).
        if (Array.isArray(opts.tools)) {
            opts.tools.forEach(function (tool) {
                if (!tool) return;
                row.appendChild(el('button', {
                    type: 'button',
                    className: 'bowire-tree-tool' + (tool.danger ? ' bowire-tree-tool-danger' : ''),
                    title: tool.title,
                    'aria-label': tool.ariaLabel || tool.title,
                    disabled: tool.disabled ? true : undefined,
                    innerHTML: svgIcon(tool.icon),
                    onClick: function (e) {
                        e.stopPropagation();
                        if (typeof tool.onClick === 'function') tool.onClick(e);
                    }
                }));
            });
        }
        if (typeof opts.onDelete === 'function') {
            row.appendChild(el('button', {
                type: 'button',
                className: 'bowire-list-row-delete',
                title: opts.deleteTitle || t('common.delete'),
                'aria-label': opts.deleteTitle || t('common.delete'),
                innerHTML: svgIcon('trash'),
                onClick: function (e) {
                    e.stopPropagation();
                    opts.onDelete(e);
                }
            }));
        }
        // Reserved active slot — only when the caller opts in, so rows
        // that never mark an active item keep their current width.
        if (opts.isActive) {
            row.appendChild(el('span', {
                className: 'bowire-tree-active-indicator',
                title: opts.activeTitle || 'Active',
                innerHTML: svgIcon(opts.activeIcon || 'check')
            }));
        } else if (opts.reserveActiveSlot) {
            row.appendChild(el('span', {
                className: 'bowire-tree-active-indicator',
                style: 'visibility:hidden',
                'aria-hidden': 'true',
                innerHTML: svgIcon(opts.activeIcon || 'check')
            }));
        }
        return row;
    }

    // The method types a protocol offers by hand, for the freeform form and
    // the "+" new-request menu, so the type bar only offers shapes the
    // protocol supports; first = the default. #995 - they come from the
    // plugin's own description (manual-entry.js), not from a list here.
    function getSupportedMethodTypes(protocolId) {
        return manualEntryMethodTypes((protocolId || '').toLowerCase());
    }

    function renderTree(nodes, opts) {
        opts = opts || {};
        var tree = el('div', {
            className: 'bowire-tree',
            role: 'tree',
            'aria-label': opts.ariaLabel || 'Tree'
        });
        (nodes || []).forEach(function (n) {
            tree.appendChild(_renderTreeNode(n, 0));
        });
        return tree;
    }

    function _renderTreeNode(node, depth) {
        if (!node) return document.createTextNode('');

        // Group-header node: non-clickable section label used to
        // visually segment a tree into named groups (e.g. the Settings
        // dialog's "My preferences" vs "This project" split, #193
        // Phase 2 item 4). Renders as a small uppercase chip; no
        // selection state, no drag/drop, no onClick.
        if (node.header) {
            return el('div', {
                className: 'bowire-tree-header',
                role: 'presentation',
                style: 'padding-left:' + (8 + depth * 14) + 'px',
                textContent: node.label || ''
            });
        }

        var hasChildren = Array.isArray(node.children) && node.children.length > 0;
        var isExpandable = !!node.expandable || hasChildren;
        var isExpanded = isExpandable && !!node.expanded;

        var wrap = el('div', {
            className: 'bowire-tree-node' + (isExpanded ? ' expanded' : ''),
            role: 'treeitem',
            'aria-expanded': isExpandable ? (isExpanded ? 'true' : 'false') : null
        });

        var row = el('div', {
            className: 'bowire-tree-row'
                + (node.selected ? ' selected' : '')
                + (node.active ? ' active' : ''),
            // #733 — the node's own id, in the DOM. Every tree node already
            // has one (`ws:<id>:sources`, and so on) and nothing carried it
            // out, so the only way to address a row was its translated label
            // or its position. A browser test for the schema drop zone could
            // not reach it at all: that control lives behind this tree, and
            // pinning a click path through translated text would fail on a
            // wording change rather than on the behaviour under test.
            'data-tree-node': node.id || null,
            style: 'padding-left:' + (8 + depth * 14) + 'px',
            onClick: function (e) {
                if (typeof node.onClick === 'function') node.onClick(e);
            },
            onContextMenu: typeof node.onContext === 'function'
                ? function (e) { e.preventDefault(); node.onContext(e); }
                : null,
            // #192 (B) — drop support. Callers opt in by setting
            // node.onDrop(dataTransfer, event). Row flips to
            // .drop-target while a drag hovers so the operator gets
            // visual feedback before they let go.
            onDragOver: typeof node.onDrop === 'function'
                ? function (e) {
                    e.preventDefault();
                    e.stopPropagation();
                    if (e.dataTransfer) e.dataTransfer.dropEffect = 'copy';
                    row.classList.add('drop-target');
                }
                : null,
            onDragLeave: typeof node.onDrop === 'function'
                ? function () { row.classList.remove('drop-target'); }
                : null,
            onDrop: typeof node.onDrop === 'function'
                ? function (e) {
                    e.preventDefault();
                    e.stopPropagation();
                    row.classList.remove('drop-target');
                    node.onDrop(e.dataTransfer, e);
                }
                : null
        });

        // Chevron — only rendered when the row is expandable so leaves
        // align with the parent label, not the parent chevron.
        if (isExpandable) {
            var chevron = el('button', {
                type: 'button',
                className: 'bowire-tree-toggle' + (isExpanded ? ' expanded' : ''),
                'aria-label': isExpanded ? t('common.collapse') : t('common.expand'),
                innerHTML: svgIcon('chevron'),
                onClick: function (e) {
                    e.stopPropagation();
                    if (typeof node.onToggle === 'function') node.onToggle(e);
                    else if (typeof node.onClick === 'function') node.onClick(e);
                }
            });
            row.appendChild(chevron);
        } else {
            row.appendChild(el('span', { className: 'bowire-tree-toggle bowire-tree-toggle-spacer' }));
        }

        // Leading glyph: an svg icon from the catalog (node.icon),
        // raw inline SVG markup (node.iconHtml — for plugin icons),
        // or an accent dot (node.accent). Lines up even when only
        // some siblings have one.
        var glyph = el('span', { className: 'bowire-tree-glyph' });
        if (node.iconHtml) {
            glyph.innerHTML = node.iconHtml;
            glyph.classList.add('bowire-tree-glyph-icon');
        } else if (node.icon) {
            glyph.innerHTML = svgIcon(node.icon);
            glyph.classList.add('bowire-tree-glyph-icon');
        } else if (node.accent) {
            var dot = el('span', { className: 'bowire-tree-glyph-dot' });
            dot.style.background = node.accent;
            glyph.appendChild(dot);
        }
        row.appendChild(glyph);

        row.appendChild(el('span', {
            className: 'bowire-tree-label',
            textContent: node.label || '',
            title: node.title || node.label || ''
        }));

        if (node.badge !== undefined && node.badge !== null && node.badge !== '') {
            row.appendChild(el('span', {
                className: 'bowire-tree-badge',
                textContent: String(node.badge)
            }));
        }

        // #276 — Per-row hover-revealed tools. Rendered before the
        // `+` add button so the "add to this group" affordance stays
        // anchored at the row's far right (operator's muscle memory).
        // Each tool: { icon, title, danger?, disabled?, onClick }.
        // null/undefined entries are silently dropped so callers can
        // use inline conditionals (e.g. save-as-template only on the
        // active workspace).
        if (Array.isArray(node.tools) && node.tools.length > 0) {
            node.tools.forEach(function (tool) {
                if (!tool) return;
                row.appendChild(el('button', {
                    type: 'button',
                    className: 'bowire-tree-tool'
                        + (tool.danger ? ' bowire-tree-tool-danger' : ''),
                    title: tool.title,
                    'aria-label': tool.ariaLabel || tool.title,
                    disabled: tool.disabled ? true : undefined,
                    innerHTML: svgIcon(tool.icon),
                    onClick: function (e) {
                        e.stopPropagation();
                        if (typeof tool.onClick === 'function') tool.onClick(e);
                    }
                }));
            });
        }

        // Rightmost slot: active indicator (always visible) OR add
        // button (hover-revealed). Same DOM position so the active
        // row's checkmark and the inactive row's activate-button
        // line up vertically across the list — operator feedback:
        // the slot must be at the same place whether active or not.
        //
        // node.isActive:                 always-visible filled indicator
        // node.onAdd (no isActive):      hover-revealed action button
        // both:                          renders only the indicator
        //                                (active rows don't need an
        //                                activate-button)
        if (node.isActive) {
            row.appendChild(el('span', {
                className: 'bowire-tree-active-indicator',
                title: node.activeTitle || 'Active',
                innerHTML: svgIcon(node.addIcon || 'check')
            }));
        } else if (typeof node.onAdd === 'function') {
            // node.addIcon lets the caller swap the default 'plus'
            // for a semantically-appropriate glyph. Workspaces use
            // 'check' for 'Switch to this workspace' (#277) — the
            // '+' there read as 'add what?' which confused the
            // operator.
            row.appendChild(el('button', {
                type: 'button',
                className: 'bowire-tree-add'
                    + (node.addIcon ? ' bowire-tree-add-' + node.addIcon : ''),  // i18n-exempt: a CSS class name built from an icon id
                title: node.addTitle || 'Add',
                'aria-label': node.addTitle || 'Add',
                innerHTML: svgIcon(node.addIcon || 'plus'),
                onClick: function (e) {
                    e.stopPropagation();
                    node.onAdd(e);
                }
            }));
        }

        wrap.appendChild(row);

        if (hasChildren && isExpanded) {
            var children = el('div', { className: 'bowire-tree-children', role: 'group' });
            node.children.forEach(function (c) {
                children.appendChild(_renderTreeNode(c, depth + 1));
            });
            wrap.appendChild(children);
        }

        return wrap;
    }

    /**
     * Render a normalized problem object into a DOM container as a
     * structured error card (#88). Headline + collapsible detail + any
     * action links the backend exposed via `links` (e.g. "Configure"
     * pointing at Settings → AI).
     */
    function renderProblem(problem, container) {
        if (!problem || !container) return;
        var card = el('div', { className: 'bowire-problem-card' });

        card.appendChild(el('div', { className: 'bowire-problem-title', textContent: problem.title }));

        if (problem.detail) {
            var details = el('details', { className: 'bowire-problem-details' });
            details.appendChild(el('summary', { textContent: t('common.details') }));
            details.appendChild(el('div', { className: 'bowire-problem-detail-body', textContent: problem.detail }));
            card.appendChild(details);
        }

        if (problem.links && problem.links.length > 0) {
            var actions = el('div', { className: 'bowire-problem-actions' });
            for (var i = 0; i < problem.links.length; i++) {
                var lnk = problem.links[i];
                if (!lnk || !lnk.href) continue;
                var label = lnk.rel === 'configure' ? t('problem.configure')
                          : lnk.rel === 'docs' ? t('problem.openDocs')
                          : lnk.rel === 'retry' ? t('intercept.retry')
                          : (lnk.rel || 'Open');
                actions.appendChild(el('a', {
                    className: 'bowire-problem-action',
                    href: lnk.href,
                    textContent: label
                }));
            }
            if (actions.childNodes.length > 0) card.appendChild(actions);
        }

        container.appendChild(card);
    }

    // Toast notification with optional undo callback.
    // Returns the toast element so callers can add custom content.
    // Options: { undo: function, duration: ms (0 = sticky),
    //           logAction: { kind, title, redo? } }
    //
    // #168 — When logAction is set alongside undo, the action also
    // joins the workbench-wide action log so Ctrl/Cmd+Z works after
    // the toast has expired and the Activity drawer surfaces it.
    function toast(message, type, options) {
        // Wire the action log first so the entry exists even if the
        // toast container creation fails for some reason.
        if (options && options.logAction && typeof options.undo === 'function'
            && typeof recordAction === 'function') {
            recordAction({
                kind: options.logAction.kind || 'unknown',
                // #689 — pass the key through when the caller has one; the rendered
                // message is the fallback for a toast that only has a sentence.
                titleKey: options.logAction.titleKey || null,
                titleParams: options.logAction.titleParams || null,
                title: options.logAction.titleKey ? null : (options.logAction.title || message),
                rail: options.logAction.rail || null,
                undoSpec: options.logAction.undoSpec || null,
                undo: options.undo,
                redo: options.logAction.redo
            });
        }
        var opts = options || {};
        var container = $('.bowire-toast-container');
        if (!container) {
            container = el('div', {
                className: 'bowire-toast-container',
                role: 'status',
                'aria-live': 'polite'
            });
            document.body.appendChild(container);
        }
        var resolvedType = type || 'info';
        var node = el('div', {
            className: 'bowire-toast ' + resolvedType,
            role: (resolvedType === 'error' || resolvedType === 'warning') ? 'alert' : 'status'
        });
        // Leading type-icon so info / success / warning / error read
        // at a glance, not just by border tint. Operator feedback:
        // 'it would be good if you could tell warnings and errors
        // in the toast infos apart well.'
        var typeIconKey = {
            info: 'info',
            success: 'checkCircle',
            warning: 'warning',
            error: 'errorCircle'
        }[resolvedType] || 'info';
        node.appendChild(el('span', {
            className: 'bowire-toast-icon',
            'aria-hidden': 'true',
            innerHTML: (typeof svgIcon === 'function') ? svgIcon(typeIconKey) : ''
        }));
        node.appendChild(el('span', { className: 'bowire-toast-message', textContent: message }));

        if (opts.undo && typeof opts.undo === 'function') {
            node.appendChild(el('button', {
                className: 'bowire-toast-undo',
                textContent: t('common.undo'),
                onClick: function (e) {
                    e.stopPropagation();
                    opts.undo();
                    dismissToast(node);
                }
            }));
        }
        // Generic action slot — pass {action: {label, onClick}} for a
        // toast that confirms a state change AND deep-links into the
        // relevant settings or surface ("Invocation enabled" → "Open
        // Settings").
        if (opts.action && typeof opts.action.onClick === 'function') {
            node.appendChild(el('button', {
                className: 'bowire-toast-undo',
                textContent: opts.action.label || 'Open',
                onClick: function (e) {
                    e.stopPropagation();
                    opts.action.onClick();
                    dismissToast(node);
                }
            }));
        }

        node.appendChild(el('button', {
            className: 'bowire-toast-close',
            innerHTML: svgIcon('close'),
            'aria-label': t('common.dismiss'),
            onClick: function (e) { e.stopPropagation(); dismissToast(node); }
        }));

        container.appendChild(node);
        var duration = opts.duration !== undefined ? opts.duration : 4000;
        if (duration > 0) {
            node._timeout = setTimeout(function () { dismissToast(node); }, duration);
        }
        return node;
    }

    // Expose the toast helper to extension bundles that load outside
    // the core IIFE (Kuestenlogik.Bowire.Map et al.). Without this
    // the map widget's "Copy path" dblclick has no way to surface
    // success/failure feedback to the operator — and we want the
    // same friendly shape every in-core dblclick already gives.
    if (typeof window !== 'undefined' && !window.bowireToast) {
        window.bowireToast = toast;
    }

    function dismissToast(node) {
        if (node._dismissed) return;
        node._dismissed = true;
        if (node._timeout) clearTimeout(node._timeout);
        node.classList.add('bowire-toast-out');
        setTimeout(function () { node.remove(); }, 200);
    }

    // Custom confirm dialog — replaces native confirm().
    // message: string, onConfirm: function, options: { title, danger, confirmText, cancelText }
    function bowireConfirm(message, onConfirm, options) {
        // Polymorphic shape:
        //   bowireConfirm(msg, fn, opts)              — legacy callback style.
        //   bowireConfirm(msg, opts) → Promise<bool>  — modern style; arg2
        //                                                is the options
        //                                                object + caller
        //                                                .then()s the result.
        // Detect by sniffing arg2 — function means callback path; object
        // means options-only Promise path. Operator-reported bug:
        // 'deleting a source (in the test a url) doesn't work.' Root
        // cause was a
        // caller in render-main.js using the Promise shape against the
        // callback API — clicking Remove silently TypeError'd inside
        // .then() because the return value was undefined.
        if (onConfirm && typeof onConfirm === 'object' && options === undefined) {
            options = onConfirm;
            onConfirm = null;
        }
        var opts = options || {};
        var existing = document.querySelector('.bowire-confirm-overlay');
        if (existing) existing.remove();

        var resolveFn = null;
        var promise = new Promise(function (resolve) { resolveFn = resolve; });

        function settle(ok) {
            overlay.remove();
            try {
                if (ok && typeof onConfirm === 'function') onConfirm();
            } catch (e) { console.warn('[bowireConfirm] onConfirm failed', e); }
            if (resolveFn) resolveFn(!!ok);
        }

        var confirmBtn = el('button', {
            className: 'bowire-confirm-btn' + (opts.danger ? ' danger' : ''),
            textContent: opts.confirmText || t('common.confirm'),
            'aria-label': opts.confirmText || t('common.confirm'),
            onClick: function () { settle(true); }
        });
        var cancelBtn = el('button', {
            className: 'bowire-confirm-btn cancel',
            textContent: opts.cancelText || t('common.cancel'),
            'aria-label': t('common.cancel'),
            onClick: function () { settle(false); }
        });

        var dialog = el('div', {
            className: 'bowire-confirm-dialog',
            role: 'alertdialog',
            'aria-modal': 'true',
            'aria-labelledby': 'bowire-confirm-title'
        },
            opts.title ? el('div', { id: 'bowire-confirm-title', className: 'bowire-confirm-title', textContent: opts.title }) : null,
            el('div', { className: 'bowire-confirm-message', textContent: message }),
            el('div', { className: 'bowire-confirm-actions' }, cancelBtn, confirmBtn)
        );

        var overlay = el('div', {
            className: 'bowire-confirm-overlay',
            onClick: function (e) { if (e.target === overlay) settle(false); }
        }, dialog);

        document.body.appendChild(overlay);
        // Focus the confirm button so Enter activates it
        confirmBtn.focus();
        // Esc to close
        overlay.addEventListener('keydown', function (e) {
            if (e.key === 'Escape') { settle(false); }
        });
        return promise;
    }

    // In-app prompt dialog — mirrors bowireConfirm's shape + theme
    // so callers don't reach for browser-native window.prompt(),
    // which doesn't match Bowire's theme and isn't available at
    // all under some embedded hosts. Resolves the promise with the
    // entered string (trimmed) or null when the operator cancels.
    function bowirePrompt(message, options) {
        var opts = options || {};
        return new Promise(function (resolve) {
            var existing = document.querySelector('.bowire-confirm-overlay');
            if (existing) existing.remove();

            var input = el('input', {
                type: 'text',
                className: 'bowire-prompt-input',
                value: opts.defaultValue || '',
                placeholder: opts.placeholder || '',
                'aria-label': message,
                // #152 v3 — opt out of the vars-chip overlay + the
                // vars-autocomplete dropdown. bowirePrompt is meta-
                // UI (collects a name / URL / id); without this the
                // chip-overlay's color:transparent rule was hiding
                // the typed text and the operator saw only what the
                // overlay had rendered.
                'data-bowire-no-vars-chip': '1',
                'data-bowire-no-vars-ac': '1',
            });

            function commit() {
                var val = String(input.value || '').trim();
                // opts.validator(value) → falsy (null/undefined/empty) means
                // accept; a string return is treated as the rejection reason.
                // The dialog stays open, the input flashes red, and the
                // caller's toast (if any) tells the operator what went
                // wrong. Pattern mirrors the workspace create dialog's
                // duplicate-name handling.
                if (typeof opts.validator === 'function') {
                    var err = opts.validator(val);
                    if (err) {
                        input.focus();
                        input.classList.add('bowire-prompt-input-error');
                        setTimeout(function () {
                            input.classList.remove('bowire-prompt-input-error');
                        }, 600);
                        return;
                    }
                }
                overlay.remove();
                resolve(val || null);
            }

            var confirmBtn = el('button', {
                className: 'bowire-confirm-btn' + (opts.danger ? ' danger' : ''),
                textContent: opts.confirmText || 'OK',
                'aria-label': opts.confirmText || 'OK',
                onClick: commit,
            });
            var cancelBtn = el('button', {
                className: 'bowire-confirm-btn cancel',
                textContent: opts.cancelText || 'Cancel',
                'aria-label': t('common.cancel'),
                onClick: function () { overlay.remove(); resolve(null); },
            });

            input.addEventListener('keydown', function (e) {
                if (e.key === 'Enter') { e.preventDefault(); commit(); }
                else if (e.key === 'Escape') { e.preventDefault(); overlay.remove(); resolve(null); }
            });

            var dialog = el('div', {
                className: 'bowire-confirm-dialog bowire-prompt-dialog',
                role: 'dialog',
                'aria-modal': 'true',
                'aria-labelledby': 'bowire-prompt-title'
            },
                opts.title ? el('div', { id: 'bowire-prompt-title', className: 'bowire-confirm-title', textContent: opts.title }) : null,
                el('div', { className: 'bowire-confirm-message', textContent: message }),
                input,
                el('div', { className: 'bowire-confirm-actions' }, cancelBtn, confirmBtn)
            );

            var overlay = el('div', {
                className: 'bowire-confirm-overlay',
                onClick: function (e) { if (e.target === overlay) { overlay.remove(); resolve(null); } }
            }, dialog);
            document.body.appendChild(overlay);
            // Focus the input + select existing text so the operator
            // can replace it with one keystroke.
            setTimeout(function () { input.focus(); input.select(); }, 0);
        });
    }

    // #669 — the ask for a star and a watch, where someone is using
    // Bowire. A plain link and nothing else: no count fetched from GitHub,
    // no request until the reader clicks — outbound calls stay opt-in.
    // Watching is asked for in the same breath as starring: a watcher hears
    // about every release.
    var BOWIRE_REPO_URL = 'https://github.com/Kuestenlogik/Bowire';

    function renderStarAsk(variant) {
        var link = el('a', {
            className: 'bowire-star-ask-link',
            href: BOWIRE_REPO_URL,
            target: '_blank',
            rel: 'noopener noreferrer'
        });
        link.appendChild(el('span', { className: 'bowire-star-ask-icon', innerHTML: svgIcon('star'), 'aria-hidden': 'true' }));
        link.appendChild(document.createTextNode(t('starAsk.link')));
        return el('div', { className: 'bowire-star-ask bowire-star-ask-' + (variant || 'inline') },
            el('span', { className: 'bowire-star-ask-text', textContent: t('starAsk.text') }),
            link);
    }

    function svgIcon(name) {
        const icons = {
            search: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><circle cx="11" cy="11" r="8"/><path d="M21 21l-4.35-4.35"/></svg>',
            // #1212 — focus mode: corners out to enter, corners in to leave.
            focus: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M4 9V4h5M20 9V4h-5M20 15v5h-5M4 15v5h5"/></svg>',
            focusExit: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M9 4v5H4M15 4v5h5M15 20v-5h5M9 20v-5H4"/></svg>',
            chevron: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M9 18l6-6-6-6"/></svg>',
            sidebar: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><rect x="3" y="3" width="18" height="18" rx="2"/><path d="M9 3v18"/></svg>',
            play: '<svg viewBox="0 0 24 24" fill="currentColor"><path d="M8 5v14l11-7z"/></svg>',
            // Heartbeat glyph — the Monitoring rail (#102).
            pulse: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M3 12h4l3-8 4 16 3-8h4"/></svg>',
            stop: '<svg viewBox="0 0 24 24" fill="currentColor"><rect x="6" y="6" width="12" height="12" rx="1"/></svg>',
            copy: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 01-2-2V4a2 2 0 012-2h9a2 2 0 012 2v1"/></svg>',
            // Arrow into a tray — the canonical "save to disk" glyph. Paired
            // with `upload` above, which points the other way.
            download: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3v12"/><path d="M7 10l5 5 5-5"/><path d="M4 21h16"/></svg>',
            // Chevrons apart / together — the same pair VS Code and GitHub
            // use for expand-all / collapse-all on a tree. Direction is the
            // whole message, so they must stay mirror images of each other.
            expandAll: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M7 9l5-5 5 5"/><path d="M7 15l5 5 5-5"/></svg>',
            collapseAll: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M7 4l5 5 5-5"/><path d="M7 20l5-5 5 5"/></svg>',
            // Pin glyph — used on the console auto-scroll toggle.
            // Active state ("pinned to tail") flips the colour via
            // the .is-on CSS class on the wrapping button.
            pin: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 17v5"/><path d="M9 10.76V6a2 2 0 0 1 2-2h2a2 2 0 0 1 2 2v4.76l2 4.24H7l2-4.24Z"/></svg>',
            sun: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><circle cx="12" cy="12" r="5"/><path d="M12 1v2M12 21v2M4.22 4.22l1.42 1.42M18.36 18.36l1.42 1.42M1 12h2M21 12h2M4.22 19.78l1.42-1.42M18.36 5.64l1.42-1.42"/></svg>',
            moon: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M21 12.79A9 9 0 1111.21 3 7 7 0 0021 12.79z"/></svg>',
            clock: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><circle cx="12" cy="12" r="10"/><path d="M12 6v6l4 2"/></svg>',
            calendar: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><rect x="3" y="4" width="18" height="18" rx="2" ry="2"/><line x1="16" y1="2" x2="16" y2="6"/><line x1="8" y1="2" x2="8" y2="6"/><line x1="3" y1="10" x2="21" y2="10"/></svg>',
            sortAlpha: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M6 4v16M6 4l-3 3M6 4l3 3"/><path d="M13 6h7M13 12h5M13 18h3"/></svg>',
            connect: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M15 7h3a5 5 0 010 10h-3M9 17H6a5 5 0 010-10h3"/><line x1="8" y1="12" x2="16" y2="12"/></svg>',
            disconnect: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M15 7h3a5 5 0 010 10h-3M9 17H6a5 5 0 010-10h3"/><line x1="8" y1="12" x2="16" y2="12" stroke-dasharray="2 2"/></svg>',
            send: '<svg viewBox="0 0 24 24" fill="currentColor"><path d="M2.01 21L23 12 2.01 3 2 10l15 2-15 2z"/></svg>',
            // RSS / broadcast / signal — used on Subscribe buttons so
            // the operator sees a glyph that says "I'm opening a
            // long-lived feed" instead of the unary Play triangle.
            // Two arcs + dot, the canonical RSS waveform.
            subscribe: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M4 11a9 9 0 0 1 9 9"/><path d="M4 4a16 16 0 0 1 16 16"/><circle cx="5" cy="19" r="1.5" fill="currentColor"/></svg>',
            replay: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M1 4v6h6"/><path d="M3.51 15a9 9 0 102.13-9.36L1 10"/></svg>',
            // Recording rail-mode icon — film camera (svgrepo 513400).
            // Used by the activity rail + any "go to Recordings" entry
            // point. A single recording row uses the filmstrip glyph
            // (below) so the rail-vs-individual-recording distinction
            // reads at a glance.
            recording: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"><path d="M17 9.50019L17.6584 9.17101C19.6042 8.19807 20.5772 7.7116 21.2886 8.15127C22 8.59094 22 9.67872 22 11.8543V12.1461C22 14.3217 22 15.4094 21.2886 15.8491C20.5772 16.2888 19.6042 15.8023 17.6584 14.8294L17 14.5002V9.50019Z"/><path d="M13.5607 7.43934C14.1464 8.02513 14.1464 8.97487 13.5607 9.56066C12.9749 10.1464 12.0251 10.1464 11.4393 9.56066C10.8536 8.97487 10.8536 8.02513 11.4393 7.43934C12.0251 6.85355 12.9749 6.85355 13.5607 7.43934Z"/><path d="M2 11.5C2 8.21252 2 6.56878 2.90796 5.46243C3.07418 5.25989 3.25989 5.07418 3.46243 4.90796C4.56878 4 6.21252 4 9.5 4C12.7875 4 14.4312 4 15.5376 4.90796C15.7401 5.07418 15.9258 5.25989 16.092 5.46243C17 6.56878 17 8.21252 17 11.5V12.5C17 15.7875 17 17.4312 16.092 18.5376C15.9258 18.7401 15.7401 18.9258 15.5376 19.092C14.4312 20 12.7875 20 9.5 20C6.21252 20 4.56878 20 3.46243 19.092C3.25989 18.9258 3.07418 18.7401 2.90796 18.5376C2 17.4312 2 15.7875 2 12.5V11.5Z"/></svg>',
            // Individual-recording glyph — rounded-square film reel
            // with the perforation strip across the top + a play-
            // triangle centred below. Reads as "a single playable
            // recording" so a row in the workspace tree / omnibox /
            // detail header doesn't repeat the rail-mode camera.
            // stroke recoloured to currentColor.
            filmstrip: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" xmlns="http://www.w3.org/2000/svg"><path d="M2 12C2 7.28595 2 4.92893 3.46447 3.46447C4.92893 2 7.28595 2 12 2C16.714 2 19.0711 2 20.5355 3.46447C22 4.92893 22 7.28595 22 12C22 16.714 22 19.0711 20.5355 20.5355C19.0711 22 16.714 22 12 22C7.28595 22 4.92893 22 3.46447 20.5355C2 19.0711 2 16.714 2 12Z"/><path d="M21.5 8H2.5"/><path d="M10.5 2.5L7 8"/><path d="M17 2.5L13.5 8"/><path d="M15 14.5C15 13.8666 14.338 13.4395 13.014 12.5852C11.6719 11.7193 11.0008 11.2863 10.5004 11.6042C10 11.9221 10 12.7814 10 14.5C10 16.2186 10 17.0779 10.5004 17.3958C11.0008 17.7137 11.6719 17.2807 13.014 16.4148C14.338 15.5605 15 15.1334 15 14.5Z"/></svg>',
            console: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polyline points="4 17 10 11 4 5"/><line x1="12" y1="19" x2="20" y2="19"/></svg>',
            // #133 — activity-rail icons. Lucide-style line work to
            // match the rest of the topbar / drawer toggles.
            compass: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><polygon points="16.24 7.76 14.12 14.12 7.76 16.24 9.88 9.88 16.24 7.76"/></svg>',
            house: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 10.5 12 3l9 7.5"/><path d="M5 9.5V21h14V9.5"/><path d="M10 21v-6h4v6"/></svg>',
            folder: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z"/></svg>',
            trash: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polyline points="3 6 5 6 21 6"/><path d="M19 6l-1 14a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2L5 6"/><path d="M10 11v6M14 11v6"/><path d="M9 6V4a1 1 0 0 1 1-1h4a1 1 0 0 1 1 1v2"/></svg>',
            briefcase: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="2" y="7" width="20" height="14" rx="2"/><path d="M16 21V5a2 2 0 0 0-2-2h-4a2 2 0 0 0-2 2v16"/></svg>',
            // Lucide-style "boxes" — three stacked / overlapping
            // cubes. Used as the Workspaces glyph (rail mode, palette
            // lane, first-run landing card). Reads as "multiple
            // project containers in one place", which is exactly what
            // the Workspaces rail manages.
            boxes: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M2.97 12.92A2 2 0 0 0 2 14.63v3.24a2 2 0 0 0 .97 1.71l3 1.8a2 2 0 0 0 2.06 0L12 19v-5.5l-5-3-4.03 2.42z"/><polyline points="7 16.5 7 19.5"/><polyline points="2 14.5 7 17.5 12 14.5"/><path d="M12 5v8l4 2.5"/><path d="M16 9v8l4 2.5"/><path d="M12 13.5l4-2.5 4 2.5"/><path d="M16 11V6L12 3.5 8 6v5"/></svg>',
            plug: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M9 2v6M15 2v6M5 8h14v3a7 7 0 0 1-14 0V8zM12 18v4"/></svg>',
            // Broken / disconnected plug — two halves of the same plug
            // glyph drifting apart. Used on the per-URL connection
            // toggle in the discover tree when the URL is offline. Fill
            // (not stroke) shape with currentColor so the same colour
            // logic that drives the connected plug applies here.
            plugOff: '<svg viewBox="0 0 28 28" fill="currentColor"><path d="M22.7399 6.32717C24.3781 8.48282 24.2132 11.571 22.2453 13.5389L20.3007 15.4835C20.0078 15.7764 19.533 15.7764 19.2401 15.4835L12.5226 8.76595C12.2297 8.47306 12.2297 7.99818 12.5226 7.70529L14.4671 5.76075C16.4352 3.79268 19.5237 3.62792 21.6793 5.26646L24.7238 2.22166C25.0167 1.92875 25.4916 1.92873 25.7845 2.22161C26.0774 2.51449 26.0774 2.98936 25.7845 3.28227L22.7399 6.32717ZM19.7704 13.8925L21.1846 12.4783C22.7467 10.9162 22.7467 8.3835 21.1846 6.82141C19.6225 5.25931 17.0899 5.25931 15.5278 6.82141L14.1135 8.23562L19.7704 13.8925Z"/><path d="M12.7778 11.215C13.0707 11.5079 13.0707 11.9828 12.7778 12.2757L10.6514 14.402L13.5982 17.3489L15.7238 15.2234C16.0167 14.9305 16.4916 14.9305 16.7844 15.2234C17.0773 15.5163 17.0773 15.9912 16.7844 16.284L14.6589 18.4095L15.4858 19.2364C15.7787 19.5293 15.7787 20.0042 15.4858 20.2971L13.5412 22.2416C11.5732 24.2096 8.48484 24.3745 6.32918 22.7361L3.28475 25.7808C2.99187 26.0737 2.517 26.0737 2.22409 25.7808C1.93118 25.488 1.93116 25.0131 2.22404 24.7202L5.26853 21.6754C3.63025 19.5197 3.79509 16.4314 5.76306 14.4635L7.7076 12.5189C8.0005 12.226 8.47537 12.226 8.76826 12.5189L9.59072 13.3414L11.7172 11.215C12.0101 10.9221 12.485 10.9221 12.7778 11.215ZM6.83028 21.1875C8.3929 22.7431 10.9207 22.7409 12.4806 21.181L13.8948 19.7668L8.23793 14.1099L6.82372 15.5241C5.26383 17.084 5.26163 19.6117 6.81709 21.1743L6.82366 21.1808L6.83028 21.1875Z"/></svg>',
            history: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 12a9 9 0 1 0 3-6.7"/><polyline points="3 4 3 9 8 9"/><polyline points="12 7 12 12 15 14"/></svg>',
            // #296 — Undo / Redo glyphs for the topbar history group.
            // Lucide-style curved arrow heads (left-pointing for undo,
            // right-pointing for redo). Mirrored pair so the visual
            // direction matches the action; both share the same
            // stroke-width / cap as the surrounding theme-toggle-btn
            // chrome so they read at 14 px next to Search / Settings.
            // Operator-supplied undo glyph (SVGRepo "undo-arrow"):
            // open arc with a chevron-style arrowhead pointing left,
            // filled style. Reads clearly at 14 px. Redo is the same
            // shape mirrored horizontally via a g/transform wrapper —
            // no need for a second hand-tuned path. Operator feedback:
            // 'the undo/redo arrows are not right (full circle with an
            // arrow, but the circle should be open)'.
            undo: '<svg viewBox="0 0 24 24" fill="currentColor"><path fill-rule="evenodd" clip-rule="evenodd" d="M7.53033 3.46967C7.82322 3.76256 7.82322 4.23744 7.53033 4.53033L5.81066 6.25H15C18.1756 6.25 20.75 8.82436 20.75 12C20.75 15.1756 18.1756 17.75 15 17.75H8.00001C7.58579 17.75 7.25001 17.4142 7.25001 17C7.25001 16.5858 7.58579 16.25 8.00001 16.25H15C17.3472 16.25 19.25 14.3472 19.25 12C19.25 9.65279 17.3472 7.75 15 7.75H5.81066L7.53033 9.46967C7.82322 9.76256 7.82322 10.2374 7.53033 10.5303C7.23744 10.8232 6.76256 10.8232 6.46967 10.5303L3.46967 7.53033C3.17678 7.23744 3.17678 6.76256 3.46967 6.46967L6.46967 3.46967C6.76256 3.17678 7.23744 3.17678 7.53033 3.46967Z"/></svg>',
            redo: '<svg viewBox="0 0 24 24" fill="currentColor"><path fill-rule="evenodd" clip-rule="evenodd" d="M16.4697 3.46967C16.7626 3.17678 17.2374 3.17678 17.5303 3.46967L20.5303 6.46967C20.8232 6.76256 20.8232 7.23744 20.5303 7.53033L17.5303 10.5303C17.2374 10.8232 16.7626 10.8232 16.4697 10.5303C16.1768 10.2374 16.1768 9.76256 16.4697 9.46967L18.1893 7.75H9.00001C6.6528 7.75 4.75 9.65279 4.75 12C4.75 14.3472 6.65279 16.25 9 16.25H16C16.4142 16.25 16.75 16.5858 16.75 17C16.75 17.4142 16.4142 17.75 16 17.75H9C5.82436 17.75 3.25 15.1756 3.25 12C3.25 8.82436 5.82437 6.25 9.00001 6.25H18.1893L16.4697 4.53033C16.1768 4.23744 16.1768 3.76256 16.4697 3.46967Z"/></svg>',
            // #135 split-mode toggle icons. Side-by-side pictogram for
            // horizontal mode, stacked pictogram for vertical mode.
            splitHorizontal: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="4" width="18" height="16" rx="1"/><line x1="12" y1="4" x2="12" y2="20"/></svg>',
            splitVertical: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="4" width="18" height="16" rx="1"/><line x1="3" y1="12" x2="21" y2="12"/></svg>',
            // #251 — Shelf. A shelf board with two things resting on it,
            // which is literally what the surface is. Reads at 16 px
            // because the board is one strong horizontal.
            shelf: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><line x1="3" y1="14" x2="21" y2="14"/><rect x="6" y="7" width="5" height="7" rx="1"/><rect x="14" y="9" width="4" height="5" rx="1"/><path d="M5 14v3M19 14v3"/></svg>',
            // #250 — Auto. The frame with BOTH dividers dashed: the split
            // exists, the workbench picks which way at render time.
            splitAuto: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="4" width="18" height="16" rx="1"/><line x1="12" y1="4" x2="12" y2="20" stroke-dasharray="3 2"/><line x1="3" y1="12" x2="21" y2="12" stroke-dasharray="3 2"/></svg>',
            beaker: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M9 3v6l-5 9a2 2 0 0 0 1.7 3h12.6a2 2 0 0 0 1.7-3l-5-9V3"/><line x1="8" y1="3" x2="16" y2="3"/></svg>',
            server: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="2" y="2" width="20" height="8" rx="2"/><rect x="2" y="14" width="20" height="8" rx="2"/><line x1="6" y1="6" x2="6.01" y2="6"/><line x1="6" y1="18" x2="6.01" y2="18"/></svg>',
            chart: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><line x1="18" y1="20" x2="18" y2="10"/><line x1="12" y1="20" x2="12" y2="4"/><line x1="6" y1="20" x2="6" y2="14"/></svg>',
            lightning: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polygon points="13 2 3 14 12 14 11 22 21 10 12 10 13 2"/></svg>',
            // Lucide-style rocket — nose-cone + body + window + side
            // fins + exhaust flame at the bottom. Used by Home's
            // Start band to read as "launch / kick off" instead of
            // the generic '+' add icon.
            rocket: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M4.5 16.5c-1.5 1.26-2 5-2 5s3.74-.5 5-2c.71-.84.7-2.13-.09-2.91a2.18 2.18 0 0 0-2.91-.09z"/><path d="M12 15l-3-3a22 22 0 0 1 2-3.95A12.88 12.88 0 0 1 22 2c0 2.72-.78 7.5-6 11a22.35 22.35 0 0 1-4 2z"/><path d="M9 12H4s.55-3.03 2-4c1.62-1.08 5 0 5 0"/><path d="M12 15v5s3.03-.55 4-2c1.08-1.62 0-5 0-5"/></svg>',
            feather: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M20.24 12.24a6 6 0 0 0-8.49-8.49L5 10.5V19h8.5z"/><line x1="16" x2="2" y1="8" y2="22"/><line x1="17.5" x2="9" y1="15" y2="15"/></svg>',
            // Branching node tree — SVGRepo. Root circle on the left, two
            // branches with terminal circles on the right; reads clearly
            // as 'workflow / branch' at small sizes. Same key as before so
            // the Flows rail, the env-list Flows entry, and render-main's
            // graphql/jsonrpc protocol-icon fallbacks all pick up the
            // refresh in one shot.
            flow: '<svg viewBox="0 0 24 24" fill="currentColor"><path fill-rule="evenodd" clip-rule="evenodd" d="M7 5C7 4.44772 7.44772 4 8 4C8.55228 4 9 4.44772 9 5C9 5.55228 8.55228 6 8 6C7.44772 6 7 5.55228 7 5ZM9 7.82929C10.1652 7.41746 11 6.30622 11 5C11 3.34315 9.65685 2 8 2C6.34315 2 5 3.34315 5 5C5 6.30622 5.83481 7.41746 7 7.82929V9V16C7 18.2091 8.79086 20 11 20H14.1707C14.5825 21.1652 15.6938 22 17 22C18.6569 22 20 20.6569 20 19C20 17.3431 18.6569 16 17 16C15.6938 16 14.5825 16.8348 14.1707 18H11C9.89543 18 9 17.1046 9 16V12.4649C9.58835 12.8052 10.2714 13 11 13H14.1707C14.5825 14.1652 15.6938 15 17 15C18.6569 15 20 13.6569 20 12C20 10.3431 18.6569 9 17 9C15.6938 9 14.5825 9.83481 14.1707 11H11C9.89543 11 9 10.1046 9 9V7.82929ZM16 12C16 12.5523 16.4477 13 17 13C17.5523 13 18 12.5523 18 12C18 11.4477 17.5523 11 17 11C16.4477 11 16 11.4477 16 12ZM16 19C16 19.5523 16.4477 20 17 20C17.5523 20 18 19.5523 18 19C18 18.4477 17.5523 18 17 18C16.4477 18 16 18.4477 16 19Z"/></svg>',
            repeat: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><polyline points="17 1 21 5 17 9"/><path d="M3 11V9a4 4 0 014-4h14"/><polyline points="7 23 3 19 7 15"/><path d="M21 13v2a4 4 0 01-4 4H3"/></svg>',
            lock: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><rect x="3" y="11" width="18" height="11" rx="2" ry="2"/><path d="M7 11V7a5 5 0 0110 0v4"/></svg>',
            // Curly-braces `{ }` — used as the Variables-tab glyph.
            // Brace strokes read at small sizes (better than a generic
            // list icon, which would compete with the actual table
            // rows underneath).
            braces: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M8 3H7a2 2 0 0 0-2 2v5a2 2 0 0 1-2 2 2 2 0 0 1 2 2v5c0 1.1.9 2 2 2h1"/><path d="M16 21h1a2 2 0 0 0 2-2v-5c0-1.1.9-2 2-2a2 2 0 0 1-2-2V5a2 2 0 0 0-2-2h-1"/></svg>',
            // Key — used as the Secrets-tab glyph. API keys / tokens
            // sit conceptually in the same family as the lock icon
            // (auth), but read as "the thing the lock takes" so the
            // two stay visually distinct in the tab strip.
            key: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="7.5" cy="15.5" r="3.5"/><path d="M10 13l8.5-8.5"/><path d="M16 7l3 3"/></svg>',
            // Two overlapping circles + connecting line — Compare tab
            // glyph. Reads as "two things contrasted" (Lucide's
            // git-compare idiom) without needing a git-specific shape.
            diff: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="5" cy="6" r="3"/><path d="M5 9v6a3 3 0 0 0 3 3h3"/><polyline points="10 14 7 17 10 20"/><circle cx="19" cy="18" r="3"/><path d="M19 15V9a3 3 0 0 0-3-3h-3"/><polyline points="14 10 17 7 14 4"/></svg>',
            star: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><polygon points="12 2 15.09 8.26 22 9.27 17 14.14 18.18 21.02 12 17.77 5.82 21.02 7 14.14 2 9.27 8.91 8.26 12 2"/></svg>',
            starFilled: '<svg viewBox="0 0 24 24" fill="currentColor" stroke="currentColor" stroke-width="1"><polygon points="12 2 15.09 8.26 22 9.27 17 14.14 18.18 21.02 12 17.77 5.82 21.02 7 14.14 2 9.27 8.91 8.26 12 2"/></svg>',
            // #292 redux — outer circle dropped: the topbar's other
            // glyphs (search, settings, theme, bot, compass…) are all
            // open-shape Lucide-style strokes, so wrapping these in a
            // circle made them read as "button inside a button" and
            // collapsed contrast at 16 px. Now just the `i` and `?`
            // glyphs, scaled to fill the viewbox so they stay
            // recognisable at the same size as their neighbours.
            // Circle-i (SVGRepo) — classic info-circle: stem + dot
            // inside a clean ring. Reads as 'info' immediately at
            // every size. Replaces both the prior two-stroke 'i' and
            // the brief italic-i experiment.
            // Operator-supplied SVGRepo info glyph: stroke circle + i
            // (vertical bar + dot). Lighter / cleaner than the prior
            // filled-disc variant — reads better at 14 px next to the
            // help glyph it sits beside in the topbar.
            // Stroke width bumped 1.5 → 2 + circle radius 10 → 11 so
            // the info glyph fills the viewbox to roughly the same
            // optical density as the filled help life-ring next to it.
            // Operator feedback: 'the info button has a smaller
            // symbol than the others in the top bar (the info i with
            // a circle looks smaller than, for example, the help
            // symbol).'
            info: '<svg viewBox="0 0 24 24" fill="none"><circle cx="12" cy="12" r="11" stroke="currentColor" stroke-width="2"/><path d="M12 17V11" stroke="currentColor" stroke-width="2" stroke-linecap="round"/><circle cx="1" cy="1" r="1.25" transform="matrix(1 0 0 -1 11 9)" fill="currentColor"/></svg>',
            // Life-ring (SVGRepo) — topbar help button. Operator picked
            // the rescue-ring shape over the question-mark; reads as
            // 'help / rescue' rather than 'unclear'. The old
            // question-mark glyph stays available under 'helpQuestion'
            // for inline hints (where '?' still reads cleanly).
            help: '<svg viewBox="0 0 32 32" fill="currentColor"><path d="M0 16q0 0.832 0.128 2.016 0.032 0.16 0.096 0.48 0.128 0.832 0.32 1.6 0.032 0.064 0.032 0.16t0.064 0.128q0.544 1.984 1.6 3.744 2.080 3.552 5.664 5.664 1.728 1.024 3.712 1.6 0.064 0 0.16 0.032t0.128 0.032q0.704 0.192 1.632 0.352 0.064 0.032 0.224 0.032t0.256 0.032q0.96 0.128 1.984 0.128t2.016-0.128q0.064 0 0.224-0.032t0.224-0.032q0.928-0.16 1.632-0.352 0.032 0 0.128-0.032t0.16-0.032q1.952-0.544 3.712-1.6 3.584-2.112 5.664-5.664 1.056-1.76 1.632-3.744 0-0.032 0.032-0.128t0.032-0.16q0.192-0.704 0.352-1.6 0-0.096 0.032-0.256t0.032-0.224q0.128-0.992 0.128-2.016t-0.128-1.984q0-0.096-0.032-0.224t-0.032-0.256q-0.16-0.928-0.352-1.632-0.032-0.032-0.032-0.128t-0.032-0.128q-0.576-1.952-1.632-3.744-2.080-3.552-5.664-5.664-1.76-1.056-3.712-1.6-0.064-0.032-0.16-0.032t-0.128-0.064q-0.704-0.16-1.632-0.32-0.064-0.032-0.224-0.064t-0.224 0q-0.992-0.16-2.016-0.16t-1.984 0.16q-0.096 0-0.256 0t-0.224 0.064q-0.928 0.16-1.632 0.32-0.032 0.032-0.128 0.064t-0.16 0.032q-1.984 0.544-3.712 1.6-3.584 2.112-5.664 5.664-1.056 1.792-1.6 3.744-0.032 0.032-0.064 0.128t-0.032 0.128q-0.192 0.8-0.32 1.632-0.064 0.32-0.096 0.48-0.128 1.184-0.128 1.984zM2.016 16q0-3.424 1.728-6.592l2.976 2.976q-0.704 1.824-0.704 3.616t0.704 3.648l-2.976 2.976q-1.728-3.168-1.728-6.624zM8 16q0-0.608 0.128-1.216 0.032-0.288 0.16-0.832 0.544-2.080 2.080-3.584t3.584-2.048q0.288-0.096 0.8-0.192 0.672-0.128 1.248-0.128 0.608 0 1.248 0.128 0.512 0.096 0.8 0.192 2.080 0.544 3.584 2.048t2.080 3.584q0.064 0.288 0.16 0.8 0.128 0.672 0.128 1.248t-0.128 1.248q-0.096 0.544-0.16 0.8-0.544 2.080-2.080 3.616t-3.584 2.048q-0.544 0.128-0.8 0.16-0.64 0.128-1.248 0.128-0.576 0-1.248-0.128-0.256-0.032-0.8-0.16-2.080-0.544-3.584-2.048t-2.080-3.616q-0.128-0.512-0.16-0.8-0.128-0.672-0.128-1.248zM9.408 28.288l2.944-2.976q1.824 0.704 3.648 0.704 1.856 0 3.648-0.736l2.976 3.008q-3.2 1.728-6.624 1.728t-6.592-1.728zM9.408 3.744q3.168-1.728 6.592-1.728t6.624 1.728l-2.976 2.976q-1.824-0.704-3.648-0.704t-3.648 0.704zM25.312 19.648q0.704-1.824 0.704-3.648t-0.704-3.616l2.944-2.976q1.76 3.168 1.76 6.592t-1.76 6.624z"/></svg>',
            helpQuestion: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><path d="M8 8a4 4 0 0 1 7.7 1.5c0 2.5-3.7 3.5-3.7 6"/><line x1="12" y1="20" x2="12.01" y2="20"/></svg>',
            // Lucide-style external-link — square with a NE-pointing
            // arrow breaking out of the corner. Used by the Help rail's
            // "Open in new tab" affordance (#324) so a multi-monitor
            // operator can pop the active topic into a standalone tab
            // while the workbench keeps doing its job.
            externalLink: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6"/><polyline points="15 3 21 3 21 9"/><line x1="10" y1="14" x2="21" y2="3"/></svg>',
            upload: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M21 15v4a2 2 0 01-2 2H5a2 2 0 01-2-2v-4"/><polyline points="17 8 12 3 7 8"/><line x1="12" y1="3" x2="12" y2="15"/></svg>',
            globe: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><circle cx="12" cy="12" r="10"/><line x1="2" y1="12" x2="22" y2="12"/><path d="M12 2a15.3 15.3 0 014 10 15.3 15.3 0 01-4 10 15.3 15.3 0 01-4-10 15.3 15.3 0 014-10z"/></svg>',
            // Operator-supplied SVGRepo traffic-light glyph for the
            // unified Traffic rail (#315). Outline-style 3-bulb signal
            // head with side arms + transparent bulbs — reads cleaner
            // than the earlier solid-body variant at the rail icon
            // size. Visually distinct from the 'globe' the old
            // Intercepted rail inherited.
            trafficLight: '<svg viewBox="0 0 32 32" fill="currentColor"><path d="M 10 4 L 10 7 L 7 7 L 7 8 C 7 9.886719 7.746094 11.207031 8.625 11.96875 C 9.066406 12.351563 9.535156 12.625 9.9375 12.78125 C 9.960938 12.789063 9.976563 12.773438 10 12.78125 L 10 13 L 7 13 L 7 14 C 7 15.886719 7.746094 17.207031 8.625 17.96875 C 9.066406 18.351563 9.535156 18.625 9.9375 18.78125 C 9.960938 18.789063 9.976563 18.773438 10 18.78125 L 10 19 L 7 19 L 7 20 C 7 21.886719 7.746094 23.207031 8.625 23.96875 C 9.066406 24.351563 9.535156 24.625 9.9375 24.78125 C 9.960938 24.789063 9.976563 24.773438 10 24.78125 L 10 28 L 22 28 L 22 24.78125 C 22.023438 24.773438 22.039063 24.789063 22.0625 24.78125 C 22.464844 24.625 22.933594 24.351563 23.375 23.96875 C 24.253906 23.207031 25 21.886719 25 20 L 25 19 L 22 19 L 22 18.78125 C 22.023438 18.773438 22.039063 18.789063 22.0625 18.78125 C 22.464844 18.625 22.933594 18.351563 23.375 17.96875 C 24.253906 17.207031 25 15.886719 25 14 L 25 13 L 22 13 L 22 12.78125 C 22.023438 12.773438 22.039063 12.789063 22.0625 12.78125 C 22.464844 12.625 22.933594 12.351563 23.375 11.96875 C 24.253906 11.207031 25 9.886719 25 8 L 25 7 L 22 7 L 22 4 Z M 12 6 L 20 6 L 20 9 L 22.8125 9 C 22.640625 9.671875 22.394531 10.183594 22.0625 10.46875 C 21.820313 10.679688 21.554688 10.824219 21.34375 10.90625 C 21.132813 10.988281 20.917969 11 21 11 L 20 11 L 20 15 L 22.8125 15 C 22.640625 15.671875 22.394531 16.183594 22.0625 16.46875 C 21.820313 16.679688 21.554688 16.824219 21.34375 16.90625 C 21.132813 16.988281 20.917969 17 21 17 L 20 17 L 20 21 L 22.8125 21 C 22.640625 21.671875 22.394531 22.183594 22.0625 22.46875 C 21.820313 22.679688 21.554688 22.824219 21.34375 22.90625 C 21.132813 22.988281 20.917969 23 21 23 L 20 23 L 20 26 L 12 26 L 12 23 L 11 23 C 11.082031 23 10.867188 22.988281 10.65625 22.90625 C 10.445313 22.824219 10.179688 22.679688 9.9375 22.46875 C 9.605469 22.183594 9.359375 21.671875 9.1875 21 L 12 21 L 12 17 L 11 17 C 11.082031 17 10.867188 16.988281 10.65625 16.90625 C 10.445313 16.824219 10.179688 16.679688 9.9375 16.46875 C 9.605469 16.183594 9.359375 15.671875 9.1875 15 L 12 15 L 12 11 L 11 11 C 11.082031 11 10.867188 10.988281 10.65625 10.90625 C 10.445313 10.824219 10.179688 10.679688 9.9375 10.46875 C 9.605469 10.183594 9.359375 9.671875 9.1875 9 L 12 9 Z M 16 8 C 14.894531 8 14 8.894531 14 10 C 14 11.105469 14.894531 12 16 12 C 17.105469 12 18 11.105469 18 10 C 18 8.894531 17.105469 8 16 8 Z M 16 14 C 14.894531 14 14 14.894531 14 16 C 14 17.105469 14.894531 18 16 18 C 17.105469 18 18 17.105469 18 16 C 18 14.894531 17.105469 14 16 14 Z M 16 20 C 14.894531 20 14 20.894531 14 22 C 14 23.105469 14.894531 24 16 24 C 17.105469 24 18 23.105469 18 22 C 18 20.894531 17.105469 20 16 20 Z"/></svg>',
            joystick: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><circle cx="12" cy="6" r="3"/><line x1="12" y1="9" x2="12" y2="16"/><path d="M5 16h14a2 2 0 012 2v1a2 2 0 01-2 2H5a2 2 0 01-2-2v-1a2 2 0 012-2z"/></svg>',
            settings: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.65 1.65 0 00.33 1.82l.06.06a2 2 0 01-2.83 2.83l-.06-.06a1.65 1.65 0 00-1.82-.33 1.65 1.65 0 00-1 1.51V21a2 2 0 01-4 0v-.09a1.65 1.65 0 00-1-1.51 1.65 1.65 0 00-1.82.33l-.06.06a2 2 0 01-2.83-2.83l.06-.06a1.65 1.65 0 00.33-1.82 1.65 1.65 0 00-1.51-1H3a2 2 0 010-4h.09a1.65 1.65 0 001.51-1 1.65 1.65 0 00-.33-1.82l-.06-.06a2 2 0 012.83-2.83l.06.06a1.65 1.65 0 001.82.33h0a1.65 1.65 0 001-1.51V3a2 2 0 014 0v.09a1.65 1.65 0 001 1.51h0a1.65 1.65 0 001.82-.33l.06-.06a2 2 0 012.83 2.83l-.06.06a1.65 1.65 0 00-.33 1.82v0a1.65 1.65 0 001.51 1H21a2 2 0 010 4h-.09a1.65 1.65 0 00-1.51 1z"/></svg>',
            plus: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><line x1="12" y1="5" x2="12" y2="19"/><line x1="5" y1="12" x2="19" y2="12"/></svg>',
            // #250 — two columns: split right, and "put the panes side by side".
            columns: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><rect x="3" y="3" width="18" height="18" rx="2"/><path d="M12 3v18"/></svg>',
            // #250 Phase 2 — two rows: split down, and "stack the panes".
            rows: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><rect x="3" y="3" width="18" height="18" rx="2"/><path d="M3 12h18"/></svg>',
            trash: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><polyline points="3 6 5 6 21 6"/><path d="M19 6l-1 14a2 2 0 01-2 2H8a2 2 0 01-2-2L5 6"/><path d="M10 11v6M14 11v6"/><path d="M9 6V4a1 1 0 011-1h4a1 1 0 011 1v2"/></svg>',
            pencil: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M17 3a2.85 2.85 0 0 1 4 4L7.5 20.5 2 22l1.5-5.5L17 3z"/></svg>',
            close: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><line x1="18" y1="6" x2="6" y2="18"/><line x1="6" y1="6" x2="18" y2="18"/></svg>',
            // Distinct from `close` (the plain X) — depicts a dashed
            // selection rectangle around an interior X so the operator
            // sees 'clear the marked selection' rather than 'close this
            // pane'. Used by the console toolbar's Clear-selection
            // button to avoid the prior X duplication.
            selectionClear: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="3" width="18" height="18" rx="2" stroke-dasharray="3 3"/><line x1="9" y1="9" x2="15" y2="15"/><line x1="15" y1="9" x2="9" y2="15"/></svg>',
            // Floppy-disk save glyph — used by the workspace
            // overview's 'Save as template' row tool (#242). The
            // previous emoji fallback (💾) read as orphaned text
            // next to the SVG-rendered rename/delete pair.
            save: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M19 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h11l5 5v11a2 2 0 0 1-2 2z"/><polyline points="17 21 17 13 7 13 7 21"/><polyline points="7 3 7 8 15 8"/></svg>',
            // Plain checkmark glyph — used by the workspace
            // sidebar / dropdown's 'Switch to this workspace' button
            // (#277). The previous '+' read as 'add' and confused
            // the operator about what gets added.
            check: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polyline points="20 6 9 17 4 12"/></svg>',
            // Rail glyphs for the two quality rails. They used to share
            // the plain `check` above, which made them indistinguishable
            // in the rail and said nothing about what either one does.
            // Operator feedback: 'lint and contracts have the same symbol
            // in the rail. that doesn't fit. the checkmark as a symbol is
            // also somewhat simple and boring, or rather unclear.'
            //
            // certificate — a document with a wax seal and ribbons: the
            // signed agreement itself. The previous handshake glyph turned
            // to mush at rail size ('I can't even make out what contracts is
            // supposed to be') — clasping hands need more pixels than a rail
            // offers, a sealed document reads at any size.
            certificate: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M9 22h9a2 2 0 0 0 2-2V7l-4-4H8a2 2 0 0 0-2 2v6"/><path d="M16 3v4h4"/><circle cx="6" cy="16" r="3"/><path d="M4.5 18.4 4 22l2-1.2L8 22l-.5-3.6"/></svg>',
            // inspect — a magnifier over lines of a document: reading the
            // API surface for design smells, which is what the linter does.
            // squiggle — two text lines with the wavy underline every IDE
            // paints beneath a lint finding. The previous magnifier-over-text
            // glyph read as 'search', not 'lint'.
            squiggle: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><line x1="4" y1="6" x2="20" y2="6"/><line x1="4" y1="11" x2="15" y2="11"/><path d="M4 17.5c1.33-2 2.67-2 4 0s2.67 2 4 0 2.67-2 4 0"/></svg>',
            // Toast type leading-icons. Operator feedback: 'it
            // would be good if you could tell warnings and errors
            // in the toast infos apart well.' Each toast type now
            // gets a colour-coded glyph in front of its message.
            warning: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M10.29 3.86L1.82 18a2 2 0 001.71 3h16.94a2 2 0 001.71-3L13.71 3.86a2 2 0 00-3.42 0z"/><line x1="12" y1="9" x2="12" y2="13"/><line x1="12" y1="17" x2="12.01" y2="17"/></svg>',
            errorCircle: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><line x1="15" y1="9" x2="9" y2="15"/><line x1="9" y1="9" x2="15" y2="15"/></svg>',
            checkCircle: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M22 11.08V12a10 10 0 11-5.93-9.14"/><polyline points="22 4 12 14.01 9 11.01"/></svg>',
            // Bookmark glyph — used by 'Save as template' (#278) to
            // replace the floppy-disk save icon. Floppy reads as
            // 'force-flush current state' (operator already has a
            // 'Save now' button for that); bookmark reads as 'tag
            // this configuration for later reuse', which matches
            // the template semantic.
            bookmark: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M19 21l-7-5-7 5V5a2 2 0 0 1 2-2h10a2 2 0 0 1 2 2z"/></svg>',
            record: '<svg viewBox="0 0 24 24" fill="currentColor"><circle cx="12" cy="12" r="6"/></svg>',
            download: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M21 15v4a2 2 0 01-2 2H5a2 2 0 01-2-2v-4"/><polyline points="7 10 12 15 17 10"/><line x1="12" y1="15" x2="12" y2="3"/></svg>',
            list: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><line x1="8" y1="6" x2="21" y2="6"/><line x1="8" y1="12" x2="21" y2="12"/><line x1="8" y1="18" x2="21" y2="18"/><line x1="3" y1="6" x2="3.01" y2="6"/><line x1="3" y1="12" x2="3.01" y2="12"/><line x1="3" y1="18" x2="3.01" y2="18"/></svg>',
            layers: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polygon points="12 2 2 7 12 12 22 7 12 2"/><polyline points="2 17 12 22 22 17"/><polyline points="2 12 12 17 22 12"/></svg>',
            // User-supplied "preset" glyph — clipboard with a saved
            // sheet and a corner fold. Reads as "captured config
            // sheet" so it pairs naturally with the Preset picker
            // without clashing with the workspace chip's `layers`
            // glyph. Custom viewBox; fill switched to currentColor so
            // it tints with the surrounding icon-button colour.
            preset: '<svg viewBox="-48 0 512 512" fill="currentColor"><path d="M256,512l-204,0c-28.719,0 -52,-23.281 -52,-52l0,-328c0,-28.719 23.281,-52 52,-52l44,0l0,-8c0,-39.765 32.236,-72 72,-72c39.764,0 72,32.236 72,72l0,8l124,0c28.719,0 52,23.281 52,52l0,220l-0.296,0c-1.259,11.755 -6.497,22.793 -14.934,31.23l-113.54,113.54c-8.437,8.437 -19.475,13.675 -31.23,14.934l0,0.296Zm-160,-400l-44,0c-11.071,0.025 -20,8.97 -20,20l0,328c0,11.046 8.954,20 20,20l172,0l0,-96c0,-35.346 28.654,-64 64,-64l96,0l0,-188c0,-11.03 -8.929,-19.975 -20,-20l-236,0l0,152c0,13.255 10.745,24 24,24c13.255,0 24,-10.745 24,-24l0,-120l32,0l0,120c0,30.928 -25.072,56 -56,56c-30.928,0 -56,-25.072 -56,-56l0,-152Zm160,367.218c3.222,-0.929 6.189,-2.662 8.603,-5.076l113.539,-113.539c2.414,-2.414 4.147,-5.381 5.076,-8.603l-95.218,0c-17.673,0 -32,14.327 -32,32l0,95.218Zm-48,-399.218l0,-8c0,-22.091 -17.909,-40 -40,-40c-22.091,0 -40,17.909 -40,40l0,8l80,0Z"/></svg>',
            // User-supplied "discover" glyph — horizontal bars joined
            // by a vertical spine that crosses the centre. Reads as a
            // sitemap / catalogue, which matches Discover's "show me
            // every endpoint on every service" intent better than the
            // compass needle it replaces. Custom viewBox 0 0 32 32;
            // fill switched to currentColor so it tints with the
            // surrounding icon-button colour.
            discover: '<svg viewBox="0 0 32 32" fill="currentColor"><path d="M31.783 5.814l-3.116-3.479c-0.189-0.214-0.462-0.336-0.748-0.336h-10.945v-1.062c0-0.517-0.448-0.938-1-0.938s-1 0.42-1 0.938v1.062h-7.994c-0.553 0-1 0.448-1 1v6.989c0 0.553 0.447 1 1 1h7.994v2.003h-10.893c-0.286 0-0.558 0.122-0.748 0.336l-3.115 3.541c-0.336 0.379-0.336 0.949 0 1.328l3.115 3.509c0.191 0.214 0.462 0.305 0.748 0.305h10.893v9.052c0 0.517 0.448 0.938 1 0.938s1-0.42 1-0.938v-9.053h8.015c0.552 0 1-0.448 1-1v-7.019c0-0.553-0.448-1-1-1h-8.014v-2.003h10.945c0.286 0 0.558-0.122 0.748-0.336l3.116-3.51c0.335-0.378 0.335-0.949 0-1.328v-0zM23.989 20.010h-19.459l-2.228-2.477 2.228-2.541h19.459v5.018zM27.47 8.989h-19.49v-4.989h19.49l2.227 2.479z"/></svg>',
            // User-supplied "mock" glyph — magnifying-glass head with
            // an open pacman target. Mirrored horizontally (the source
            // pointed right; mock semantics read better with the lens
            // pointing left). fill switched to currentColor so it
            // tints with the surrounding icon-button colour.
            // Crash-test-dummy head — Mocks rail's original glyph,
            // restored after the masks SVG migrated to Proxy.
            mock: '<svg viewBox="0 0 512 512" fill="currentColor"><g transform="translate(512,0) scale(-1,1)"><path d="M489.518,201.801C484.932,88.594,392.72,0,279.307,0C166.021,0,73.349,89.983,69.025,202.237 c-14.52,28.421-40.695,81.771-41.893,84.215c-6.784,13.536-7.038,29.476-0.587,43.479c6.427,13.965,18.677,24.129,33.61,27.865 l9.585,2.404c4.649,20.986,11.639,52.62,13.829,62.673c8.251,37.973,28.198,54.176,66.696,54.176 c5.332,0,10.759-0.318,16.043-0.834v3.285V512h32.499h190.645h32.499v-32.499v-66.719c0-21.74,6.712-42.822,17.948-56.389 C486.162,300.559,492.462,241.623,489.518,201.801z M414.872,335.66c-18.772,22.661-25.421,52.962-25.421,77.122v66.719H198.806 v-42.155c0,0-26.294,7.205-48.542,7.205c-22.232,0-29.833-5.094-34.943-28.596c-3.38-15.519-18.193-82.406-18.193-82.406 l-29.08-7.276c-5.292-1.325-9.703-4.975-11.988-9.942c-2.286-4.959-2.198-10.687,0.245-15.567c0,0,31.801-64.823,45.059-90.356 c0.016-98.258,79.677-177.911,177.943-177.911c95.997,0,174.19,76.034,177.76,171.158 C459.963,241.362,452.623,290.102,414.872,335.66z"/><path d="M279.307,93.093c-64.815,0-117.34,52.534-117.34,117.349c0,64.799,52.526,117.34,117.34,117.34 c64.8,0,117.34-52.541,117.34-117.34C396.647,145.626,344.107,93.093,279.307,93.093z M279.307,299.044v-88.602h-88.61 c0-48.938,39.671-88.611,88.61-88.611v88.611h88.602C367.909,259.372,328.245,299.044,279.307,299.044z"/></g></svg>',
            // Two-mask creature face — used by Proxy / MITM rail (the
            // intermediary that wears different faces to each side).
            // SVGRepo origin; cleaner silhouette than the prior 'disconnect'
            // chain icon.
            masks: '<svg viewBox="0 0 512 512" fill="currentColor"><path d="M293.686,333.324c5.976,52.529,58.497,59.684,74.014,59.684c15.521,0,68.042-7.155,74.01-59.684c-9.545,8.358-40.582,22.691-74.01,22.691C334.276,356.014,303.239,341.681,293.686,333.324z"/><path d="M312.681,272.069c12.31,1.33,23.671,5.338,33.591,11.37c0.394-17.695-12.824-33.041-30.747-34.969c-17.827-1.92-33.926,10.126-37.423,27.344C288.894,272.189,300.622,270.778,312.681,272.069z"/><path d="M389.129,283.439c9.919-6.032,21.285-10.039,33.587-11.37c12.067-1.291,23.786,0.12,34.579,3.745c-3.498-17.218-19.596-29.264-37.42-27.344C401.948,250.398,388.73,265.744,389.129,283.439z"/><path d="M511.724,171.919c0,0-0.02-0.216-0.036-0.327l-0.02-0.104l-0.02-0.144c-0.948-6.86-5.975-12.389-13.05-13.106c-5.765-0.59-11.586,2.35-17.119,3.673c-11.405,2.693-22.97,4.74-34.535,6.462c-30.085,4.478-60.56,6.549-90.964,5.832c-23.604-0.55-47.223-2.621-70.552-6.278c-8.7-36.101-23.006-95.259-27.058-112.023c-0.82-3.402-1.43-8.724-8.29-3.792c-4.96,3.593-54.665,28.874-118.249,44.243C68.247,111.724,12.475,111.916,6.42,111c-8.346-1.275-6.466,3.744-5.641,7.146C5.133,136.16,21.294,203.039,29.7,237.777c20.496,84.87,111.994,128.117,164.213,115.489c11.242-2.717,22.918-8.573,34.125-16.939c11.282,46.108,43.136,86.902,84.714,109.784c13.413,7.378,28.077,12.979,43.311,15.027c14.935,2.023,29.942-0.167,44.14-5.02c27.938-9.56,52.665-28.213,71.624-50.649c18.481-21.886,31.731-48.227,37.172-76.408c2.506-12.964,2.848-25.934,2.848-39.073V186.977C511.848,182.029,512.262,176.842,511.724,171.919z M61.156,185.351c11.358,0.972,23.082-0.398,34.487-4.493c11.656-4.176,21.776-10.733,29.99-18.932c4.534,17.098-4.705,35.129-21.679,41.2C87.086,209.182,68.606,201.262,61.156,185.351z M223.564,256.612c-13.808-2.852-33.539-3.991-52.84,0.685c-28.596,6.908-52.18,25.576-58.625,34.691c-5.744-46.156,37.694-63.134,50.98-66.354c10.202-2.47,40.001-5.832,60.485,12.629V256.612z M231.835,159.648c-1.932,3.928-4.581,7.466-7.844,10.406c-5.008,4.526-11.405,7.633-18.6,8.581c-17.875,2.327-34.324-9.489-38.108-26.794c11.07,3.554,23.046,4.764,35.328,3.171c12.019-1.57,23.082-5.705,32.734-11.76C235.564,149.083,234.289,154.677,231.835,159.648z M488.574,284.937c0,12.708,0.16,25.337-2.079,37.91c-1.933,10.867-5.247,21.448-9.72,31.519c-11.354,24.644-29.67,46.164-51.892,61.66c-12.302,8.589-26.109,15.593-40.813,18.939c-13.732,3.155-27.284,1.825-40.57-2.701c-27.826-9.506-52.032-29.814-69.01-53.526c-13.286-18.564-22.277-40.076-25.496-62.576c-0.88-6.103-1.326-12.302-1.326-18.516V184.149c14.274,3.513,28.83,6.102,43.438,8.07c9.314,1.275,18.676,2.295,27.986,3.14c31.193,2.805,62.548,2.964,93.757,0.43c25.66-2.079,51.514-5.497,76.551-11.656V284.937z"/></svg>',
            // Diagonal pencil — Compose rail. Distinct from the existing
            // small 'pencil' edit icon (used for inline rename buttons).
            // SVGRepo origin; reads as 'make/draw' at rail-strip size.
            pencilLarge: '<svg viewBox="0 0 508.089 508.089" fill="currentColor"><path d="M503.977,202.892l-198.6-198.7c-5.5-5.5-14.4-5.5-20,0c0,0-209.7,210.1-210.1,210.5c-1.2,1.5-74.8,275.9-74.8,275.9c-1.3,4.9,0.1,10.1,3.7,13.6c2.8,2.8,6.6,4.3,13.6,3.7l275.8-74.8c0.4-0.3,210.3-210.3,210.3-210.3C509.477,217.292,509.477,208.392,503.977,202.892z M295.477,34.192l29.6,29.7l-145.4,145.5h-59.3L295.477,34.192z M34.077,474.392l12.6-47.4c15.1,7.3,27.4,19.6,34.7,34.8L34.077,474.392z M270.577,410.092v1.2l-161.5,43.1c-10.4-24.8-30.2-44.6-55-55l43-161.7h1.2h73.1v85.2c0,7.8,6.3,14.1,14.1,14.1h85.1V410.092z M278.877,308.792h-79.3v-79.4l145.5-145.6l79.3,79.4L278.877,308.792z M298.877,388.092v-59.4l145.5-145.5l29.7,29.7L298.877,388.092z"/></svg>',
            // Compose rail icon — SVGRepo 'design-line': dog-eared page
            // outline with a pencil/ruler running along the top edge.
            // Semantic 'design / compose a request' metaphor — replaces
            // the prior drill glyph, which read as 'power tool' rather
            // than 'craft a thing'. Operator-supplied.
            compose: '<svg viewBox="0 0 36 36" fill="currentColor"><polygon points="9 17.41 9 27 18.59 27 16.59 25 11 25 11 19.41 9 17.41"/><path d="M34.87,32.29,32,29.38V32H4V27.85H6v-1.6H4V19.6H6V18H4V11.6H6V10H4V4.41L19.94,20.26V17.44L3.71,1.29A1,1,0,0,0,2,2V33a1,1,0,0,0,1,1H34.16a1,1,0,0,0,.71-1.71Z"/><path d="M24,30h4a2,2,0,0,0,2-2V8.7L27.7,4.47a2,2,0,0,0-1.76-1h0a2,2,0,0,0-1.76,1.08L22,8.72V28A2,2,0,0,0,24,30ZM24,9.2l1.94-3.77L28,9.21V24H24Zm0,16.43h4v2.44H24Z"/></svg>',
            filter: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><polygon points="22 3 2 3 10 12.46 10 19 14 21 14 12.46 22 3"/></svg>',
            grip: '<svg viewBox="0 0 24 24" fill="currentColor"><circle cx="9" cy="5" r="1.5"/><circle cx="15" cy="5" r="1.5"/><circle cx="9" cy="12" r="1.5"/><circle cx="15" cy="12" r="1.5"/><circle cx="9" cy="19" r="1.5"/><circle cx="15" cy="19" r="1.5"/></svg>',
            // Three-dot overflow handle. Vertical orientation so the
            // glyph reads as "open this row's hidden actions" — the
            // same affordance Gmail / GitHub / VS Code use.
            dots: '<svg viewBox="0 0 24 24" fill="currentColor"><circle cx="12" cy="5" r="1.6"/><circle cx="12" cy="12" r="1.6"/><circle cx="12" cy="19" r="1.6"/></svg>',
            chevronUp: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><polyline points="18 15 12 9 6 15"/></svg>',
            chevronDown: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><polyline points="6 9 12 15 18 9"/></svg>',
            // Stream toolbar — "follow latest": an arrow down onto a
            // bar, the newest message is where the view goes. Its
            // off-state is `pin` above.
            followLatest: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3v13"/><path d="M7 11l5 5 5-5"/><path d="M4 21h16"/></svg>',
            // Stream detail header — "hide list" / "show list": the
            // detail pane growing over the list, and the list coming
            // back. Same expand / collapse pair the layout toggles use.
            listHide: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="3" width="18" height="18" rx="2"/><path d="M3 9h18"/><path d="M9 15l3 3 3-3"/></svg>',
            listShow: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="3" width="18" height="18" rx="2"/><path d="M3 9h18"/><path d="M9 17l3-3 3 3"/></svg>',
            // Half-filled circle = "follows system" — left half dark, right half light.
            themeAuto: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><circle cx="12" cy="12" r="9"/><path d="M12 3v18" stroke="none"/><path d="M12 3a9 9 0 010 18z" fill="currentColor" stroke="none"/></svg>',
            // Four-point sparkle — used for AI / inference surfaces. Mirrors
            // the universal "sparkle" affordance from Copilot / ChatGPT /
            // Gemini, so users recognize the AI tab without reading the label.
            spark: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3l1.8 5.7L19 10l-5.2 1.3L12 17l-1.8-5.7L5 10l5.2-1.3L12 3z"/></svg>',
            // Robot-head used for the AI drawer toggle (#111 — paired
            // with a separate shield icon for the Security drawer so
            // the two surfaces are visually distinct in the topbar).
            // Lucide-style "bot" — rounded rect head + antenna + two
            // dot eyes + a mouth line. Reads as a friendly assistant
            // rather than the more abstract sparkle.
            bot: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 2v4"/><rect x="3" y="6" width="18" height="14" rx="3"/><path d="M2 14h2M20 14h2"/><circle cx="9" cy="13" r="1" fill="currentColor"/><circle cx="15" cy="13" r="1" fill="currentColor"/><path d="M9 17h6"/></svg>',
            // Shield — Security drawer toggle (#111). Classic outline
            // shield without internal decoration so it reads at 16 px
            // without competing with the bot icon's two-eye anchor.
            shield: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z"/></svg>',
            // Graph — Schema Designer rail (#247). One parent node with
            // two children plus a sibling link, which is the shape the
            // rail actually shows: a type, what it references, and the
            // cross-reference a flat tree cannot draw. Filled dots keep
            // it legible at 16 px where hollow circles turn to mush.
            graph: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 6.5v4M12 10.5l-5 4M12 10.5l5 4M7 16.5h10"/><circle cx="12" cy="4.5" r="2" fill="currentColor"/><circle cx="6" cy="17" r="2" fill="currentColor"/><circle cx="18" cy="17" r="2" fill="currentColor"/></svg>',
        };
        return icons[name] || '';
    }

    /**
     * #1240 — what a module tells the assistant about itself. A provider returns
     * {title, lines} for one section of the assistant's workbench context, or null
     * when it has nothing to say. The Ai package and the modules meet here, so
     * neither depends on the other. Declared without an initialiser: a module
     * stitched in before this fragment may already have registered.
     */
    var bowireAssistantContextProviders;

    function bowireRegisterAssistantContext(provider) {
        if (typeof provider !== 'function') return;
        (bowireAssistantContextProviders || (bowireAssistantContextProviders = [])).push(provider);
    }

    /** The sections every provider has now; a provider that throws says nothing. */
    function bowireAssistantContextSections() {
        var sections = [];
        (bowireAssistantContextProviders || []).forEach(function (provider) {
            try {
                var section = provider();
                if (section && section.title && section.lines && section.lines.length) {
                    sections.push({ title: String(section.title), lines: section.lines.map(String) });
                }
            } catch (e) { /* a failing provider leaves its section out */ }
        });
        return sections;
    }
