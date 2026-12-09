    // ---- Freeform request: streaming and channel calls (#995) ----
    // The classic freeform form offered a method type for every protocol but
    // always called unary invoke, so a server-streaming or duplex call typed
    // in by hand ran as unary. A server-streaming call now goes through the
    // InvokeStream rpc; a client-streaming or duplex call opens a Channel.
    // Neither needs the method to have been discovered.
    //
    // State lives here, not on the per-method state the discovered path
    // uses: a freeform call has no service or method object behind it.

    var freeformCall = {
        mode: null,        // null | 'stream' | 'channel'
        state: 'idle',     // 'idle' | 'running' | 'open' | 'done' | 'error'
        frames: [],        // [{ dir: 'recv'|'send', data, index }]
        error: null,
        source: null,      // the stream's handle (bowireStartStream)
        channel: null      // the open channel (bowireOpenChannel)
    };

    /** How a method type is called: 'unary', 'stream' or 'channel'. */
    function freeformCallMode(methodType) {
        switch (methodType) {
            case 'ServerStreaming': return 'stream';
            case 'ClientStreaming':
            case 'Duplex':          return 'channel';
            default:                return 'unary';
        }
    }

    /** Metadata of the freeform request, or null when there is none. */
    function _freeformMetadata(fr) {
        return (fr.metadata && typeof fr.metadata === 'object' && Object.keys(fr.metadata).length > 0)
            ? fr.metadata : null;
    }

    /**
     * The bowire.invoke.v1 call for a freeform stream or channel. A channel
     * sends its messages after it opens, so it carries none.
     */
    function buildFreeformCall(fr, withBody) {
        return {
            serverUrl: fr.serverUrl || '',
            protocol: fr.protocol || undefined,
            service: fr.service || '',
            method: fr.method || '',
            messages: withBody ? [fr.body || '{}'] : [],
            metadata: _freeformMetadata(fr) || undefined
        };
    }

    /** A received frame as the response pane lists it. */
    function _freeformFrame(frame) {
        if (frame.error && frame.error.message) freeformCall.error = frame.error.message;
        return { dir: 'recv', index: frame.index, data: frame.data };
    }

    function _resetFreeformCall(mode) {
        freeformCall.mode = mode;
        freeformCall.state = mode ? 'running' : 'idle';
        freeformCall.frames = [];
        freeformCall.error = null;
        freeformCall.source = null;
        freeformCall.channel = null;
    }

    /** The end of a freeform call: its state, and the failure if there is one. */
    function _endFreeformCall(callError) {
        if (callError) freeformCall.error = callError.message || t('rb.response.failed');
        freeformCall.state = freeformCall.error ? 'error' : 'done';
        freeformCall.source = null;
        freeformCall.channel = null;
        render();
    }

    /** Start a server-streaming freeform call. */
    function startFreeformStream(fr) {
        stopFreeformCall();
        _resetFreeformCall('stream');
        freeformCall.source = bowireStartStream(buildFreeformCall(fr, true), {
            onFrame: function (frame) {
                freeformCall.frames.push(_freeformFrame(frame));
                render();
            },
            onEnd: _endFreeformCall
        });
        render();
    }

    /** Open a client-streaming or duplex channel for a freeform call. */
    function openFreeformChannel(fr) {
        stopFreeformCall();
        _resetFreeformCall('channel');
        // #1002 - the method type goes along: the plugin cannot always look
        // the method up.
        var channel = bowireOpenChannel(buildFreeformCall(fr, false), fr.methodType || '', {
            onOpened: function () {
                if (freeformCall.channel !== channel) return;
                freeformCall.state = 'open';
                render();
            },
            onSendRejected: function (err) {
                if (freeformCall.channel !== channel) return;
                if (typeof toast === 'function') toast(t('channel.sendFailed', { reason: err.message }), 'error');
            },
            onFrame: function (frame) {
                if (freeformCall.channel !== channel) return;
                freeformCall.frames.push(_freeformFrame(frame));
                render();
            },
            onDone: function () {
                if (freeformCall.channel === channel) _endFreeformCall(null);
            },
            onError: function (callError) {
                if (freeformCall.channel !== channel) return;
                if (freeformCall.state === 'running') toast(t('channel.openFailed', { reason: callError.message }), 'error');
                _endFreeformCall(callError);
            }
        });
        freeformCall.channel = channel;
        render();
    }

    /** Send one message on the open freeform channel. */
    function sendFreeformChannel(message) {
        if (!freeformCall.channel || freeformCall.state !== 'open') return;
        freeformCall.frames.push({ dir: 'send', index: freeformCall.frames.length, data: message });
        freeformCall.channel.send(message);
        render();
    }

    /** End the running freeform call, if any: close the stream or the channel. */
    function stopFreeformCall() {
        if (freeformCall.source) {
            freeformCall.source.close();
            freeformCall.source = null;
        }
        if (freeformCall.channel) {
            freeformCall.channel.abort();
            freeformCall.channel = null;
        }
        if (freeformCall.state === 'running' || freeformCall.state === 'open') freeformCall.state = 'done';
    }

    /** True while a freeform stream runs or a freeform channel is open. */
    function freeformCallActive() {
        return freeformCall.state === 'running' || freeformCall.state === 'open';
    }

    /** The execute button's label for the freeform request's call mode and state. */
    function freeformExecuteLabel(fr) {
        var mode = (fr && fr.protocol !== 'rest') ? freeformCallMode(fr.methodType) : 'unary';
        if (mode === 'stream' && freeformCall.mode === 'stream' && freeformCallActive()) return t('freeform.stop');
        if (mode === 'channel') {
            return (freeformCall.mode === 'channel' && freeformCall.state === 'open')
                ? t('channel.send') : t('channel.connect');
        }
        return t('main.execute');
    }

    /** The response pane of a freeform stream or channel: state, error, frames in arrival order. */
    function renderFreeformFrames() {
        var wrap = el('div', { className: 'bowire-freeform-frames', id: 'bowire-freeform-frames' });
        var stateKey = {
            running: 'stream.state.receiving',
            open: 'channel.connected',
            done: 'stream.state.ended',
            error: 'stream.state.error'
        }[freeformCall.state] || 'stream.state.idle';
        wrap.appendChild(el('div', { className: 'bowire-freeform-frames-state', textContent: t(stateKey) }));
        if (freeformCall.error) {
            wrap.appendChild(el('div', { className: 'bowire-response-output error', textContent: String(freeformCall.error) }));
        }
        freeformCall.frames.forEach(function (frame) {
            var row = el('div', { className: 'bowire-freeform-frame is-' + frame.dir });
            row.appendChild(el('span', { className: 'bowire-freeform-frame-dir', textContent: frame.dir === 'send' ? '↑' : '↓' }));
            var body = el('div', { className: 'bowire-response-output is-interactive' });
            var text = typeof frame.data === 'string' ? frame.data : JSON.stringify(frame.data, null, 2);
            body.innerHTML = highlightJsonInteractive(text);
            row.appendChild(body);
            wrap.appendChild(row);
        });
        return wrap;
    }
