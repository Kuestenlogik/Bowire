    // ---- bowire.invoke.v1 client ----
    // Every call the workbench makes to a protocol plugin goes through these
    // four functions: the transcoded Invoke, PrepareInvoke and InvokeStream
    // over fetch, and the Channel rpc over its WebSocket form. A failed call
    // rejects (or reports, for a channel) a BowireCallError carrying the gRPC
    // status code and the ErrorInfo reason the server sent.
    //
    // `call` uses the proto JSON names of bowire.invoke.v1.InvokeRequest:
    // serverUrl, protocol, service, method, messages, metadata,
    // transcodedMethod, bodyBinary (base64), bodyBinaryContentType,
    // bodyBinaryName, deadline (see bowireDeadline). Host names: config
    // (prefix), fetch, WebSocket, location.

    /** A failed bowire.invoke.v1 call: the gRPC status code, the ErrorInfo reason and metadata. */
    class BowireCallError extends Error {
        constructor(code, message, reason, details, httpStatus) {
            super(message || ('gRPC status ' + code));
            this.name = 'BowireCallError';
            this.code = typeof code === 'number' ? code : 2; // 2 = Unknown
            this.reason = reason || null;
            this.details = details || {};
            this.httpStatus = httpStatus == null ? null : httpStatus;
        }
    }

    // Status codes the client itself reports.
    var _INVOKE_CODE_UNKNOWN = 2;
    var _INVOKE_CODE_UNAVAILABLE = 14;

    /** A google.rpc.Status object (code, message, details[ErrorInfo]) as a BowireCallError. */
    function _invokeErrorFromStatus(status, httpStatus) {
        var info = null;
        var details = Array.isArray(status.details) ? status.details : [];
        for (var i = 0; i < details.length; i++) {
            if (details[i] && typeof details[i].reason === 'string') { info = details[i]; break; }
        }
        return new BowireCallError(
            typeof status.code === 'number' ? status.code : _INVOKE_CODE_UNKNOWN,
            status.message || '',
            info ? info.reason : null,
            info && info.metadata ? info.metadata : {},
            httpStatus);
    }

    function _invokeIsStatus(obj) {
        return obj && typeof obj === 'object' && typeof obj.code === 'number'
            && !('frame' in obj) && !('traceId' in obj);
    }

    /** A failed HTTP response as a BowireCallError: the transcoder's status JSON, or the raw text. */
    async function _invokeErrorFromResponse(resp) {
        var text = '';
        try { text = await resp.text(); } catch (e) { text = ''; }
        try {
            var parsed = JSON.parse(text);
            if (_invokeIsStatus(parsed)) return _invokeErrorFromStatus(parsed, resp.status);
        } catch (e) { /* not JSON: the text is the message */ }
        return new BowireCallError(_INVOKE_CODE_UNKNOWN, text || ('HTTP ' + resp.status), null, {}, resp.status);
    }

    // proto JSON writes int64 as a string; the workbench works with numbers.
    function _invokeNumber(v) {
        if (v == null || v === '') return 0;
        var n = Number(v);
        return isNaN(n) ? 0 : n;
    }

    // proto JSON leaves out fields at their default; callers read them all.
    function _invokeNormalizeResponse(r) {
        r = r || {};
        r.durationMs = _invokeNumber(r.durationMs);
        if (r.response == null) r.response = '';
        if (r.status == null) r.status = '';
        if (!r.metadata) r.metadata = {};
        if (!r.traceId) r.traceId = null;
        if (!r.responseBinary) r.responseBinary = null;
        if (!Array.isArray(r.interpretations)) r.interpretations = [];
        return r;
    }

    // A field at its default may be left out (index 0, empty strings).
    function _invokeNormalizeFrame(f) {
        f = f || {};
        f.index = _invokeNumber(f.index);
        f.timestampMs = _invokeNumber(f.timestampMs);
        if (f.data == null) f.data = '';
        // An empty bytes field arrives as "": no wire bytes, as a recording keeps it.
        if (!f.responseBinary) f.responseBinary = null;
        return f;
    }

    // The request as proto JSON: fields left null or undefined are left out
    // (the field's default), so callers may pass `metadata: null`.
    function _invokeRequest(call, opts) {
        var body = {};
        for (var k in call) {
            if (Object.prototype.hasOwnProperty.call(call, k) && call[k] != null) body[k] = call[k];
        }
        if (!body.serverUrl && opts && opts.serverUrl) body.serverUrl = opts.serverUrl;
        return body;
    }

    /**
     * #1169 — a deadline in milliseconds as InvokeRequest.deadline, a
     * google.protobuf.Duration in proto JSON ("1.5s"); null (no deadline) for
     * anything but a positive number.
     */
    function bowireDeadline(ms) {
        var n = typeof ms === 'number' ? ms : parseFloat(ms);
        if (!isFinite(n) || n <= 0) return null;
        return (Math.max(1, Math.round(n)) / 1000) + 's';
    }

    /**
     * #1176 — the deadline a pre-request script set with
     * ctx.deadline.setSeconds (the request's deadlineSeconds) as
     * InvokeRequest.deadline; otherwise `fallback` (the deadline the call
     * already had, or null).
     */
    function bowireScriptDeadline(request, fallback) {
        var s = request ? Number(request.deadlineSeconds) : 0;
        if (!isFinite(s) || s <= 0) return fallback == null ? null : fallback;
        return bowireDeadline(s * 1000);
    }

    function _invokeBody(call, opts) {
        return JSON.stringify(_invokeRequest(call, opts));
    }

    /**
     * A BowireCallError as the problem object the workbench's error card,
     * console and popout render (normalizeProblem / richErrorDetail): the
     * message as title, the HTTP status, and the reason, gRPC code and
     * ErrorInfo metadata as extensions. A plain object, so it survives the
     * popout's structured clone.
     */
    function bowireCallProblem(err) {
        if (!(err instanceof BowireCallError)) return String((err && err.message) || err);
        var problem = { title: err.message, status: err.httpStatus || null, reason: err.reason, code: err.code };
        for (var k in err.details) {
            if (Object.prototype.hasOwnProperty.call(err.details, k) && !(k in problem)) problem[k] = err.details[k];
        }
        return problem;
    }

    // The active workspace scopes every call (plugin settings, #640) unless
    // the caller names a scope of its own.
    function _invokeScope(opts) {
        if (opts && typeof opts.workspaceQuery === 'string') return opts.workspaceQuery;
        return typeof workspaceParam === 'function' ? workspaceParam(false) : '';
    }

    async function _invokePost(path, call, opts) {
        opts = opts || {};
        var resp = await fetch(config.prefix + path + _invokeScope(opts), {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: _invokeBody(call, opts),
            signal: opts.signal,
        });
        if (!resp.ok) throw await _invokeErrorFromResponse(resp);
        return resp;
    }

    /** Invoke: one call. Resolves the InvokeResponse; rejects a BowireCallError. */
    async function bowireInvoke(call, opts) {
        var resp = await _invokePost('/api/v1/invoke', call, opts);
        return _invokeNormalizeResponse(await resp.json());
    }

    /**
     * {@link bowireInvoke} for callers that render a failure rather than
     * catch it: resolves the InvokeResponse, or for a failed call the
     * {@link bowireCallProblem} object (it has a `title`; a response has none).
     * Anything but a BowireCallError still rejects.
     */
    async function bowireInvokeOrProblem(call, opts) {
        try {
            return await bowireInvoke(call, opts);
        } catch (e) {
            if (!(e instanceof BowireCallError)) throw e;
            return bowireCallProblem(e);
        }
    }

    /** PrepareInvoke: the request the plugin would send, without sending it. */
    async function bowirePrepareInvoke(call, opts) {
        var resp = await _invokePost('/api/v1/invoke:prepare', call, opts);
        return await resp.json();
    }

    function _invokeIsAbort(e) {
        return e && (e.name === 'AbortError' || e.code === 20);
    }

    /**
     * InvokeStream: the trace id, then the frames as they arrive (one JSON
     * object per line). Resolves on a clean end or an abort through
     * opts.signal; rejects a BowireCallError for a failed call, including a
     * failure after frames (the stream's last line is then the status).
     */
    async function bowireInvokeStream(call, opts) {
        opts = opts || {};
        var resp;
        try {
            resp = await _invokePost('/api/v1/invoke:stream', call, opts);
        } catch (e) {
            if (_invokeIsAbort(e)) return;
            throw e;
        }

        var reader = resp.body.getReader();
        var decoder = new TextDecoder();
        var buffered = '';
        var failure = null;

        function handleLine(line) {
            if (!line.trim()) return;
            var obj = JSON.parse(line);
            if (_invokeIsStatus(obj)) {
                failure = _invokeErrorFromStatus(obj, resp.status);
                return;
            }
            if ('traceId' in obj && !('frame' in obj)) {
                if (opts.onTraceId) opts.onTraceId(obj.traceId || '');
            } else if (obj.frame) {
                if (opts.onFrame) opts.onFrame(_invokeNormalizeFrame(obj.frame));
            }
        }

        try {
            while (true) {
                var chunk = await reader.read();
                if (chunk.done) break;
                buffered += decoder.decode(chunk.value, { stream: true });
                var newline;
                while ((newline = buffered.indexOf('\n')) >= 0) {
                    handleLine(buffered.slice(0, newline));
                    buffered = buffered.slice(newline + 1);
                }
            }
            buffered += decoder.decode();
            handleLine(buffered);
        } catch (e) {
            if (_invokeIsAbort(e)) return;
            throw e;
        } finally {
            try { reader.releaseLock(); } catch (e) { /* already released */ }
        }
        if (failure) throw failure;
    }

    /**
     * {@link bowireInvokeStream} with a handle, for the stream registries that
     * stop a stream by calling close(): returns { close(), closed, finished }.
     * handlers: onTraceId, onFrame, onEnd(BowireCallError | null). After
     * close() nothing more is reported — the operator stopped it.
     */
    function bowireStartStream(call, handlers, opts) {
        handlers = handlers || {};
        var controller = new AbortController();
        var handle = {
            closed: false,
            close: function () {
                if (handle.closed) return;
                handle.closed = true;
                controller.abort();
            },
        };
        handle.finished = bowireInvokeStream(call, Object.assign({}, opts || {}, {
            signal: controller.signal,
            onTraceId: function (id) { if (!handle.closed && handlers.onTraceId) handlers.onTraceId(id); },
            onFrame: function (f) { if (!handle.closed && handlers.onFrame) handlers.onFrame(f); },
        })).then(function () {
            if (!handle.closed && handlers.onEnd) handlers.onEnd(null);
        }, function (err) {
            if (handle.closed || !handlers.onEnd) return;
            handlers.onEnd(err instanceof BowireCallError
                ? err
                : new BowireCallError(_INVOKE_CODE_UNAVAILABLE, String((err && err.message) || err), null, {}, null));
        }).then(function () { handle.closed = true; });
        return handle;
    }

    /**
     * Channel over its WebSocket form. The open goes out as the first message
     * (never in the URL: metadata carries credentials). handlers: onOpened,
     * onFrame, onSent, onSendRejected(BowireCallError), onDone, onError(BowireCallError). Returns
     * { send(json), close(), abort() }; send and close before the socket is
     * open are queued.
     */
    function bowireOpenChannel(call, methodType, handlers, opts) {
        handlers = handlers || {};
        opts = opts || {};
        var scheme = location.protocol === 'https:' ? 'wss://' : 'ws://';
        var socket = new WebSocket(scheme + location.host + config.prefix + '/api/v1/channel' + _invokeScope(opts));
        var queue = [{ open: { call: _invokeRequest(call, opts), methodType: methodType || '' } }];
        var isOpen = false;
        var aborted = false;
        var status = null;
        var finished = false;

        function post(message) {
            if (isOpen) socket.send(JSON.stringify(message));
            else queue.push(message);
        }

        socket.onopen = function () {
            isOpen = true;
            for (var i = 0; i < queue.length; i++) socket.send(JSON.stringify(queue[i]));
            queue = [];
        };

        socket.onmessage = function (event) {
            var obj;
            try { obj = JSON.parse(event.data); } catch (e) { return; }
            if (_invokeIsStatus(obj)) { status = obj; return; }
            if (obj.opened) { if (handlers.onOpened) handlers.onOpened(obj.opened); }
            else if (obj.frame) { if (handlers.onFrame) handlers.onFrame(_invokeNormalizeFrame(obj.frame)); }
            else if (obj.sent) { if (handlers.onSent) handlers.onSent({ sequence: _invokeNumber(obj.sent.sequence) }); }
            else if (obj.sendRejected) {
                // One message the plugin could not read; the channel stays open.
                var r = obj.sendRejected;
                if (handlers.onSendRejected) handlers.onSendRejected(
                    new BowireCallError(r.code || 0, r.message || '', r.reason || null, {}, null));
            }
            else if (obj.done) {
                finished = true;
                if (handlers.onDone) handlers.onDone({
                    sentCount: _invokeNumber(obj.done.sentCount),
                    durationMs: _invokeNumber(obj.done.durationMs),
                });
            }
        };

        socket.onclose = function (event) {
            isOpen = false;
            if (aborted || !handlers.onError) return;
            if (event.code >= 4000) {
                handlers.onError(status
                    ? _invokeErrorFromStatus(status, null)
                    : new BowireCallError(event.code - 4000, event.reason || '', null, {}, null));
            } else if (event.code !== 1000 || !finished) {
                // The connection went away before the channel was done.
                handlers.onError(new BowireCallError(_INVOKE_CODE_UNAVAILABLE,
                    t('invoke.channelLost'), null, {}, null));
            }
        };

        return {
            send: function (json) { post({ send: json }); },
            close: function () { post({ close: true }); },
            abort: function () {
                aborted = true;
                try { socket.close(1000); } catch (e) { /* already closed */ }
            },
        };
    }
