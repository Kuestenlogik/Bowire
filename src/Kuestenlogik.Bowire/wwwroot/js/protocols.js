    // ---- GraphQL helpers ----
    function isGraphQLMethod() {
        return selectedService && selectedService.source === 'graphql';
    }

    function graphqlMethodKey() {
        if (!selectedService || !selectedMethod) return '';
        return selectedService.name + '::' + selectedMethod.name;
    }

    // Per-method GraphQL selection-set state. Each entry maps a dotted
    // field path (e.g. "id", "address.zip", "posts.title") to true/false.
    // If a method has no entry yet we default to "all scalar fields at the
    // top level checked, nested objects collapsed".
    let graphqlSelections = {};

    function getGraphQLSelections() {
        var key = graphqlMethodKey();
        if (graphqlSelections[key]) return graphqlSelections[key];
        // Build defaults: select every top-level scalar.
        var defaults = {};
        if (selectedMethod && selectedMethod.outputType && selectedMethod.outputType.fields) {
            for (var i = 0; i < selectedMethod.outputType.fields.length; i++) {
                var f = selectedMethod.outputType.fields[i];
                if (f.type !== 'message') defaults[f.name] = true;
            }
        }
        graphqlSelections[key] = defaults;
        return defaults;
    }

    function setGraphQLSelection(path, value) {
        var key = graphqlMethodKey();
        if (!graphqlSelections[key]) graphqlSelections[key] = {};
        if (value) graphqlSelections[key][path] = true;
        else delete graphqlSelections[key][path];
    }

    /**
     * Walk the discovered output type and produce a GraphQL selection set
     * string from the user's checked-field map. Honours the same path
     * format as setGraphQLSelection: top-level fields use their bare name,
     * nested fields use a dotted path. Empty objects fall back to
     * `__typename` so the resulting query is always valid.
     */
    function buildGraphQLSelectionSet(messageInfo, selections, prefix, indent) {
        if (!messageInfo || !messageInfo.fields || messageInfo.fields.length === 0) {
            return indent + '__typename';
        }
        var lines = [];
        for (var i = 0; i < messageInfo.fields.length; i++) {
            var f = messageInfo.fields[i];
            var path = prefix ? prefix + '.' + f.name : f.name;
            if (!selections[path]) continue;

            if (f.type === 'message' && f.messageType) {
                var nested = buildGraphQLSelectionSet(f.messageType, selections, path, indent + '  ');
                lines.push(indent + f.name + ' {\n' + nested + '\n' + indent + '}');
            } else {
                lines.push(indent + f.name);
            }
        }
        if (lines.length === 0) return indent + '__typename';
        return lines.join('\n');
    }

    // Build the auto-generated operation string for the currently selected
    // method. Mirrors the C# GraphQLQueryBuilder so the JS pane can show the
    // same default the server would build for variables-only invocations.
    function buildGraphQLDefaultQuery() {
        if (!isGraphQLMethod() || !selectedMethod) return '';
        var op = selectedService.name === 'Mutation' ? 'mutation'
            : selectedService.name === 'Subscription' ? 'subscription'
            : 'query';
        var name = selectedMethod.name;
        var fields = (selectedMethod.inputType && selectedMethod.inputType.fields) || [];

        var line = op + ' ' + name;
        if (fields.length > 0) {
            line += '(' + fields.map(function (f) {
                // #924 - the schema's own type name when discovery kept it,
                // as GraphQLQueryBuilder does (#713): ID, enums and custom
                // scalars all normalise to 'string', and `$id: String!`
                // against an `ID!` argument is refused.
                var gqlType = f.schemaType;
                if (!gqlType) switch (f.type) {
                    case 'int32': case 'int64': case 'uint32': case 'uint64': gqlType = 'Int'; break;
                    case 'float': case 'double': gqlType = 'Float'; break;
                    case 'bool': gqlType = 'Boolean'; break;
                    case 'message': gqlType = (f.messageType && f.messageType.name) || 'JSON'; break;
                    default: gqlType = 'String';
                }
                if (f.isRepeated) gqlType = '[' + gqlType + '!]';
                if (f.required) gqlType += '!';
                return '$' + f.name + ': ' + gqlType;
            }).join(', ') + ')';
        }
        line += ' {\n  ' + name;
        if (fields.length > 0) {
            line += '(' + fields.map(function (f) { return f.name + ': $' + f.name; }).join(', ') + ')';
        }

        // #924 - a field returning a scalar or an enum takes no selection
        // set; discovery marks it graphql.Leaf, as for the server builder.
        if (selectedMethod.outputType && selectedMethod.outputType.fullName === 'graphql.Leaf') {
            return line + '\n}';
        }

        // Use the visual selection-set picker if the method has a non-empty
        // discovered output type. Falls back to __typename when nothing is
        // selected (or the schema didn't expose the return type).
        var sels = getGraphQLSelections();
        var selBody = buildGraphQLSelectionSet(selectedMethod.outputType, sels, '', '    ');
        line += ' {\n' + selBody + '\n  }\n}';
        return line;
    }

    function getGraphQLQuery() {
        var key = graphqlMethodKey();
        if (graphqlQueryOverrides[key] !== undefined) return graphqlQueryOverrides[key];
        return buildGraphQLDefaultQuery();
    }

    // Wrap variables JSON + the (possibly user-edited) operation string into
    // the standard GraphQL request shape. The plugin recognises this shape
    // and forwards the query verbatim instead of regenerating it.
    function wrapAsGraphQLRequest(variablesJson) {
        var query = getGraphQLQuery();
        var vars = {};
        try {
            var parsed = JSON.parse(variablesJson || '{}');
            if (parsed && typeof parsed === 'object') vars = parsed;
        } catch (e) { /* keep empty */ }
        return JSON.stringify({ query: query, variables: vars });
    }

    // ---- WebSocket helpers ----
    function isWebSocketMethod(service) {
        service = service || selectedService;
        return service && service.source === 'websocket';
    }

    // Inspect a stream message envelope and return its frame type ('text',
    // 'binary', 'close', 'error') if the JSON looks like a WebSocket frame.
    // Used by the response viewer to render a coloured badge per message.
    // Per-plugin enable toggle. Reads from localStorage under the same
    // key namespace as every other plugin setting
    // ('bowire_plugin_<id>_enabled'); missing means enabled by default
    // so installing a new plugin is visible immediately. Consumers:
    // - Settings → Plugins section (render + write)
    // - renderPluginSettings category list (hide disabled plugins)
    // - render-env-auth protocol filter suggestions (hide chips)
    // - landing-page protocol switcher (hide buttons)
    // - api.js services list (drop services from disabled plugins)
    function isProtocolEnabled(id) {
        try {
            var stored = localStorage.getItem('bowire_plugin_' + id + '_enabled');
            return stored !== 'false';
        } catch (e) { return true; }
    }

    function setProtocolEnabled(id, enabled) {
        try {
            localStorage.setItem('bowire_plugin_' + id + '_enabled', enabled ? 'true' : 'false');
        } catch (e) { /* storage full / private mode — toggle won't persist, render still works */ }
    }

    // Returns the subset of `protocols` (the global loaded at boot) that
    // the user has not disabled. Use this anywhere you render a list of
    // plugins for the user; the full `protocols` array stays available
    // for code that needs the authoritative list (plugin settings
    // category sidebar, about dialog, etc.).
    function enabledProtocols() {
        return protocols.filter(function (p) { return isProtocolEnabled(p.id); });
    }

    function detectWebSocketFrameType(data) {
        if (!data || typeof data !== 'string') return null;
        try {
            var parsed = JSON.parse(data);
            if (parsed && typeof parsed === 'object' && typeof parsed.type === 'string') {
                if (parsed.type === 'text' || parsed.type === 'binary' || parsed.type === 'close' || parsed.type === 'error') {
                    return parsed.type;
                }
            }
        } catch (e) { /* not JSON */ }
        return null;
    }

    // Recognise the JSON envelope that the Bowire.Protocol.Udp plugin
    // emits on its InvokeStreamAsync feed. Envelope shape:
    //   { source, bytes, text?, raw }
    // Distinct from the DIS envelope (no pduType / pduTypeId) so the
    // two detectors stay orthogonal and the stream-output renderer can
    // pick the right preview for each.
    function detectUdpDatagram(data) {
        if (!data || typeof data !== 'string') return null;
        var trimmed = data.trim();
        if (trimmed.length === 0 || trimmed.charAt(0) !== '{') return null;
        try {
            var parsed = JSON.parse(trimmed);
            if (!parsed || typeof parsed !== 'object') return null;
            if (typeof parsed.source !== 'string') return null;
            if (typeof parsed.raw !== 'string') return null;
            if (typeof parsed.bytes !== 'number') return null;
            // DIS envelopes also carry raw + bytes but add pduType /
            // pduTypeId — if those are present, leave detection to the
            // DIS path.
            if (typeof parsed.pduType === 'string') return null;
            return {
                source: parsed.source,
                bytes: parsed.bytes,
                text: typeof parsed.text === 'string' ? parsed.text : null,
                raw: parsed.raw
            };
        } catch (e) { /* not JSON */ }
        return null;
    }

    // Recognise the JSON envelope that the Bowire.Protocol.Dis plugin
    // emits on its InvokeStreamAsync feed. Returns the decoded envelope
    // fields (pduType / entityId / marking / force / entityType / raw /
    // bytes) or null when the message is not a DIS envelope. The list
    // item and detail pane use this to show a DIS-specific badge and
    // pretty-format the preview line.
    function detectDisPdu(data) {
        if (!data || typeof data !== 'string') return null;
        var trimmed = data.trim();
        if (trimmed.length === 0 || trimmed.charAt(0) !== '{') return null;
        try {
            var parsed = JSON.parse(trimmed);
            if (!parsed || typeof parsed !== 'object') return null;
            if (typeof parsed.pduType !== 'string') return null;
            if (typeof parsed.pduTypeId !== 'number') return null;
            if (typeof parsed.raw !== 'string') return null;
            return {
                pduType: parsed.pduType,
                pduTypeId: parsed.pduTypeId,
                protocolVersion: parsed.protocolVersion,
                exerciseId: parsed.exerciseId,
                length: parsed.length,
                entityId: parsed.entityId,
                marking: parsed.marking,
                force: parsed.force,
                entityType: parsed.entityType,
                bytes: parsed.bytes,
                raw: parsed.raw
            };
        } catch (e) { /* not JSON */ }
        return null;
    }

    // Recognise the JSON envelope that the Bowire.Protocol.Surgewave plugin
    // emits on `surgewave://embedded` streams — a superset of the normal
    // consume envelope with an `event` kind string plus broker-scoped
    // fields (principal, reason, consumers[]). Returns the decoded
    // fields used by the badge renderer, or null when the message
    // isn't a tap event.
    //
    // The `event` field (produced/consumed/rejected/rebalanced) is the
    // unambiguous discriminator — the Kafka / non-tap Surgewave envelopes
    // don't carry it.
    function detectSurgewaveTapEvent(data) {
        if (!data || typeof data !== 'string') return null;
        var trimmed = data.trim();
        if (trimmed.length === 0 || trimmed.charAt(0) !== '{') return null;
        try {
            var parsed = JSON.parse(trimmed);
            if (!parsed || typeof parsed !== 'object') return null;
            if (typeof parsed.event !== 'string') return null;
            var kind = parsed.event.toLowerCase();
            if (kind !== 'produced' && kind !== 'consumed' &&
                kind !== 'rejected' && kind !== 'rebalanced') return null;
            return {
                event: kind,
                topic: typeof parsed.topic === 'string' ? parsed.topic : null,
                partition: typeof parsed.partition === 'number' ? parsed.partition : null,
                offset: typeof parsed.offset === 'number' ? parsed.offset : null,
                principal: typeof parsed.principal === 'string' ? parsed.principal : null,
                reason: typeof parsed.reason === 'string' ? parsed.reason : null,
                consumers: Array.isArray(parsed.consumers) ? parsed.consumers : null,
                value: typeof parsed.value === 'string' ? parsed.value : null,
                bytes: typeof parsed.bytes === 'number' ? parsed.bytes : null
            };
        } catch (e) { /* not JSON */ }
        return null;
    }

    // True when a parsed unary response object carries a non-empty
    // GraphQL `errors` array. Used to render a warning banner above the
    // response body.
    function detectGraphQLErrors(jsonText) {
        if (!isGraphQLMethod() || !jsonText) return null;
        try {
            var parsed = JSON.parse(jsonText);
            if (parsed && typeof parsed === 'object' && Array.isArray(parsed.errors) && parsed.errors.length > 0) {
                return parsed.errors;
            }
        } catch (e) { /* not JSON */ }
        return null;
    }

    // ---- MCP helpers ----
    function isMcpMethod() {
        return selectedService && selectedService.source === 'mcp';
    }

    // Per-method preference: show the unwrapped tool content or the raw
    // JSON-RPC envelope. Defaults to "unwrapped" because the envelope is
    // mostly noise — users typically want to see the tool's actual output.
    let mcpRawEnvelope = false;

    // MCP tool responses are wrapped as `{ content: [{ type, text|...}, ...], isError? }`
    // — concat all text items into a single string for the primary view.
    // Returns null when the body isn't an MCP envelope (e.g. resources/read,
    // prompts/get, or anything else) so the caller falls back to raw JSON.
    function detectMcpContent(jsonText) {
        if (!isMcpMethod() || !jsonText) return null;
        try {
            var parsed = JSON.parse(jsonText);
            if (!parsed || typeof parsed !== 'object') return null;
            if (!Array.isArray(parsed.content)) return null;

            var parts = [];
            var hasNonText = false;
            for (var i = 0; i < parsed.content.length; i++) {
                var item = parsed.content[i];
                if (item && item.type === 'text' && typeof item.text === 'string') {
                    parts.push(item.text);
                } else {
                    hasNonText = true;
                    parts.push(JSON.stringify(item, null, 2));
                }
            }

            return {
                text: parts.join('\n'),
                isError: parsed.isError === true,
                hasNonText: hasNonText,
                count: parsed.content.length
            };
        } catch (e) {
            return null;
        }
    }

    // Convert the editor's text content (or a pending file payload) into the
    // typed frame envelope the WebSocket plugin recognises on the wire.
    function wrapAsWebSocketFrame(rawText) {
        if (websocketFrameType === 'binary') {
            if (websocketPendingBinary) {
                var payload = websocketPendingBinary;
                websocketPendingBinary = null;
                return JSON.stringify({ type: 'binary', base64: payload });
            }
            // Treat the editor text as the bytes to encode (UTF-8 → base64).
            try {
                var bytes = new TextEncoder().encode(rawText || '');
                var bin = '';
                for (var i = 0; i < bytes.length; i++) bin += String.fromCharCode(bytes[i]);
                return JSON.stringify({ type: 'binary', base64: btoa(bin) });
            } catch (e) {
                return JSON.stringify({ type: 'binary', base64: '' });
            }
        }
        return JSON.stringify({ type: 'text', text: rawText || '' });
    }

    async function channelConnect() {
        var S = activeState();
        if (!selectedMethod || !selectedService) return;
        if (S.duplexConnected) return;
        // The handlers below run long after this returns, possibly with
        // another tab in front. They belong to the method that opened
        // the channel, so read it once here rather than off the globals
        // at event time.
        var chanSvc = selectedService.name;
        var chanMethod = selectedMethod.name;
        var chanMethodType = selectedMethod.methodType;

        S.channelError = null;
        S.streamMessages = [];
        // Reset stream UI state for the channel run.
        streamSelectedIndex = null;
        streamAutoScroll = true;
        streamDetailMaximized = false;
        S.responseData = null;
        S.responseError = null;
        S.statusInfo = null;

        // Collect metadata from the metadata tab + apply auth helper from active env
        var metadataRows = $$('.bowire-metadata-row', focusedSurfaceEl());
        // #208 Phase 5 — prefetch async vars referenced in connect metadata
        // (e.g. Authorization: Bearer {{keyring.api/token}}) before the
        // substitution pass, mirroring the unary path in execute.js.
        var metadataTemplates = [];
        for (var mpi = 0; mpi < metadataRows.length; mpi++) {
            var mpInputs = metadataRows[mpi].querySelectorAll('.bowire-metadata-input');
            if (mpInputs.length === 2 && mpInputs[1].value) metadataTemplates.push(mpInputs[1].value);
        }
        if (metadataTemplates.length > 0) {
            if (typeof window.bowirePrefetchAiVars === 'function') {
                try { await window.bowirePrefetchAiVars(metadataTemplates); } catch (e) { console.warn('[ai-prefetch] channel connect failed', e); }
            }
            if (typeof window.bowirePrefetchKeyringVars === 'function') {
                try { await window.bowirePrefetchKeyringVars(metadataTemplates); } catch (e) { console.warn('[keyring-prefetch] channel connect failed', e); }
            }
            if (typeof window.bowirePrefetchSecretSourceVars === 'function') {
                try { await window.bowirePrefetchSecretSourceVars(metadataTemplates); } catch (e) { console.warn('[secret-source-prefetch] channel connect failed', e); }
            }
        }
        var channelMetadata = {};
        for (var ri = 0; ri < metadataRows.length; ri++) {
            var inputs = metadataRows[ri].querySelectorAll('.bowire-metadata-input');
            if (inputs.length === 2 && inputs[0].value.trim()) {
                channelMetadata[inputs[0].value.trim()] = substituteVars(inputs[1].value);
            }
        }
        channelMetadata = await applyAuth(channelMetadata);
        var hasMetadata = Object.keys(channelMetadata).length > 0;
        // #253 — snapshot the invocation URL at channel-open; the recorder
        // step below runs when the channel closes, long after any method
        // switch, and must label the host the channel actually opened on.
        var _sentInvocationUrl = (typeof invocationUrlFor === 'function'
            ? invocationUrlFor(selectedService, selectedMethod)
            : (selectedService && selectedService.originUrl)) || (serverUrls[0] || null);

        try {
            // The workspace rides along like on invoke: its network settings
            // (proxy, CA bundle - #680) apply to the connection being opened.
            var _chUrl = serverUrlParamForService(selectedService, false, selectedMethod);
            var resp = await fetch(config.prefix + '/api/channel/open' + _chUrl + workspaceParam(_chUrl.length > 0), {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    service: selectedService.name,
                    method: selectedMethod.name,
                    protocol: (selectedService && selectedService.source) || selectedProtocol || undefined,
                    metadata: hasMetadata ? channelMetadata : undefined,
                    // #1002 - the plugin cannot always look the method up.
                    methodType: chanMethodType || undefined
                })
            });

            var fullName = selectedService.name + '/' + selectedMethod.name;

            var result = await resp.json();
            if (result.title) {
                var msg = problemTitle(result);
                S.channelError = msg;
                addConsoleEntry({ type: 'error', method: fullName, statusKey: 'console.status.channelOpenFailed', body: msg });
                toast(t('channel.openFailed', { reason: msg }), 'error');
                render();
                return;
            }

            S.duplexChannelId = result.channelId;
            S.duplexConnected = true;
            // Preserve the negotiated sub-protocol (WebSocket only; the
            // other channel protocols return null) under a reserved
            // metadata key. The mock's WebSocket replayer reads this
            // back so its AcceptWebSocketAsync(subProtocol) call mirrors
            // the original handshake — clients that pin a sub-protocol
            // connect successfully.
            if (result.subProtocol) {
                channelMetadata = Object.assign({}, channelMetadata, { _subprotocol: result.subProtocol });
            }
            markJobActive(chanSvc, chanMethod);
            S.sentCount = 0;
            S.receivedCount = 0;
            S.streamMessages = [];
            S.sentMessages = [];
            S.channelStartMs = (typeof performance !== 'undefined' && performance.now)
                ? performance.now() : Date.now();
            S.statusInfo = { status: 'Connected', durationMs: 0 };  // i18n-exempt: status label, carried on the console entry and the run summary
            addConsoleEntry({ type: 'channel', method: fullName, status: 'Connected', bodyKey: 'console.body.channelOpened' });  // i18n-exempt: status token, and what the row's colour is decided on

            // Start SSE listener for responses
            var sseUrl = config.prefix + '/api/channel/' + S.duplexChannelId + '/responses';
            // A local for the handlers: S.duplexSseSource may be another
            // source, or null, by the time they run.
            var es = new EventSource(sseUrl);
            S.duplexSseSource = es;
            // Mirror into the cross-method subscription registry so the
            // statusbar pill counts duplex / client-streaming channels
            // alongside server-streaming SSE subscriptions.
            registerSubscription(chanSvc, chanMethod,
                selectedMethod.methodType === 'Duplex' ? 'duplex' : 'client',
                es);

            es.onmessage = function (event) {
                try {
                    var parsed = JSON.parse(event.data);
                    // Phase 3.1 — mint the same `${service}/${method}#${index}`
                    // frame id the unary streaming path produces so a
                    // duplex channel's frames can be selected and the
                    // map widget reacts identically.
                    var frameIndex = (typeof parsed.index === 'number') ? parsed.index : S.streamMessages.length;
                    if (parsed.id === undefined) {
                        parsed.id = (selectedService ? selectedService.name : 'duplex')
                            + '/' + (selectedMethod ? selectedMethod.name : 'channel')
                            + '#' + frameIndex;
                    }
                    S.streamMessages.push(parsed);
                    if (parsed && parsed.data !== undefined) captureResponse(parsed.data);
                    addConsoleEntry({ type: 'stream', method: fullName, body: parsed.data || event.data });
                    S.receivedCount++;
                    markSubscriptionFrame(chanSvc, chanMethod);
                    // Fast-path: append-only DOM update on the streaming output
                    // instead of a full app re-render per message. Falls back
                    // to render() for the first message (container not built
                    // yet) and on first messages after channel reconnects.
                    //
                    // #1127 — before the dispatch, as on a server stream
                    // (api.js): the first frame's render is what mounts the
                    // widget pane and its `bowire:stream-message` listener, so
                    // a frame dispatched first would reach no viewer.
                    streamFrameArrived(S);
                    if (window.__bowireExtFramework) {
                        window.__bowireExtFramework.dispatchStreamMessage(parsed);
                    }
                    // Flash received counter
                    // #696 — stays on a frame: restarts a CSS flash, forced reflow and all.
                    requestAnimationFrame(function () {
                        var el = document.querySelector('.bowire-counter-received');
                        if (el) {
                            el.classList.remove('bowire-counter-flash');
                            void el.offsetWidth; // force reflow
                            el.classList.add('bowire-counter-flash');
                        }
                    });
                } catch (e) {
                    var fbIdx = S.streamMessages.length;
                    S.streamMessages.push({
                        index: fbIdx,
                        id: (selectedService ? selectedService.name : 'duplex')
                            + '/' + (selectedMethod ? selectedMethod.name : 'channel')
                            + '#' + fbIdx,
                        data: event.data
                    });
                    S.receivedCount++;
                    streamFrameArrived(S);
                }
            };

            es.addEventListener('done', function (event) {
                var doneData = {};
                try { doneData = JSON.parse(event.data); } catch (e) {}
                S.statusInfo = {
                    status: 'Completed',  // i18n-exempt: status label, carried on the console entry and the run summary
                    durationMs: doneData.durationMs || 0
                };
                S.duplexConnected = false;
                es.close();
                if (S.duplexSseSource === es) S.duplexSseSource = null;
                unregisterSubscription(chanSvc, chanMethod);
                addConsoleEntry({
                    type: 'channel', method: fullName, status: 'Completed',  // i18n-exempt: status token, and what the row's colour is decided on
                    durationMs: doneData.durationMs || 0,
                    bodyKey: 'console.body.channelFrames',
                    bodyParams: { sent: S.sentCount, received: S.receivedCount }
                });

                addHistory({
                    service: chanSvc,
                    method: chanMethod,
                    methodType: chanMethodType,
                    body: '(channel: ' + S.sentCount + ' sent, ' + S.receivedCount + ' received)',  // i18n-exempt: stands in for a request body in stored data — history, .bww export, HAR, mock replay
                    messages: [],
                    status: 'OK',
                    durationMs: doneData.durationMs || 0
                });

                // Recorder hook — channel runs are flagged with their actual
                // method type so replayRecording skips them (channels need
                // their own multi-roundtrip dispatch). Captured for HAR /
                // log purposes AND for Phase-2 mock replay: sentMessages /
                // receivedMessages carry per-frame timestampMs so the mock
                // can reproduce the duplex cadence on replay.
                bowireCaptureStep({
                    protocol: (selectedService && selectedService.source) || selectedProtocol || 'grpc',
                    service: selectedService.name,
                    method: selectedMethod.name,
                    methodType: selectedMethod.methodType,
                    serverUrl: _sentInvocationUrl,
                    body: '(channel: ' + S.sentCount + ' sent, ' + S.receivedCount + ' received)',  // i18n-exempt: stands in for a request body in stored data — history, .bww export, HAR, mock replay
                    messages: [],
                    metadata: (channelMetadata && Object.keys(channelMetadata).length > 0) ? channelMetadata : null,
                    status: 'OK',
                    durationMs: doneData.durationMs || 0,
                    response: null,
                    sentMessages: S.sentMessages.slice(),
                    receivedMessages: S.streamMessages.slice(),
                    // Populated for WebSocket (path + GET) so the Phase-2e
                    // mock-server matcher can pair incoming upgrade requests
                    // with the recorded channel step. Other duplex protocols
                    // (SignalR hub methods, MCP bidirectional) don't carry
                    // an HTTP-path identity; they stay null here.
                    httpPath: selectedMethod?.httpPath || null,
                    httpVerb: selectedMethod?.httpMethod || null
                });

                render();
            });

            es.addEventListener('error', function () {
                if (es.readyState === EventSource.CLOSED) return;
                S.channelError = 'Channel stream error.';
                S.statusInfo = { status: 'Error', durationMs: 0 };  // i18n-exempt: status label, carried on the console entry and the run summary
                S.duplexConnected = false;
                markSubscriptionError(chanSvc, chanMethod, t('console.body.channelStreamError'));
                if (S.duplexSseSource === es) {
                    es.close();
                    S.duplexSseSource = null;
                }
                unregisterSubscription(chanSvc, chanMethod);
                addConsoleEntry({ type: 'error', method: fullName, status: 'Error', bodyKey: 'console.body.channelStreamError' });  // i18n-exempt: status token, and what the row's colour is decided on
                render();
            });

            render();
            toast(t('channel.opened'), 'success');
        } catch (e) {
            S.channelError = e.message;
            addConsoleEntry({ type: 'error', method: (selectedService.name + '/' + selectedMethod.name), statusKey: 'console.status.channelOpenFailed', body: e.message });
            toast(t('channel.openFailed', { reason: e.message }), 'error');
            render();
        }
    }

    async function channelSend() {
        var S = activeState();
        if (!S.duplexConnected || !S.duplexChannelId) return;

        // Get the current message from the editor or form
        var message;
        if (S.requestInputMode === 'form' && selectedMethod && selectedMethod.inputType) {
            // Same validation as the unary path so duplex/client-streaming
            // sends don't fire half-built messages at the channel.
            var channelErrors = validateForm(activeState(), selectedMethod.inputType, '');
            if (Object.keys(channelErrors).length > 0) {
                formValidationErrors = channelErrors;
                var n = Object.keys(channelErrors).length;
                // #688 - one message, two shapes.
toast(t(n === 1 ? 'rb.validationErrorsOne' : 'rb.validationErrorsMany',
    { count: n }), 'error');
                render();
                return;
            }
            formValidationErrors = {};
            syncFormToJson(S);
            message = S.requestMessages[0] || '{}';
        } else {
            var editor = $('.bowire-editor', focusedSurfaceEl()) || $('.bowire-message-editor', focusedSurfaceEl());
            message = editor ? editor.value || '{}' : '{}';
        }
        // #208 Phase 5 — per-frame resolution for streaming sends. The
        // sync sources (runtime.*, env, prev, secret + the ai/keyring
        // caches) already re-resolve on every frame because substituteVars
        // runs below per send. The async sources (ai.* / keyring.*) need a
        // prefetch first — the unary path does this in execute.js, but a
        // duplex / client-streaming frame goes out through here, so mirror
        // it so {{ai.…}} / {{keyring.…}} resolve on each frame instead of
        // only the initial connect. No-op unless the frame references one.
        if (typeof window.bowirePrefetchAiVars === 'function') {
            try { await window.bowirePrefetchAiVars([message]); }
            catch (e) { console.warn('[ai-prefetch] channel frame failed', e); }
        }
        if (typeof window.bowirePrefetchKeyringVars === 'function') {
            try { await window.bowirePrefetchKeyringVars([message]); }
            catch (e) { console.warn('[keyring-prefetch] channel frame failed', e); }
        }
        if (typeof window.bowirePrefetchSecretSourceVars === 'function') {
            try { await window.bowirePrefetchSecretSourceVars([message]); }
            catch (e) { console.warn('[secret-source-prefetch] channel frame failed', e); }
        }
        // Substitute ${var} placeholders from active environment
        message = substituteVars(message);

        // WebSocket: wrap raw text or pending binary payload into the typed
        // { type, text/base64 } frame envelope expected by the plugin.
        if (isWebSocketMethod()) {
            var raw = message;
            // The form mode wraps the value as { "data": "..." } — unpack so
            // the user gets the literal text frame they typed instead of a
            // JSON-encoded blob.
            if (S.requestInputMode === 'form') {
                try {
                    var parsed = JSON.parse(message);
                    if (parsed && typeof parsed === 'object' && typeof parsed.data === 'string') raw = parsed.data;
                } catch (e) { /* keep raw */ }
            }
            message = wrapAsWebSocketFrame(raw);
        }

        var sendFullName = selectedService.name + '/' + selectedMethod.name;
        addConsoleEntry({ type: 'send', method: sendFullName, body: message });

        // Record send timestamp relative to channel-open so recordings
        // preserve the client cadence for Phase-2 mock replay. Captured
        // locally (not round-tripped) because the server only echoes the
        // sequence number; the body and exact client-side timing are ours.
        var now = (typeof performance !== 'undefined' && performance.now)
            ? performance.now() : Date.now();
        var offsetMs = Math.round(now - S.channelStartMs);

        try {
            var resp = await fetch(config.prefix + '/api/channel/' + S.duplexChannelId + '/send', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ message: message })
            });

            var result = await resp.json();
            if (result.title) {
                var msg = problemTitle(result);
                addConsoleEntry({ type: 'error', method: sendFullName, statusKey: 'console.status.sendFailed', body: msg });
                toast(t('channel.sendFailed', { reason: msg }), 'error');
                return;
            }

            S.sentCount = result.sequence;
            S.sentMessages.push({ index: S.sentCount - 1, timestampMs: offsetMs, body: message });
            if (selectedService && selectedMethod) {
                markSubscriptionFrame(selectedService.name, selectedMethod.name, 'sent');
            }
            render();

            // Flash sent counter
            // #696 — stays on a frame: restarts a CSS flash, forced reflow and all.
            requestAnimationFrame(function () {
                var el = document.querySelector('.bowire-counter-sent');
                if (el) {
                    el.classList.remove('bowire-counter-flash');
                    void el.offsetWidth;
                    el.classList.add('bowire-counter-flash');
                }
            });
        } catch (e) {
            toast(t('channel.sendFailed', { reason: e.message }), 'error');
        }
    }

    async function channelClose() {
        var S = activeState();
        if (!S.duplexChannelId) return;

        try {
            await fetch(config.prefix + '/api/channel/' + S.duplexChannelId + '/close', {
                method: 'POST'
            });
        } catch (e) {
            // Ignore close errors
        }

        // The SSE 'done' event will handle the rest
    }

    function channelDisconnect() {
        var S = activeState();
        if (S.duplexSseSource) {
            S.duplexSseSource.close();
            S.duplexSseSource = null;
        }
        if (S.duplexChannelId) {
            // Fire-and-forget close
            fetch(config.prefix + '/api/channel/' + S.duplexChannelId + '/close', { method: 'POST' }).catch(function () {});
        }
        S.duplexConnected = false;
        if (selectedService && selectedMethod) {
            markJobDone(selectedService.name, selectedMethod.name);
            unregisterSubscription(selectedService.name, selectedMethod.name);
        }
        S.duplexChannelId = null;
        if (!S.statusInfo || S.statusInfo.status === 'Connected') {
            S.statusInfo = { status: 'Disconnected', durationMs: 0 };  // i18n-exempt: status label, carried on the console entry and the run summary
        }
        render();
    }

