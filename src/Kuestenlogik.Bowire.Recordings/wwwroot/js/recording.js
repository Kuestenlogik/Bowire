    // ---- Recordings ----
    // Postman-style scenario recorder. The user clicks Record, makes a few
    // calls (any protocol — gRPC, REST, GraphQL, WebSocket, MCP, ...), clicks
    // Stop, and the captured sequence becomes a named, replayable recording.
    // The capture hook lives in invokeUnary / invokeStreaming / channelConnect
    // — anywhere addHistory is called we also push the same payload into the
    // active recording when isRecording() is true. Persistence is the same
    // localStorage-cache-with-disk-sync pattern used by environments.

    function isRecording() {
        return recordingActiveId !== null;
    }

    function nextRecordingId() {
        return 'rec_' + Date.now().toString(36) + Math.random().toString(36).slice(2, 6);
    }

    function nextStepId() {
        return 'step_' + Date.now().toString(36) + Math.random().toString(36).slice(2, 6);
    }

    function loadRecordings() {
        try {
            var raw = localStorage.getItem(wsKey(RECORDINGS_KEY));
            var list = raw ? JSON.parse(raw) : [];
            return Array.isArray(list) ? list : [];
        } catch {
            return [];
        }
    }

    function persistRecordings() {
        try {
            localStorage.setItem(wsKey(RECORDINGS_KEY), JSON.stringify(recordingsList));
        } catch { /* localStorage full / disabled — fall through */ }
        scheduleRecordingsDiskSync();
    }

    // Debounced PUT to /api/recordings — same 400ms debounce as environments
    // so the disk file stays in sync without thrashing on every step append.
    var _recordingsDiskSyncTimer = null;
    // #144 Phase 1.6 — append workspaceId so the disk store routes
    // captures into ~/.bowire/workspaces/<wsId>/recordings/. Falls
    // back to empty when the prologue hasn't loaded the workspace
    // yet (very early bootstrap) so the legacy unscoped path
    // applies.
    // #212 Phase 0 — workspace-level storage decision drives every
    // disk-touch point. Two modes: 'disk' (default, source of truth
    // on disk + best-effort localStorage cache) and 'browser-only'
    // (localStorage only). The retired 'disk-only' mode's value
    // (skip localStorage to avoid quota errors) folds into the
    // default disk mode automatically — every localStorage write is
    // already wrapped in try/catch so quota errors degrade silently.
    function _recordingsModeAllowsDisk() {
        try {
            if (typeof getWorkspaceStorageMode === 'function') {
                return getWorkspaceStorageMode() !== 'browser-only';
            }
            if (typeof getRecordingStorageMode === 'function') {
                return getRecordingStorageMode() !== 'browser-only';
            }
        } catch { /* fall through */ }
        return true;
    }
    // Always true now — localStorage is best-effort in disk mode and
    // the source of truth in browser-only mode, so every callsite
    // can write through and let the try/catch around the write
    // handle quota / disabled-storage failure.
    function _recordingsModeAllowsLocalStorage() { return true; }

    // #144 Phase 1.8 — lazy-fetch step bodies for a manifest-only
    // recording. Called when the operator opens a recording's
    // detail view; walks the stepsManifest entries and fetches
    // each step from /api/recordings/<id>/step/<n>, replacing the
    // manifest array with the assembled steps[] in place.
    // Returns a promise so callers can await before reading
    // rec.steps. Idempotent — re-running on a hydrated recording
    // is a no-op.
    function hydrateRecording(rec) {
        if (!rec) return Promise.resolve(rec);
        if (Array.isArray(rec.steps) && rec.steps.length > 0) {
            // Already hydrated; nothing to do.
            return Promise.resolve(rec);
        }
        var manifest = Array.isArray(rec.stepsManifest) ? rec.stepsManifest : [];
        if (manifest.length === 0) {
            rec.steps = [];
            return Promise.resolve(rec);
        }
        var prefix = config.prefix;
        var wsParam = _recordingsWsParam();
        var promises = manifest.map(function (entry, idx) {
            var url = prefix + '/api/recordings/'
                + encodeURIComponent(rec.id) + '/step/' + idx + wsParam;
            return fetch(url)
                .then(function (r) { return r.ok ? r.json() : null; })
                .catch(function () { return null; });
        });
        return Promise.all(promises).then(function (steps) {
            rec.steps = steps.filter(function (s) { return !!s; });
            // Keep stepsManifest around so the operator can switch
            // back to manifest-only view if we add one later.
            return rec;
        });
    }

    // #144 Phase 1.7 — POST a single captured step to the chunked
    // store so capture writes are O(1) per step instead of O(n)
    // rewrites of the entire document. Fire-and-forget; if the
    // request fails the localStorage cache still has the step and
    // the next debounced full-document PUT (triggered by any other
    // mutation) syncs the disk back into shape.
    function appendStepToDisk(rec, step) {
        // #144 Phase 1.7+ — workspace storage-mode gate. When the
        // active workspace opted into 'browser-only', skip every
        // backend write — localStorage is the source of truth.
        if (!_recordingsModeAllowsDisk()) return;
        var url = config.prefix + '/api/recordings/'
            + encodeURIComponent(rec.id) + '/step' + _recordingsWsParam();
        var meta = {
            id: rec.id,
            name: rec.name,
            description: rec.description,
            createdAt: rec.createdAt,
            recordingFormatVersion: rec.recordingFormatVersion,
            schemaSnapshot: rec.schemaSnapshot,
        };
        // #125 Phase 4 — sanitise before the disk write so secret
        // values never land in the recording file. The resolver
        // hands the real value to the upstream; if an API echoes the
        // bearer token back in a response field, this strip prevents
        // the recording from carrying it.
        var safeStep = (typeof sanitiseForExport === 'function')
            ? sanitiseForExport(step) : step;
        fetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ step: safeStep, metadata: meta }),
        }).catch(function () { /* offline — localStorage still has it */ });
    }

    function _recordingsWsParam() {
        try {
            if (typeof activeWorkspaceId === 'string' && activeWorkspaceId) {
                var qs = '?workspaceId=' + encodeURIComponent(activeWorkspaceId);
                // #196 Phase 2.3 — when the active workspace carries a
                // storageRoot override (git-backed checked-out folder),
                // forward it so the backend resolver routes recordings
                // under <storageRoot>/recordings/ instead of the legacy
                // ~/.bowire/workspaces/<id>/recordings/.
                if (typeof getWorkspaceStorageRoot === 'function') {
                    var root = getWorkspaceStorageRoot();
                    if (root) qs += '&storageRoot=' + encodeURIComponent(root);
                }
                return qs;
            }
        } catch { /* ignore */ }
        return '';
    }
    function scheduleRecordingsDiskSync() {
        // Skip the debounced PUT when this workspace is browser-only.
        // localStorage is the source of truth; no backend call.
        if (!_recordingsModeAllowsDisk()) return;
        if (_recordingsDiskSyncTimer) clearTimeout(_recordingsDiskSyncTimer);
        _recordingsDiskSyncTimer = setTimeout(function () {
            _recordingsDiskSyncTimer = null;
            // #125 Phase 4 — sanitise secret values before the
            // full-document PUT. Same contract as appendStepToDisk.
            var safeRecordings = (typeof sanitiseForExport === 'function')
                ? sanitiseForExport(recordingsList) : recordingsList;
            var payload = JSON.stringify({ recordings: safeRecordings });
            fetch(config.prefix + '/api/recordings' + _recordingsWsParam(), {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json' },
                body: payload
            }).catch(function () { /* offline — localStorage still has it */ });
        }, 400);
    }

    // Pull recordings from disk on init so the list survives browser changes
    // and CLI usage. The disk file wins over the localStorage cache (the
    // localStorage cache only matters for instant updates between roundtrips).
    function loadRecordingsFromDisk() {
        if (!_recordingsModeAllowsDisk()) {
            // Browser-only workspace: skip the disk fetch and read
            // the localStorage cache directly. Cleaner than a fetch
            // that'd be a no-op anyway.
            try { recordingsList = loadRecordings(); }
            catch { recordingsList = []; }
            return Promise.resolve();
        }
        // #212 Phase 0 — disk mode unified. Initial fetch grabs the
        // recordings from /api/recordings; localStorage write is
        // best-effort (try/catch). The old 'disk-only' manifest-only
        // optimisation moves to #144 Phase 2 — there it stays as an
        // internal optimisation triggered by recordings size, not as
        // a user-facing mode.
        var url = config.prefix + '/api/recordings' + _recordingsWsParam();
        return fetch(url)
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (data) {
                if (data && Array.isArray(data.recordings)) {
                    recordingsList = data.recordings;
                    try { localStorage.setItem(wsKey(RECORDINGS_KEY), JSON.stringify(recordingsList)); } catch { /* quota / disabled — fall through */ }
                } else {
                    recordingsList = loadRecordings();
                }
            })
            .catch(function () {
                recordingsList = loadRecordings();
            });
    }

    function startRecording(name) {
        // Recordings are workspace-scoped (wsKey() persists under
        // bowire_ws_<id>_recordings). Without an active workspace
        // wsKey() routes to an 'orphan' namespace that the operator
        // has no UI to browse — the recording IS captured but lands
        // somewhere invisible. Same gate-spirit as the env-create
        // disable in the topbar dropdown: don't start a flow whose
        // result has nowhere to land.
        if (!activeWorkspaceId) {
            if (typeof toast === 'function') {
                toast(t('rec.needWorkspace'), 'error');
            }
            return;
        }
        // If the most recent recording is empty (0 steps), reuse it
        // instead of piling another empty 'Recording <timestamp>'
        // entry onto the list. Operators who tap Start Recording
        // several times in a row before capturing anything were
        // ending up with multiple stale 0-step entries in the
        // Recordings sidebar — now they get one slot that resets
        // its name + activates again.
        var lastIdx = recordingsList.length - 1;
        var lastEmpty = lastIdx >= 0
            && (!recordingsList[lastIdx].steps || recordingsList[lastIdx].steps.length === 0)
            ? recordingsList[lastIdx]
            : null;
        if (lastEmpty) {
            if (name) lastEmpty.name = name;
            else lastEmpty.name = 'Recording ' + new Date().toLocaleString();
            lastEmpty.createdAt = Date.now();
            recordingActiveId = lastEmpty.id;
            persistRecordings();
            addConsoleEntry({ type: 'response', method: lastEmpty.name, statusKey: 'console.status.recordingResumedEmpty' });
            render();
            return;
        }
        var rec = {
            id: nextRecordingId(),
            name: name || ('Recording ' + new Date().toLocaleString()),
            description: '',
            createdAt: Date.now(),
            // Forward-looking version tag — bumped when later phases add
            // fields the mock depends on. v1 = Phase-1a (REST unary only);
            // v2 = Phase-1b (adds responseBinary for gRPC-unary replay).
            // The mock-server loader accepts the versions it was built for
            // and rejects anything newer. See docs/concepts/mock-server-phase1.md.
            recordingFormatVersion: 2,
            // Phase-5 schema sidecar — accumulated as steps arrive so the
            // recording remembers which annotations the workbench saw
            // active for each (service, method) at capture time. Replay
            // mounts widgets off the sidecar instead of the replayer's
            // local annotation store, so a recording made by one user
            // renders identically for another whose annotations differ.
            schemaSnapshot: { annotations: [] },
            steps: []
        };
        recordingsList.push(rec);
        recordingActiveId = rec.id;
        persistRecordings();
        addConsoleEntry({ type: 'response', method: rec.name, statusKey: 'console.status.recordingStarted' });
        // #194 — toast the create so the operator gets immediate
        // confirmation + a 4 s Undo affordance. logAction joins the
        // workbench-wide action log so Ctrl/Cmd+Z + the Activity drawer
        // also surface 'Created recording "<name>"'. Mirrors the
        // soft-delete-to-trash pattern: undo routes through deleteRecording()
        // (which moves the entry to recordingsTrash) and redo restores
        // via the same path the recording-delete resolver uses.
        // deleteRecording does not itself call recordAction so the undo
        // path can't loop back into the log.
        if (typeof toast === 'function') {
            var _recId = rec.id;
            var _recName = rec.name;
            toast(t('rec.created', { name: _recName }), 'info', {
                undo: function () {
                    if (typeof deleteRecording === 'function') deleteRecording(_recId);
                    if (typeof render === 'function') render();
                },
                logAction: {
                    kind: 'recording-create',
                    rail: 'recordings',
                    titleKey: 'actionLog.recordingCreated',
                    titleParams: { name: _recName },
                    undoSpec: { recordingId: _recId },
                    // Mirror the recording-create resolver (prologue.js)
                    // so in-session Ctrl+Shift+Z restores from trash
                    // without having to wait for a reload to wire it.
                    redo: function () {
                        if (!Array.isArray(recordingsList)) return;
                        if (recordingsList.find(function (r) { return r.id === _recId; })) return;
                        if (!Array.isArray(recordingsTrash)) return;
                        for (var i = 0; i < recordingsTrash.length; i++) {
                            var trashed = recordingsTrash[i];
                            if (!trashed || !trashed.entry || trashed.entry.id !== _recId) continue;
                            var idx = (typeof trashed.originalIdx === 'number')
                                ? Math.min(trashed.originalIdx, recordingsList.length)
                                : recordingsList.length;
                            recordingsList.splice(idx, 0, trashed.entry);
                            recordingsTrash.splice(i, 1);
                            if (typeof persistRecordings === 'function') persistRecordings();
                            if (typeof persistRecordingsTrash === 'function') persistRecordingsTrash();
                            break;
                        }
                        if (typeof render === 'function') render();
                    }
                }
            });
        }
        render();
    }

    // Resume capturing into an existing recording — new requests
    // get appended to its steps list instead of starting a fresh
    // entry. Idempotent: re-targeting the currently-active recording
    // is a no-op; pointing at a finalised one re-arms the capture
    // hook. Used by the Recordings sidebar's "Continue" affordance.
    function continueRecording(id) {
        var rec = recordingsList.find(function (r) { return r.id === id; });
        if (!rec) return;
        recordingActiveId = rec.id;
        if (typeof recordingManagerSelectedId !== 'undefined') {
            recordingManagerSelectedId = rec.id;
        }
        persistRecordings();
        addConsoleEntry({ type: 'response', method: rec.name, statusKey: 'console.status.recordingResumed' });
        render();
    }

    // Rename a saved recording — used by both the sidebar inline
    // rename affordance and the context menu's "Rename…" entry.
    // Silently ignores blank names so the caller can do
    // `if (!renameRecording(id, newName)) toast(...)` without
    // checking the prompt result twice.
    function renameRecording(id, name) {
        var trimmed = String(name || '').trim();
        if (!trimmed) return false;
        var rec = recordingsList.find(function (r) { return r.id === id; });
        if (!rec) return false;
        rec.name = trimmed;
        persistRecordings();
        render();
        return true;
    }

    // Project a recording's captured steps onto Collection-item
    // shape — each unary step becomes one item, channel / streaming
    // steps are skipped (collections only know unary today). Returns
    // the items so callers can route them either into an existing
    // collection or a freshly-created one.
    function recordingToCollectionItems(rec) {
        if (!rec || !Array.isArray(rec.steps)) return [];
        var out = [];
        rec.steps.forEach(function (s) {
            if (s.methodType && s.methodType !== 'Unary') return;
            out.push({
                service: s.service,
                method: s.method,
                methodType: s.methodType || 'Unary',
                protocol: s.protocol,
                body: s.body || (Array.isArray(s.messages) ? s.messages[0] : '{}'),
                messages: Array.isArray(s.messages) ? s.messages.slice() : undefined,
                metadata: s.metadata || null,
                serverUrl: s.serverUrl || null
            });
        });
        return out;
    }

    function stopRecording() {
        var rec = recordingsList.find(function (r) { return r.id === recordingActiveId; });
        var name = rec ? rec.name : 'Recording';
        var stepCount = rec ? rec.steps.length : 0;
        recordingActiveId = null;
        // If the recording captured zero steps, drop it instead of
        // saving an empty entry the operator would just have to
        // clean up later. Matches the 'reuse latest empty' behaviour
        // in startRecording — empty slots are noise, not state.
        if (rec && stepCount === 0) {
            var idx = recordingsList.indexOf(rec);
            if (idx >= 0) recordingsList.splice(idx, 1);
            if (recordingManagerSelectedId === rec.id) recordingManagerSelectedId = null;
        }
        persistRecordings();
        if (stepCount === 0) {
            addConsoleEntry({ type: 'response', method: name, statusKey: 'console.status.recordingDropped' });
        } else {
            addConsoleEntry({
                type: 'response', method: name,
                statusKey: stepCount === 1
                    ? 'console.status.recordingStopped.one' : 'console.status.recordingStopped.many',
                statusParams: { count: stepCount }
            });
        }
        render();
    }

    /**
     * Append a captured step to the currently active recording. Called from
     * the addHistory call sites in invokeUnary / invokeStreaming /
     * channelConnect — same payload, just routed into the recording too.
     * Silent no-op when there is no active recording.
     */
    function captureRecordingStep(entry) {
        if (!isRecording()) return;
        var rec = recordingsList.find(function (r) { return r.id === recordingActiveId; });
        if (!rec) return;
        var step = Object.assign({
            id: nextStepId(),
            capturedAt: Date.now()
        }, entry);
        rec.steps.push(step);
        // Phase-5 schema-snapshot accumulation — fold the cached effective
        // annotations for (entry.service, entry.method) into the recording's
        // sidecar. The cache is populated by extensions.js whenever the
        // workbench fetches /api/semantics/effective for a method; if the
        // method has never been opened (no widgets mounted) the cache may
        // be empty and the snapshot just skips that pair. De-dupes by the
        // four-dimensional addressing tuple so re-recording the same
        // method twice doesn't double-count.
        try {
            mergeRecordingSchemaSnapshot(rec, entry.service, entry.method);
        } catch (_) { /* snapshot is a side-channel — recording stays valid */ }
        // #144 Phase 1.7 — append the single step via POST instead of
        // PUT-ing the whole list. localStorage still gets the updated
        // recordingsList for instant-render + offline fallback, but
        // the disk hit goes through the chunked-store append path —
        // O(1) write per step instead of O(n) rewrite of the entire
        // document. The debounced PUT still triggers as a safety net
        // for the case where the per-step POST fails (offline,
        // server hiccup); it then re-syncs the whole list.
        if (_recordingsModeAllowsLocalStorage()) {
            try { localStorage.setItem(wsKey(RECORDINGS_KEY), JSON.stringify(recordingsList)); markSaved('recordings'); }
            catch (e) { markSaveFailed('recordings', e); }
        }
        appendStepToDisk(rec, step);
        // Don't re-render here — addHistory's caller already calls render()
        // after the response has been processed.
    }

    function mergeRecordingSchemaSnapshot(rec, service, method) {
        if (!rec || !service || !method) return;
        if (!rec.schemaSnapshot) rec.schemaSnapshot = { annotations: [] };
        if (!Array.isArray(rec.schemaSnapshot.annotations)) rec.schemaSnapshot.annotations = [];

        // Walk the JS-side effective-cache populated by extensions.js. The
        // cache is keyed by (service, method) and shaped exactly like the
        // /api/semantics/effective response. When the workbench hasn't
        // touched this method yet the cache is empty; we leave the
        // sidecar untouched rather than firing a synchronous fetch from
        // the recorder.
        var cached = (window.__bowireExtFramework
            && typeof window.__bowireExtFramework.effectiveCacheFor === 'function')
            ? window.__bowireExtFramework.effectiveCacheFor(service, method)
            : null;
        if (!cached || !Array.isArray(cached)) return;

        // Index existing entries so the merge stays O(annotations) instead
        // of O(annotations²) on long recordings.
        var seen = {};
        for (var i = 0; i < rec.schemaSnapshot.annotations.length; i++) {
            var a = rec.schemaSnapshot.annotations[i];
            seen[a.service + '/' + a.method + '/' + (a.messageType || '*') + '/' + a.jsonPath] = true;
        }
        for (var j = 0; j < cached.length; j++) {
            var n = cached[j];
            if (!n || !n.jsonPath) continue;
            var k = service + '/' + method + '/' + (n.messageType || '*') + '/' + n.jsonPath;
            if (seen[k]) continue;
            rec.schemaSnapshot.annotations.push({
                service: service,
                method: method,
                messageType: n.messageType || '*',
                jsonPath: n.jsonPath,
                semantic: n.semantic
            });
            seen[k] = true;
        }
    }

    function deleteRecording(id) {
        var idx = recordingsList.findIndex(function (r) { return r.id === id; });
        if (idx < 0) return;
        var removed = recordingsList[idx];
        recordingsList.splice(idx, 1);
        if (recordingActiveId === id) recordingActiveId = null;
        if (recordingManagerSelectedId === id) recordingManagerSelectedId = null;
        persistRecordings();
        // Soft-delete: route the entry through recordingsTrash so the
        // 'Recently deleted' section at the bottom of the Recordings
        // sidebar can restore it. Mirrors the inline-row delete path
        // in render-sidebar.js — central deleteRecording() was
        // hard-deleting and bypassing the affordance.
        if (typeof recordingsTrash !== 'undefined' && removed) {
            recordingsTrash.unshift({
                entry: removed,
                deletedAt: Date.now(),
                originalIdx: idx
            });
            if (typeof persistRecordingsTrash === 'function') persistRecordingsTrash();
        }
        render();
    }

    function renameRecording(id, name) {
        var rec = recordingsList.find(function (r) { return r.id === id; });
        if (!rec) return;
        rec.name = name;
        persistRecordings();
    }

    function deleteRecordingStep(recordingId, stepId) {
        var rec = recordingsList.find(function (r) { return r.id === recordingId; });
        if (!rec) return;
        var idx = rec.steps.findIndex(function (s) { return s.id === stepId; });
        if (idx < 0) return;
        rec.steps.splice(idx, 1);
        persistRecordings();
        render();
    }

    // ---- Replay ----
    // Walk every captured step in order, re-invoke it through /api/invoke,
    // and accumulate pass/fail. Variable substitution uses the CURRENT env,
    // not the one that was active when the recording was made — recordings
    // are deliberately portable across environments. Streaming methods are
    // not replayed (they need a different endpoint and the user usually
    // wants the final response anyway), they're skipped with a status.

    // Plugin-check state. Non-null while the "missing plugins" modal
    // is open, holds: { recordingId, missing: [{id,packageId}],
    // installing: bool, installedAll: bool, error: string | null,
    // perPackage: { packageId → 'pending'|'installing'|'done'|'failed' } }.
    // Mirrors recordingReplayState's shape so re-renders are uniform.
    var pluginCheckState = null;

    async function fetchInstalledProtocols() {
        try {
            var r = await fetch(config.prefix + '/api/plugins/protocols');
            if (!r.ok) return null;
            return await r.json();
        } catch (e) {
            return null;
        }
    }

    function distinctRecordingProtocols(rec) {
        var seen = {};
        var out = [];
        for (var i = 0; i < rec.steps.length; i++) {
            var p = (rec.steps[i].protocol || '').trim().toLowerCase();
            if (!p || seen[p]) continue;
            seen[p] = true;
            out.push(p);
        }
        return out;
    }

    async function checkMissingPlugins(rec) {
        var info = await fetchInstalledProtocols();
        if (!info) return { missing: [], catalog: {} }; // assume ok on fetch failure
        var loaded = {};
        for (var i = 0; i < (info.loaded || []).length; i++) loaded[info.loaded[i].toLowerCase()] = true;
        var catalog = info.catalog || {};
        var protocols = distinctRecordingProtocols(rec);
        var missing = [];
        for (var j = 0; j < protocols.length; j++) {
            var id = protocols[j];
            if (loaded[id]) continue;
            missing.push({ id: id, packageId: catalog[id] || null });
        }
        return { missing: missing, catalog: catalog };
    }

    async function installMissingPlugin(packageId) {
        var resp = await fetch(config.prefix + '/api/plugins/install', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ packageId: packageId })
        });
        if (!resp.ok) {
            var msg = 'HTTP ' + resp.status;
            try { var body = await resp.json(); if (body) msg = problemTitle(body, msg); } catch {}
            throw new Error(msg);
        }
        return await resp.json();
    }

    async function installAllMissing() {
        if (!pluginCheckState || pluginCheckState.installing) return;
        pluginCheckState.installing = true;
        pluginCheckState.error = null;
        render();
        var anyFailed = false;
        for (var i = 0; i < pluginCheckState.missing.length; i++) {
            var entry = pluginCheckState.missing[i];
            if (!entry.packageId) {
                pluginCheckState.perPackage[entry.id] = 'failed';
                anyFailed = true;
                continue;
            }
            pluginCheckState.perPackage[entry.id] = 'installing';
            render();
            try {
                await installMissingPlugin(entry.packageId);
                pluginCheckState.perPackage[entry.id] = 'done';
            } catch (e) {
                pluginCheckState.perPackage[entry.id] = 'failed';
                anyFailed = true;
            }
            render();
        }
        pluginCheckState.installing = false;
        pluginCheckState.installedAll = !anyFailed;
        if (anyFailed) {
            pluginCheckState.error = 'Some installs failed. Check the workbench logs.';
        }
        render();
    }

    function dismissPluginCheck() {
        pluginCheckState = null;
        render();
    }

    async function replayRecording(id) {
        var rec = recordingsList.find(function (r) { return r.id === id; });
        if (!rec || rec.steps.length === 0) return;

        // Pre-flight: scan the recording for protocols whose plugins
        // aren't loaded in this Bowire host. If any are missing, pop
        // the "install plugins?" modal and bail; the modal's install
        // button retriggers the replay flow once the install lands +
        // the host is restarted.
        var check = await checkMissingPlugins(rec);
        if (check.missing.length > 0) {
            pluginCheckState = {
                recordingId: id,
                missing: check.missing,
                installing: false,
                installedAll: false,
                error: null,
                perPackage: {}
            };
            render();
            return;
        }

        recordingReplayState = {
            recordingId: id,
            stepIndex: -1,
            status: 'running',
            results: []
        };
        render();

        for (var i = 0; i < rec.steps.length; i++) {
            recordingReplayState.stepIndex = i;
            render();

            var step = rec.steps[i];
            try {
                var result = await replaySingleStep(step);
                recordingReplayState.results.push({
                    stepId: step.id,
                    pass: result.pass,
                    status: result.status,
                    durationMs: result.durationMs,
                    response: result.response,
                    error: result.error
                });
                // v2.2 T3 — coverage entry per replayed step. The
                // step itself carries the discovered service/method
                // names captured at recording time, so it points at
                // the same sidebar row a fresh Discover invoke would.
                if (typeof safeRecordMethodRun === 'function' && step.service && step.method) {
                    safeRecordMethodRun({
                        service: step.service,
                        method:  step.method,
                        source: 'recording-replay',
                        startedAt: Date.now() - (result.durationMs || 0),
                        durationMs: result.durationMs || 0,
                        outcome: result.pass ? 'ok' : 'fail',
                        errorMessage: result.error || null
                    });
                }
            } catch (e) {
                recordingReplayState.results.push({
                    stepId: step.id,
                    pass: false,
                    status: 'NetworkError',  // i18n-exempt: replay status, written into the exported HTML report and the generated assertions
                    error: e.message
                });
                if (typeof safeRecordMethodRun === 'function' && step.service && step.method) {
                    safeRecordMethodRun({
                        service: step.service, method: step.method,
                        source: 'recording-replay', durationMs: 0,
                        outcome: 'error', errorMessage: e.message
                    });
                }
            }
            render();
        }

        recordingReplayState.status = 'done';
        render();
    }

    function replaySingleStep(step, opts) {
        // opts.capturedBag — optional per-session captured-vars bag.
        // Threaded by #132 parallel sessions so concurrent sessions
        // don't race on the global window.__bowire_captured. When
        // absent (single-session replay), falls back to the shared
        // global bag to preserve the existing cross-step capture
        // chain (token captured in step 1, used in step 2).
        var sessionCapturedBag = opts && opts.capturedBag ? opts.capturedBag : null;
        // #1062 — a step with a script waits for the script sandbox once
        // (QuickJS; the page itself may not evaluate strings), then runs.
        var stepHasScript = step.scripts && (
            (step.scripts.preScript && step.scripts.preScript.trim())
            || (step.scripts.postScript && step.scripts.postScript.trim()));
        if (stepHasScript && typeof ensureScriptSandbox === 'function'
            && !_scriptSandbox && !(opts && opts.__sandboxAwaited)) {
            return ensureScriptSandbox().then(function () {
                return replaySingleStep(step, Object.assign({}, opts || {}, { __sandboxAwaited: true }));
            });
        }
        // We only know how to replay unary calls server-side via /api/invoke.
        // Streaming and channel methods need their own dispatch and aren't
        // worth the wire complexity for a Postman-parity feature.
        if (step.methodType && step.methodType !== 'Unary') {
            return Promise.resolve({
                pass: false,
                status: 'Skipped (' + step.methodType + ')',  // i18n-exempt: replay status, written into the exported HTML report and the generated assertions
                durationMs: 0,
                error: 'Only Unary methods are replayed; streaming methods are skipped.'
            });
        }

        var messages = (step.messages && step.messages.length > 0)
            ? step.messages
            : [step.body || '{}'];

        // Apply current env-var substitution to each message + every metadata
        // value, so a recording made against ${baseUrl}/Dev replays cleanly
        // against ${baseUrl}/Prod after switching env.
        var substitutedMessages = messages.map(function (m) { return substituteVars(m); });
        var substitutedMeta = step.metadata
            ? Object.fromEntries(Object.entries(step.metadata).map(function (kv) {
                return [kv[0], substituteVars(String(kv[1]))];
            }))
            : null;

        // #126 Phase D — re-run the captured pre-request script so the
        // replay reproduces the dynamic shape (signed body, captured
        // headers, …) that the original recording produced. Without
        // this, a recording that signed its body with HMAC would
        // replay with an unsigned (or stale-signed) body and the
        // server would reject it. Errors here surface as a step
        // failure instead of silently shipping the un-modified
        // request — the original recording wouldn't have succeeded
        // either if the script had thrown.
        // #132 — prefer the per-session bag passed via opts when
        // present; otherwise fall back to the shared global bag.
        var capturedBag = sessionCapturedBag
            || ((typeof window !== 'undefined' && window.__bowire_captured)
                ? window.__bowire_captured
                : (window.__bowire_captured = {}));
        // #1111 — ctx.vars.request, from this step's pre-request to its
        // post-response script.
        var requestVars = {};
        var preRun = Promise.resolve(null);
        if (step.scripts && step.scripts.preScript && step.scripts.preScript.trim()
            && typeof runSandboxedPreScript === 'function') {
            var shape = (typeof detectScriptProtocolShape === 'function')
                ? detectScriptProtocolShape(step.protocol, step.protocol)
                : 'rest';
            var preRef = {
                body: substitutedMessages[0] || '{}',
                headers: Object.assign({}, substitutedMeta || {}),
                query: {},
                method: step.httpVerb || '',
                url: step.serverUrl || ''
            };
            var envSnapshot = (typeof getMergedVars === 'function') ? getMergedVars() : {};
            preRun = runSandboxedPreScript({
                source: step.scripts.preScript,
                protocolShape: shape,
                service: step.service,
                method: step.method,
                request: preRef,
                env: envSnapshot,
                captured: capturedBag,
                requestVars: requestVars
            }).then(function (preResult) {
                if (preResult.ok) {
                    substitutedMessages[0] = preRef.body;
                    substitutedMeta = preRef.headers;
                }
                return preResult;
            });
        }

        return preRun.then(function (preResult) {
        if (preResult && !preResult.ok) {
            return {
                pass: false,
                status: 'ScriptError',  // i18n-exempt: replay status, written into the exported HTML report and the generated assertions
                durationMs: 0,
                error: 'Pre-request script failed: ' + preResult.error
            };
        }

        // Server URL: prefer the step's recorded origin URL when present, else
        // fall back to the currently active server URL. This lets a single
        // recording span multiple URLs (e.g. orchestration scenario across
        // two services) and still replay correctly.
        var serverUrl = step.serverUrl || (serverUrls.length > 0 ? serverUrls[0] : '');

        var body = {
            service: step.service,
            method: step.method,
            messages: substitutedMessages,
            metadata: substitutedMeta,
            protocol: step.protocol || null
        };

        var url = config.prefix + '/api/invoke'
            + (serverUrl ? '?serverUrl=' + encodeURIComponent(serverUrl) : '');

        return fetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(body)
        }).then(function (resp) {
            return resp.json().then(function (json) {
                var ok = resp.ok && !json.title;
                // #126 Phase D — re-run the captured post-response
                // script so an assertion baked into the recording
                // turns into a pass/fail signal on replay. The
                // script can also write into ctx.vars.captured —
                // the bag survives across steps within a single
                // replay, matching the original recording's
                // intent (capture token in step 1, use in step 2).
                if (step.scripts && step.scripts.postScript && step.scripts.postScript.trim()
                    && typeof runSandboxedPostScript === 'function') {
                    var shape = (typeof detectScriptProtocolShape === 'function')
                        ? detectScriptProtocolShape(step.protocol, step.protocol)
                        : 'rest';
                    var parsedBody = json.response;
                    if (typeof parsedBody === 'string') {
                        try { parsedBody = JSON.parse(parsedBody); }
                        catch (_) { /* leave as text */ }
                    }
                    // #132 — same session-bag-over-global precedence as
                    // the pre-script branch so a per-session run's
                    // captured writes stay isolated.
                    var bag = sessionCapturedBag
                        || ((typeof window !== 'undefined' && window.__bowire_captured)
                            ? window.__bowire_captured
                            : (window.__bowire_captured = {}));
                    var postEnv = (typeof getMergedVars === 'function') ? getMergedVars() : {};
                    return runSandboxedPostScript({
                        source: step.scripts.postScript,
                        protocolShape: shape,
                        service: step.service,
                        method: step.method,
                        request: {
                            body: substitutedMessages[0] || '{}',
                            headers: substitutedMeta || {},
                            query: {}
                        },
                        response: {
                            body: parsedBody,
                            status: json.status || (ok ? 'OK' : 'Error'),  // i18n-exempt: replay status, written into the exported HTML report and the generated assertions
                            durationMs: json.duration_ms || 0,
                            headers: json.metadata || {}
                        },
                        env: postEnv,
                        captured: bag,
                        requestVars: requestVars
                    }).then(function (postResult) {
                        if (!postResult.ok) {
                            return {
                                pass: false,
                                status: 'ScriptAssertFailed',  // i18n-exempt: replay status, written into the exported HTML report and the generated assertions
                                durationMs: json.duration_ms || 0,
                                response: json.response,
                                error: 'Post-response script failed: ' + postResult.error
                            };
                        }
                        return replayResult(json, ok);
                    });
                }
                return replayResult(json, ok);
            });
        });
        });

        function replayResult(json, ok) {
            return {
                pass: ok,
                status: json.status || (ok ? 'OK' : 'Error'),  // i18n-exempt: replay status, written into the exported HTML report and the generated assertions
                durationMs: json.duration_ms || 0,
                response: json.response,
                error: json.title || null
            };
        }
    }

    // ---- Export: Bowire JSON ----
    function exportRecordingAsJson(id) {
        var rec = recordingsList.find(function (r) { return r.id === id; });
        if (!rec) return;
        var blob = new Blob([JSON.stringify(rec, null, 2)], { type: 'application/json' });
        downloadBlob(blob, sanitizeFilename(rec.name) + '.bwr');
    }

    // ---- Export: HAR 1.2 ----
    // HTTP Archive format — recognised by Chrome DevTools, Firefox DevTools,
    // Postman, Insomnia, Charles Proxy, Fiddler, etc. Each recorded step
    // becomes one HAR entry with synthetic request + response. We tag the
    // protocol name on the request comment so the gRPC/MCP/etc. context isn't
    // lost in translation, even though HAR itself only knows about HTTP.
    function exportRecordingAsHar(id) {
        var rec = recordingsList.find(function (r) { return r.id === id; });
        if (!rec) return;

        var entries = rec.steps.map(function (step) {
            var url = (step.serverUrl || (serverUrls[0] || 'http://recording.local'))
                + '/' + (step.service || '') + '/' + (step.method || '');
            var headers = step.metadata
                ? Object.entries(step.metadata).map(function (kv) {
                    return { name: kv[0], value: String(kv[1]) };
                })
                : [];
            var body = step.body || (step.messages && step.messages[0]) || '{}';
            var responseText = typeof step.response === 'string'
                ? step.response
                : JSON.stringify(step.response || {}, null, 2);
            var statusName = String(step.status || 'OK');
            var statusCode = parseInt(statusName, 10);
            if (isNaN(statusCode)) statusCode = (statusName === 'OK') ? 200 : 500;

            return {
                startedDateTime: new Date(step.capturedAt || Date.now()).toISOString(),
                time: step.durationMs || 0,
                request: {
                    method: 'POST',
                    url: url,
                    httpVersion: 'HTTP/1.1',
                    cookies: [],
                    headers: headers.concat([{ name: 'Content-Type', value: 'application/json' }]),
                    queryString: [],
                    headersSize: -1,
                    bodySize: body.length,
                    postData: {
                        mimeType: 'application/json',
                        text: body
                    },
                    comment: 'Bowire recorded step (protocol=' + (step.protocol || 'unknown') + ')'
                },
                response: {
                    status: statusCode,
                    statusText: statusName,
                    httpVersion: 'HTTP/1.1',
                    cookies: [],
                    headers: [{ name: 'Content-Type', value: 'application/json' }],
                    content: {
                        size: responseText.length,
                        mimeType: 'application/json',
                        text: responseText
                    },
                    redirectURL: '',
                    headersSize: -1,
                    bodySize: responseText.length
                },
                cache: {},
                timings: {
                    send: 0,
                    wait: step.durationMs || 0,
                    receive: 0
                }
            };
        });

        var har = {
            log: {
                version: '1.2',
                creator: { name: 'Bowire', version: '0.9.0' },
                pages: [],
                entries: entries,
                comment: 'Recording: ' + rec.name + ' (' + rec.steps.length + ' step' + (rec.steps.length !== 1 ? 's' : '') + ')'
            }
        };

        var blob = new Blob([JSON.stringify(har, null, 2)], { type: 'application/json' });
        downloadBlob(blob, sanitizeFilename(rec.name) + '.har');
    }

    // ---- Import: HAR 1.2 ----
    // #39 — the inverse of exportRecordingAsHar. Parses a HAR document
    // entirely client-side (no server endpoint) and turns each entry into
    // a recording step, mirroring the core BowireHarConverter mapping
    // (gRPC-Web classification, service/method derivation, status +
    // header + timing extraction). The operator sees a preview with a
    // per-entry checkbox — obvious static assets (images, fonts, CSS,
    // JS) come pre-unchecked — and can either create a fresh recording or
    // append the picked entries to the recording they're viewing.

    // MIME types + path extensions that are almost never the thing you
    // want to replay. Pre-unchecked in the preview (still importable if
    // the operator ticks them back on).
    var _HAR_STATIC_MIME = /^(image\/|font\/|text\/css|text\/javascript|application\/(javascript|x-javascript|font-|vnd\.ms-fontobject)|application\/wasm)/i;
    var _HAR_STATIC_EXT = /\.(css|js|mjs|map|png|jpe?g|gif|svg|webp|avif|ico|bmp|woff2?|ttf|otf|eot|wasm)(\?|$)/i;

    function _harIsStaticAsset(mimeType, path) {
        if (mimeType && _HAR_STATIC_MIME.test(mimeType)) return true;
        if (path && _HAR_STATIC_EXT.test(path)) return true;
        return false;
    }

    // Split a URL into {path, host}. Mirrors BowireHarConverter.SplitUrl:
    // absolute web-scheme URLs yield path + "scheme://authority"; a
    // relative URL keeps its path and reports a null host so the
    // recording stays portable.
    function _harSplitUrl(url) {
        try {
            var u = new URL(url);
            if (u.protocol === 'http:' || u.protocol === 'https:'
                || u.protocol === 'ws:' || u.protocol === 'wss:') {
                var path = (u.pathname || '/') + (u.search || '');
                return { path: path || '/', host: u.protocol + '//' + u.host };
            }
        } catch (_) { /* relative or malformed — fall through */ }
        return { path: url && url.charAt(0) === '/' ? url : '/' + (url || ''), host: null };
    }

    function _harHeaderValue(headers, name) {
        if (!Array.isArray(headers)) return null;
        for (var i = 0; i < headers.length; i++) {
            var h = headers[i];
            if (h && typeof h.name === 'string'
                && h.name.toLowerCase() === name.toLowerCase()
                && h.value != null) {
                return String(h.value);
            }
        }
        return null;
    }

    function _harLooksLikeId(seg) {
        return /^\d+$/.test(seg)
            || /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(seg);
    }

    // REST (service, method) derivation — matches
    // BowireHarConverter.DeriveServiceAndMethod.
    function _harDeriveRest(path, verb) {
        var pathOnly = (path.split('?')[0] || '').replace(/^\/+|\/+$/g, '');
        var V = (verb || 'GET').toUpperCase();
        if (!pathOnly) return { service: 'http', method: V };
        var segs = pathOnly.split('/').filter(Boolean);
        if (segs.length === 0) return { service: 'http', method: V };
        var last = segs[segs.length - 1];
        if (_harLooksLikeId(last)) {
            var prev = segs.length >= 2 ? segs[segs.length - 2] : 'http';
            var parent = segs.length >= 3 ? segs[segs.length - 3] : 'http';
            return { service: parent, method: V + '_' + prev };
        }
        var service = segs.length >= 2 ? segs[segs.length - 2] : 'http';
        return { service: service, method: V + '_' + last };
    }

    // gRPC-Web (service, method) — the wire path is /package.Service/Method.
    function _harDeriveGrpc(path) {
        var pathOnly = (path.split('?')[0] || '').replace(/^\/+|\/+$/g, '');
        var segs = pathOnly.split('/').filter(Boolean);
        if (segs.length >= 2) return { service: segs[segs.length - 2], method: segs[segs.length - 1] };
        return { service: 'grpc', method: segs.length === 1 ? segs[0] : 'Unknown' };
    }

    function _harMapStatus(response) {
        var code = (response && typeof response.status === 'number') ? response.status : 0;
        if (code >= 200 && code < 300) return 'OK';
        return String(code);
    }

    // Turn one HAR entry into a candidate {step, label, meta}. Returns
    // null for entries too thin to replay (no method / url).
    function _harEntryToCandidate(entry) {
        if (!entry || !entry.request) return null;
        var req = entry.request;
        var res = entry.response || null;
        var method = req.method;
        var url = req.url;
        if (!method || !url) return null;

        var split = _harSplitUrl(url);
        var reqCt = _harHeaderValue(req.headers, 'content-type');
        var resCt = res ? _harHeaderValue(res.headers, 'content-type') : null;
        var isGrpcWeb =
            (reqCt && reqCt.toLowerCase().indexOf('application/grpc-web') >= 0)
            || (resCt && resCt.toLowerCase().indexOf('application/grpc-web') >= 0);

        var derived = isGrpcWeb ? _harDeriveGrpc(split.path) : _harDeriveRest(split.path, method);

        var headers = null;
        if (Array.isArray(req.headers) && req.headers.length) {
            headers = {};
            for (var i = 0; i < req.headers.length; i++) {
                var h = req.headers[i];
                if (h && typeof h.name === 'string' && h.value != null) headers[h.name] = String(h.value);
            }
            if (Object.keys(headers).length === 0) headers = null;
        }

        var body = (req.postData && typeof req.postData.text === 'string') ? req.postData.text : null;
        var responseText = (res && res.content && typeof res.content.text === 'string') ? res.content.text : null;
        var durationMs = (typeof entry.time === 'number' && entry.time >= 0) ? Math.round(entry.time) : 0;
        var mime = (res && res.content && res.content.mimeType) || (req.postData && req.postData.mimeType) || reqCt || '';

        var step = {
            id: nextStepId(),
            capturedAt: entry.startedDateTime ? Date.parse(entry.startedDateTime) || Date.now() : Date.now(),
            protocol: isGrpcWeb ? 'grpc' : 'rest',
            service: derived.service,
            method: derived.method,
            methodType: 'Unary',
            serverUrl: split.host,
            httpVerb: method,
            httpPath: split.path,
            status: _harMapStatus(res),
            durationMs: durationMs,
            body: body,
            response: responseText,
            metadata: headers,
            messages: body ? [body] : []
        };

        return {
            step: step,
            verb: method,
            path: split.path,
            protocol: step.protocol,
            mime: mime,
            isStatic: _harIsStaticAsset(mime, split.path)
        };
    }

    function _harParse(harText) {
        var doc;
        try { doc = JSON.parse(harText); }
        catch (e) { throw new Error('Input is not valid JSON.'); }
        var log = doc && doc.log;
        if (!log) throw new Error('HAR document is missing the top-level "log" object.');
        if (!Array.isArray(log.entries)) throw new Error('HAR document has no "log.entries" array.');

        var name = (log.creator && log.creator.name) || 'Imported HAR';
        var candidates = [];
        for (var i = 0; i < log.entries.length; i++) {
            var c = _harEntryToCandidate(log.entries[i]);
            if (c) candidates.push(c);
        }
        return { name: name, candidates: candidates };
    }

    // Entry point wired to the "Import HAR" button. targetRec (optional)
    // enables the "append to this recording" merge mode; when omitted the
    // import always creates a fresh recording.
    function importHarFromFile(targetRec) {
        var input = document.createElement('input');
        input.type = 'file';
        input.accept = '.har,.json,application/json';
        input.onchange = async function () {
            if (!input.files || !input.files[0]) return;
            var file = input.files[0];
            var text;
            try { text = await file.text(); }
            catch (e) { toast(t('rec.readFileFailed', { error: e.message }), 'error'); return; }

            var parsed;
            try { parsed = _harParse(text); }
            catch (e) { toast(t('rec.harImportFailed', { error: e.message }), 'error'); return; }

            if (parsed.candidates.length === 0) {
                toast(t('rec.harNoEntries'), 'info');
                return;
            }
            var baseName = (file.name || parsed.name || 'Imported HAR').replace(/\.har$|\.json$/i, '');
            _openHarImportPreview(parsed.name, baseName, parsed.candidates, targetRec || null);
        };
        input.click();
    }

    // Preview modal: per-entry checkboxes (static assets pre-unchecked),
    // select-all / none, an optional new-vs-append mode toggle, and an
    // Import action whose label carries the live selected count.
    function _openHarImportPreview(harName, baseName, candidates, targetRec) {
        var existing = document.querySelector('.bowire-confirm-overlay');
        if (existing) existing.remove();

        var checked = candidates.map(function (c) { return !c.isStatic; });
        var mode = 'new'; // 'new' | 'append'

        var list = el('div', { className: 'bowire-har-import-list' });
        var importBtn;

        function selectedCount() {
            return checked.reduce(function (n, v) { return n + (v ? 1 : 0); }, 0);
        }
        function refreshImportLabel() {
            if (importBtn) {
    importBtn.textContent = t('rec.importCount', { count: selectedCount() });
}
        }

        candidates.forEach(function (c, idx) {
            var cb = el('input', {
                type: 'checkbox',
                className: 'bowire-har-import-check',
                checked: checked[idx],
                onChange: function (e) { checked[idx] = e.target.checked; refreshImportLabel(); }
            });
            var row = el('label', { className: 'bowire-har-import-row' + (c.isStatic ? ' bowire-har-import-row-static' : '') },
                cb,
                el('span', { className: 'bowire-har-import-verb', textContent: c.verb }),
                el('span', { className: 'bowire-har-import-proto', textContent: c.protocol }),
                el('span', { className: 'bowire-har-import-path', textContent: c.path, title: c.path }),
                c.mime ? el('span', { className: 'bowire-har-import-mime', textContent: c.mime.split(';')[0] }) : null
            );
            list.appendChild(row);
        });

        function setAll(val) {
            for (var i = 0; i < checked.length; i++) checked[i] = val;
            // Re-sync the DOM checkboxes without a full re-render.
            var boxes = list.querySelectorAll('.bowire-har-import-check');
            for (var j = 0; j < boxes.length; j++) boxes[j].checked = val;
            refreshImportLabel();
        }

        var quickBar = el('div', { className: 'bowire-har-import-quickbar' },
            el('span', { className: 'bowire-har-import-summary',
                textContent: candidates.length + (candidates.length === 1 ? ' entry' : ' entries') }),
            el('span', { className: 'bowire-har-import-spacer' }),
            el('button', { type: 'button', className: 'bowire-har-import-link', textContent: t('rec.selectAll'),
                onClick: function () { setAll(true); } }),
            el('button', { type: 'button', className: 'bowire-har-import-link', textContent: t('rec.selectNone'),
                onClick: function () { setAll(false); } })
        );

        // Merge mode — only offered when we were opened from a recording.
        var modeRow = null;
        if (targetRec) {
            function modeOption(value, label) {
                var radio = el('input', {
                    type: 'radio', name: 'bowire-har-import-mode', value: value, checked: mode === value,
                    onChange: function () { mode = value; }
                });
                return el('label', { className: 'bowire-har-import-mode-opt' }, radio, el('span', { textContent: label }));
            }
            modeRow = el('div', { className: 'bowire-har-import-mode' },
                modeOption('new', t('rec.modeNew')),
                modeOption('append', t('rec.modeAppend', {
    name: targetRec.name || t('rec.fallbackName')
}))
            );
        }

        function settle(doImport) {
            overlay.remove();
            if (!doImport) return;
            var steps = [];
            for (var i = 0; i < candidates.length; i++) {
                if (checked[i]) steps.push(candidates[i].step);
            }
            if (steps.length === 0) { toast(t('rec.nothingSelected'), 'info'); return; }

            if (targetRec && mode === 'append') {
                if (!Array.isArray(targetRec.steps)) targetRec.steps = [];
                targetRec.steps = targetRec.steps.concat(steps);
                persistRecordings();
                if (typeof addConsoleEntry === 'function') {
                    addConsoleEntry({
                        type: 'response', method: targetRec.name,
                        statusKey: steps.length === 1
                            ? 'console.status.harAppended.one' : 'console.status.harAppended.many',
                        statusParams: { count: steps.length }
                    });
                }
                // #688 - one message, two shapes.
toast(t(steps.length === 1 ? 'rec.appendedOne' : 'rec.appendedMany', {
    count: steps.length, name: targetRec.name || t('rec.fallbackName')
}), 'success');
                render();
                return;
            }

            var rec = {
                id: nextRecordingId(),
                name: baseName || harName || 'Imported HAR',
                // #688 - one message, two shapes.
description: t(steps.length === 1 ? 'rec.harImportedOne' : 'rec.harImportedMany',
    { count: steps.length }),
                createdAt: Date.now(),
                recordingFormatVersion: 2,
                schemaSnapshot: { annotations: [] },
                steps: steps
            };
            recordingsList.push(rec);
            persistRecordings();
            if (typeof recordingManagerSelectedId !== 'undefined') recordingManagerSelectedId = rec.id;
            if (typeof addConsoleEntry === 'function') {
                addConsoleEntry({
                    type: 'response', method: rec.name,
                    statusKey: steps.length === 1
                        ? 'console.status.harImported.one' : 'console.status.harImported.many',
                    statusParams: { count: steps.length }
                });
            }
            // #688 - one message, two shapes.
toast(t(steps.length === 1 ? 'rec.importedOne' : 'rec.importedMany',
    { name: rec.name, count: steps.length }), 'success', {
                undo: function () {
                    var i = recordingsList.findIndex(function (r) { return r.id === rec.id; });
                    if (i >= 0) { recordingsList.splice(i, 1); persistRecordings(); render(); }
                }
            });
            render();
        }

        importBtn = el('button', {
            className: 'bowire-confirm-btn',
            onClick: function () { settle(true); }
        });
        refreshImportLabel();
        var cancelBtn = el('button', {
            className: 'bowire-confirm-btn cancel', textContent: t('common.cancel'),
            onClick: function () { settle(false); }
        });

        var dialog = el('div', {
            className: 'bowire-confirm-dialog bowire-har-import-dialog',
            role: 'dialog', 'aria-modal': 'true', 'aria-labelledby': 'bowire-har-import-title'
        },
            el('div', { id: 'bowire-har-import-title', className: 'bowire-confirm-title', textContent: t('rec.importHar') }),
            el('div', { className: 'bowire-confirm-message',
                textContent: t('rec.harPickHint') }),
            quickBar,
            list,
            modeRow,
            el('div', { className: 'bowire-confirm-actions' }, cancelBtn, importBtn)
        );

        var overlay = el('div', {
            className: 'bowire-confirm-overlay',
            onClick: function (e) { if (e.target === overlay) settle(false); }
        }, dialog);
        overlay.addEventListener('keydown', function (e) { if (e.key === 'Escape') settle(false); });
        document.body.appendChild(overlay);
        importBtn.focus();
    }

    // ---- Export: CI HTML Report ----
    // Self-contained HTML file with embedded styles. Designed to be
    // dropped straight into a CI artifact bucket — open in any browser
    // to inspect the recording: pass/fail summary at the top, per-step
    // detail with collapsed request/response below. If a replay has
    // been run for this recording the report uses those results;
    // otherwise it falls back to the captured statuses from the
    // original capture pass.
    function exportRecordingAsHtml(id) {
        var rec = recordingsList.find(function (r) { return r.id === id; });
        if (!rec) return;

        // Replay results win over captured results when present, because
        // they reflect the freshest pass against the current environment.
        var hasReplay = recordingReplayState
            && recordingReplayState.recordingId === id
            && recordingReplayState.results
            && recordingReplayState.results.length > 0;

        function statusForStep(step) {
            if (hasReplay) {
                var r = recordingReplayState.results.find(function (x) { return x.stepId === step.id; });
                if (r) {
                    return {
                        pass: !!r.pass,
                        statusText: r.status || (r.pass ? 'PASS' : 'FAIL'),
                        durationMs: r.durationMs || 0,
                        response: r.response,
                        error: r.error || null
                    };
                }
            }
            // No replay — derive pass from captured status name. Same
            // mapping isHistoryEntryOk uses elsewhere so the report
            // agrees with the in-app history view.
            var s = String(step.status || '');
            var pass = s === 'OK' || s === 'Connected' || s === 'Completed';
            var num = parseInt(s, 10);
            if (!isNaN(num)) pass = num < 400;
            return {
                pass: pass,
                statusText: s || 'unknown',
                durationMs: step.durationMs || 0,
                response: step.response,
                error: null
            };
        }

        var rows = rec.steps.map(function (step, i) { return { step: step, idx: i, st: statusForStep(step) }; });
        var passCount = rows.filter(function (r) { return r.st.pass; }).length;
        var failCount = rows.length - passCount;
        var totalDuration = rows.reduce(function (acc, r) { return acc + (r.st.durationMs || 0); }, 0);

        function esc(s) {
            return String(s == null ? '' : s)
                .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
                .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
        }
        function fmtJson(v) {
            if (v == null) return '';
            if (typeof v === 'string') {
                try { return JSON.stringify(JSON.parse(v), null, 2); }
                catch { return v; }
            }
            try { return JSON.stringify(v, null, 2); }
            catch { return String(v); }
        }

        var generated = new Date();
        var rowsHtml = rows.map(function (r) {
            var bodyJson = fmtJson(r.step.body || (r.step.messages && r.step.messages[0]) || '');
            var respJson = fmtJson(r.st.response);
            var metaHtml = '';
            if (r.step.metadata && Object.keys(r.step.metadata).length > 0) {
                metaHtml = '<div class="meta"><strong>Headers</strong><pre>'
                    + esc(JSON.stringify(r.step.metadata, null, 2)) + '</pre></div>';
            }
            return ''
                + '<details class="step ' + (r.st.pass ? 'pass' : 'fail') + '">'
                + '<summary>'
                +   '<span class="idx">' + (r.idx + 1) + '</span>'
                +   '<span class="badge ' + (r.st.pass ? 'b-pass' : 'b-fail') + '">'
                +     (r.st.pass ? 'PASS' : 'FAIL') + '</span>'
                +   '<span class="proto">' + esc(r.step.protocol || 'grpc') + '</span>'
                +   '<span class="method">' + esc(r.step.service || '') + ' / ' + esc(r.step.method || '') + '</span>'
                +   '<span class="status">' + esc(r.st.statusText) + '</span>'
                +   '<span class="dur">' + (r.st.durationMs || 0) + ' ms</span>'
                + '</summary>'
                + '<div class="body">'
                +   (r.st.error ? '<div class="err"><strong>Error</strong><pre>' + esc(r.st.error) + '</pre></div>' : '')
                +   metaHtml
                +   '<div class="req"><strong>Request</strong><pre>' + esc(bodyJson) + '</pre></div>'
                +   '<div class="resp"><strong>Response</strong><pre>' + esc(respJson) + '</pre></div>'
                + '</div>'
                + '</details>';
        }).join('\n');

        var html = ''
            + '<!DOCTYPE html>\n<html lang="en"><head>'
            + '<meta charset="utf-8">'
            + '<title>' + esc(rec.name) + ' \u2014 Bowire Recording Report</title>'
            + '<style>'
            + 'body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", system-ui, sans-serif; '
            +   'background: #0e0e16; color: #e6e6f0; margin: 0; padding: 24px; line-height: 1.5; }'
            + 'h1 { font-size: 22px; margin: 0 0 4px; }'
            + 'h1 .name { color: #a78bfa; }'
            + '.subtitle { color: #8888a0; font-size: 13px; margin-bottom: 24px; }'
            + '.summary { display: flex; gap: 12px; margin-bottom: 24px; flex-wrap: wrap; }'
            + '.card { background: #1a1a25; border: 1px solid #2a2a3a; border-radius: 6px; padding: 12px 16px; min-width: 110px; }'
            + '.card .label { font-size: 11px; text-transform: uppercase; color: #8888a0; letter-spacing: 0.06em; }'
            + '.card .value { font-size: 22px; font-weight: 600; margin-top: 4px; }'
            + '.card.ok .value { color: #34d399; }'
            + '.card.bad .value { color: #f87171; }'
            + '.card.neutral .value { color: #fb923c; }'
            + '.step { background: #1a1a25; border: 1px solid #2a2a3a; border-left-width: 3px; '
            +   'border-radius: 4px; margin-bottom: 8px; }'
            + '.step.pass { border-left-color: #34d399; }'
            + '.step.fail { border-left-color: #f87171; }'
            + '.step summary { padding: 10px 14px; cursor: pointer; display: flex; align-items: center; gap: 12px; '
            +   'font-size: 13px; user-select: none; }'
            + '.step summary::-webkit-details-marker { display: none; }'
            + '.step .idx { color: #8888a0; min-width: 28px; }'
            + '.step .badge { padding: 2px 8px; border-radius: 3px; font-size: 10px; font-weight: 700; '
            +   'letter-spacing: 0.06em; }'
            + '.step .b-pass { background: #064e3b; color: #34d399; }'
            + '.step .b-fail { background: #7f1d1d; color: #f87171; }'
            + '.step .proto { background: #312e81; color: #c7d2fe; padding: 2px 8px; border-radius: 3px; '
            +   'font-size: 10px; text-transform: uppercase; }'
            + '.step .method { flex: 1; font-family: ui-monospace, "SF Mono", Consolas, monospace; }'
            + '.step .status { color: #c7c7d8; font-family: ui-monospace, monospace; font-size: 11px; }'
            + '.step .dur { color: #8888a0; font-family: ui-monospace, monospace; font-size: 11px; }'
            + '.step .body { padding: 0 14px 14px; border-top: 1px solid #2a2a3a; }'
            + '.step .body pre { background: #0e0e16; border: 1px solid #2a2a3a; border-radius: 4px; '
            +   'padding: 10px; overflow-x: auto; font-size: 12px; line-height: 1.45; }'
            + '.step .body strong { display: block; font-size: 11px; color: #8888a0; margin: 12px 0 4px; '
            +   'text-transform: uppercase; letter-spacing: 0.06em; }'
            + '.step .err pre { color: #f87171; border-color: #7f1d1d; }'
            + 'footer { color: #6a6a82; font-size: 11px; margin-top: 32px; text-align: center; }'
            + '</style></head><body>'
            + '<h1>Recording report \u2014 <span class="name">' + esc(rec.name) + '</span></h1>'
            + '<div class="subtitle">Generated ' + esc(generated.toISOString())
            +   ' \u00b7 ' + (hasReplay ? 'Replay results' : 'Captured statuses')  // i18n-exempt: part of the generated HTML report, an English CI artefact
            +   ' \u00b7 ' + rec.steps.length + ' step' + (rec.steps.length !== 1 ? 's' : '') + '</div>'
            + '<div class="summary">'
            +   '<div class="card ' + (failCount === 0 ? 'ok' : 'bad') + '">'
            +     '<div class="label">Result</div>'
            +     '<div class="value">' + (failCount === 0 ? 'PASS' : 'FAIL') + '</div>'
            +   '</div>'
            +   '<div class="card ok"><div class="label">Passed</div><div class="value">' + passCount + '</div></div>'
            +   '<div class="card ' + (failCount === 0 ? 'neutral' : 'bad') + '">'
            +     '<div class="label">Failed</div><div class="value">' + failCount + '</div></div>'
            +   '<div class="card neutral"><div class="label">Total time</div><div class="value">' + totalDuration + ' ms</div></div>'
            + '</div>'
            + rowsHtml
            + '<footer>Generated by Bowire \u2014 https://github.com/Kuestenlogik/Bowire</footer>'
            + '</body></html>';

        var blob = new Blob([html], { type: 'text/html' });
        downloadBlob(blob, sanitizeFilename(rec.name) + '.report.html');
    }

    // ---- Convert recording → tests ----
    // For each step, write two assertions onto the (service, method) pair:
    //   1) status equals the captured status name
    //   2) response equals the captured response (deep eq)
    // Existing assertions on those methods are LEFT IN PLACE — we append, so
    // a user who's already written manual tests doesn't lose them. Returns
    // the number of new assertions added so the caller can show a toast.
    function convertRecordingToTests(id) {
        var rec = recordingsList.find(function (r) { return r.id === id; });
        if (!rec) return 0;

        var added = 0;
        for (var i = 0; i < rec.steps.length; i++) {
            var step = rec.steps[i];
            var existing = getTestsFor(step.service, step.method);

            existing.push({
                id: nextTestId(),
                path: 'status',
                op: 'eq',
                expected: String(step.status || 'OK')
            });
            added++;

            if (step.response !== undefined && step.response !== null) {
                existing.push({
                    id: nextTestId(),
                    path: 'response',
                    op: 'eq',
                    expected: typeof step.response === 'string'
                        ? step.response
                        : JSON.stringify(step.response)
                });
                added++;
            }

            setTestsFor(step.service, step.method, existing);
        }
        return added;
    }

    // ---- Small helpers ----
    function sanitizeFilename(name) {
        return String(name || 'recording').replace(/[^a-zA-Z0-9._-]/g, '_').slice(0, 80);
    }

    function downloadBlob(blob, filename) {
        var a = document.createElement('a');
        a.href = URL.createObjectURL(blob);
        a.download = filename;
        a.click();
        URL.revokeObjectURL(a.href);
    }

    // ---- #94 — Use Recording as Mock ----
    // POST /api/mocks with the recording id. Backend looks the recording
    // up via IRecordingJsonProvider, boots a MockServer on a free local
    // port, returns { mockId, url, port }. Toast surfaces the URL + a
    // copy button so the user can paste it into another tool with one
    // click. (Consolidated with the legacy /api/mock/from-recording
    // surface under #223.)
    function useRecordingAsMock(rec) {
        if (!rec || !rec.id) return;
        fetch(config.prefix + '/api/mocks', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ recordingId: rec.id, label: rec.name }),
        }).then(function (resp) {
            return resp.json().then(function (body) {
                return { ok: resp.ok, status: resp.status, body: body };
            });
        }).then(function (resp) {
            if (!resp.ok) {
                toast(t('rec.useAsMockFailed', {
    error: problemTitle(resp.body, 'HTTP ' + resp.status)
}), 'error');
                return;
            }
            var url = resp.body && resp.body.url ? resp.body.url : null;
            if (!url) {
                toast(t('rec.mockNoUrl'), 'error');
                return;
            }
            if (navigator.clipboard) {
                navigator.clipboard.writeText(url).then(function () {
                    toast(t('rec.mockUrlCopied', { url: url }), 'success');
                }).catch(function () {
                    toast(t('rec.mockRunningNoCopy', { url: url }), 'success');
                });
            } else {
                toast(t('rec.mockRunning', { url: url }), 'success');
            }
            addConsoleEntry({
                type: 'response',
                method: rec.name,
                statusKey: 'console.status.mockRunning',
                statusParams: { port: resp.body.port },
                body: url,
            });
            // #303 — advance the build-a-mock tour. Mirrors the same
            // fire-site in mocks.js#startMockFromRecording so either
            // start path drives the tour forward.
            if (typeof window !== 'undefined'
                && typeof window.bowireFireTourEvent === 'function') {
                window.bowireFireTourEvent('mock-started', {
                    mockId: resp.body.mockId,
                    port: resp.body.port,
                    url: url
                });
            }
        }).catch(function (err) {
            toast(t('rec.useAsMockFailed', {
    error: err && err.message ? err.message : err
}), 'error');
        });
    }

    // renderRecordingManager modal retired in #133 Phase 3.
    // The rail mode owns the same workflow; entry paths jump
    // directly to railMode = 'recordings'.

    function renderPluginCheckModal() {
        if (!pluginCheckState) return;

        var allDone = pluginCheckState.installedAll;
        var modal = el('div', { className: 'bowire-env-modal bowire-plugin-check-modal' });

        // Header
        modal.appendChild(el('div', { className: 'bowire-env-modal-header' },
            el('h2', { className: 'bowire-env-modal-title',
                textContent: allDone ? t('rec.pluginsInstalled') : t('rec.pluginsNeeded') })));

        var body = el('div', { className: 'bowire-env-modal-body bowire-plugin-check-body' });

        if (allDone) {
            // Post-install success: tell the user the next step.
            body.appendChild(el('p', { className: 'bowire-plugin-check-intro',
                textContent: t('rec.pluginsRestart') }));
        } else {
            body.appendChild(el('p', { className: 'bowire-plugin-check-intro',
                textContent: t('rec.pluginsMissing') }));
        }

        var listEl = el('ul', { className: 'bowire-plugin-check-list' });
        pluginCheckState.missing.forEach(function (entry) {
            var status = pluginCheckState.perPackage[entry.id] || (entry.packageId ? 'pending' : 'unknown');
            var statusBadge;
            if (status === 'installing') {
                statusBadge = el('span', { className: 'bowire-plugin-check-status installing', textContent: t('rec.pluginInstalling') });
            } else if (status === 'done') {
                statusBadge = el('span', { className: 'bowire-plugin-check-status done', textContent: t('rec.pluginDone') });
            } else if (status === 'failed') {
                statusBadge = el('span', { className: 'bowire-plugin-check-status failed', textContent: t('rec.pluginFailed') });
            } else if (status === 'unknown') {
                statusBadge = el('span', { className: 'bowire-plugin-check-status unknown',
                    textContent: t('rec.pluginThirdParty') });
            } else {
                statusBadge = el('span', { className: 'bowire-plugin-check-status pending', textContent: 'pending' });
            }

            var row = el('li', { className: 'bowire-plugin-check-row' },
                el('div', { className: 'bowire-plugin-check-row-text' },
                    el('strong', { textContent: entry.id }),
                    el('span', { className: 'bowire-plugin-check-pkg',
                        textContent: entry.packageId || '(no canonical package — bring your own NuGet)' })),
                statusBadge
            );
            listEl.appendChild(row);
        });
        body.appendChild(listEl);

        if (pluginCheckState.error) {
            body.appendChild(el('p', { className: 'bowire-plugin-check-error', textContent: pluginCheckState.error }));
        }

        // Footer buttons
        var footer = el('div', { className: 'bowire-plugin-check-footer' });
        if (allDone) {
            footer.appendChild(el('button', {
                className: 'bowire-env-modal-btn bowire-env-modal-btn-primary',
                textContent: t('common.close'),
                onClick: dismissPluginCheck
            }));
        } else {
            var installable = pluginCheckState.missing.some(function (m) { return m.packageId; });
            var installBtn = el('button', {
                className: 'bowire-env-modal-btn bowire-env-modal-btn-primary',
                textContent: pluginCheckState.installing ? t('rec.installing') : t('rec.installPlugins'),
                disabled: !installable || pluginCheckState.installing,
                onClick: installAllMissing
            });
            footer.appendChild(installBtn);
            footer.appendChild(el('button', {
                className: 'bowire-env-modal-btn',
                textContent: t('common.cancel'),
                disabled: pluginCheckState.installing,
                onClick: dismissPluginCheck
            }));
        }
        modal.appendChild(body);
        modal.appendChild(footer);

        var overlay = el('div', {
            className: 'bowire-env-modal-overlay bowire-plugin-check-overlay',
            role: 'dialog',
            'aria-modal': 'true',
            'aria-label': t('rec.pluginCheck'),
            onClick: function (e) {
                if (e.target === overlay && !pluginCheckState.installing) dismissPluginCheck();
            }
        }, modal);

        document.body.appendChild(overlay);
    }

    function renderRecordingDetail(rec) {
        var pane = el('div', { className: 'bowire-recording-detail' });

        // Header — adopts the shared .bowire-pane-header pattern
        // (icon + heading on the left, tool cluster on the right).
        // Rename uses the same bowirePrompt as workspace + collection
        // rename, not a bare always-on text input. Delete is a
        // header-tool here (state-mutating + rare) instead of yet
        // another button in the action toolbar.
        var header = el('div', { className: 'bowire-pane-header bowire-recording-detail-header' });
        header.appendChild(el('div', { className: 'bowire-pane-header-main' },
            el('span', {
                className: 'bowire-recording-detail-icon',
                innerHTML: svgIcon('recording')
            }),
            el('h2', { className: 'bowire-pane-title', textContent: rec.name || 'Recording' })
        ));
        header.appendChild(el('div', { className: 'bowire-pane-actions' },
            el('button', {
                type: 'button',
                className: 'bowire-pane-header-tool',
                title: t('rec.rename'),
                'aria-label': t('rec.rename'),
                innerHTML: svgIcon('pencil'),
                onClick: function () {
                    var current = rec.name || '';
                    bowirePrompt(t('rec.rename'), {
                        title: t('sidebar.renameShort'),
                        defaultValue: current,
                        confirmText: t('sidebar.renameShort'),
                        validator: function (val) {
                            var trimmed = String(val || '').trim();
                            if (!trimmed) return t('common.nameRequired');
                            return null;
                        }
                    }).then(function (next) {
                        if (!next) return;
                        var trimmed = String(next).trim();
                        if (!trimmed || trimmed === current) return;
                        renameRecording(rec.id, trimmed);
                        render();
                    });
                }
            }),
            el('button', {
                type: 'button',
                className: 'bowire-pane-header-tool bowire-pane-header-tool-danger',
                title: t('sidebar.recordings.delete'),
                'aria-label': t('sidebar.recordings.delete'),
                innerHTML: svgIcon('trash'),
                onClick: function () {
                    bowireConfirm(t('rec.deleteConfirm', { name: rec.name }), function () {
                        var snapshot = JSON.parse(JSON.stringify(rec));
                        var originalIdx = recordingsList.findIndex(function (r) { return r.id === rec.id; });
                        deleteRecording(rec.id);
                        // #194 — wire through the action log so
                        // Ctrl/Cmd+Z + the Activity drawer surface the
                        // inverse after the toast Undo button expires.
                        toast(t('rec.deleted', { name: snapshot.name || t('rec.unnamed') }), 'info', {
                            undo: function () {
                                if (!recordingsList.find(function (r) { return r.id === snapshot.id; })) {
                                    var idx = Math.min(originalIdx < 0 ? recordingsList.length : originalIdx,
                                        recordingsList.length);
                                    recordingsList.splice(idx, 0, snapshot);
                                    persistRecordings();
                                }
                                if (Array.isArray(recordingsTrash)) {
                                    for (var i = 0; i < recordingsTrash.length; i++) {
                                        if (recordingsTrash[i] && recordingsTrash[i].entry
                                            && recordingsTrash[i].entry.id === snapshot.id) {
                                            recordingsTrash.splice(i, 1);
                                            if (typeof persistRecordingsTrash === 'function') persistRecordingsTrash();
                                            break;
                                        }
                                    }
                                }
                                render();
                            },
                            logAction: {
                                kind: 'recording-delete',
                                rail: 'recordings',
                                titleKey: 'actionLog.recordingDeleted',
                                titleParams: { name: snapshot.name || t('env.unnamed') },
                                undoSpec: { entry: snapshot, originalIdx: originalIdx },
                                redo: function () { deleteRecording(snapshot.id); render(); }
                            }
                        });
                    }, { title: t('sidebar.recordings.delete'), danger: true, confirmText: t('common.delete') });
                }
            })
        ));
        pane.appendChild(header);

        // Action toolbar — three groups separated by thin dividers:
        //   Run     : Replay, Parallel sessions
        //   Build   : Use as mock, Run as mock, Benchmark, Convert→Tests, Convert→Flow
        //   Export  : HAR, HTML report, JSON
        // Delete moved into the header tool cluster above (danger
        // actions live next to rename, not in the run-actions strip).
        var toolbar = el('div', { className: 'bowire-recording-toolbar' });
        var runGroup = el('div', { className: 'bowire-recording-toolbar-group' });
        var buildGroup = el('div', { className: 'bowire-recording-toolbar-group' });
        var exportGroup = el('div', { className: 'bowire-recording-toolbar-group' });
        var isReplaying = recordingReplayState && recordingReplayState.recordingId === rec.id && recordingReplayState.status === 'running';

        // Toolbar gates on "does this recording carry any steps". Three
        // shapes are accepted (matches the sidebar list's stepN logic):
        //   1) Hydrated steps[] with entries — the inline shape returned
        //      by the default GET /api/recordings.
        //   2) stepsManifest[] entries — the manifest-only shape returned
        //      under #144 Phase 1.8's lazy-load mode.
        //   3) Numeric stepCount — emitted by the chunked store so the
        //      sidebar can render a "3 steps" badge before hydration
        //      runs. We treat it the same as the other two — the
        //      backend IRecordingJsonProvider re-assembles the full
        //      body on the actual "use as mock" call.
        var _hasSteps = (Array.isArray(rec.steps) && rec.steps.length > 0)
            || (Array.isArray(rec.stepsManifest) && rec.stepsManifest.length > 0)
            || (typeof rec.stepCount === 'number' && rec.stepCount > 0);

        // ---- Run group ----
        runGroup.appendChild(el('button', {
            className: 'bowire-recording-action-btn bowire-recording-action-primary',
            disabled: isReplaying || !_hasSteps,
            title: t('rec.replayTitle'),
            onClick: function () { replayRecording(rec.id); }
        },
            el('span', { innerHTML: svgIcon('replay') }),
            el('span', { textContent: isReplaying ? t('rec.replaying') : t('rec.replay') })
        ));
        // #132 minimal — fire N parallel sessions of this recording.
        runGroup.appendChild(el('button', {
            className: 'bowire-recording-action-btn',
            disabled: !_hasSteps,
            title: t('rec.parallelTitle'),
            onClick: function () { _promptAndRunParallel('recording', rec.id, rec.name); }
        },
            el('span', { innerHTML: svgIcon('repeat') }),
            el('span', { textContent: t('rec.parallelSessions') })
        ));
        toolbar.appendChild(runGroup);

        // ---- Build group ----
        // #94 — one-click "Use as mock". Boots a local MockServer
        // against this recording and copies the resulting URL to the
        // clipboard.
        buildGroup.appendChild(el('button', {
            className: 'bowire-recording-action-btn',
            disabled: !_hasSteps,
            title: t('rec.useAsMockTitle'),
            onClick: function () { useRecordingAsMock(rec); }
        },
            el('span', { innerHTML: svgIcon('server') }),
            el('span', { textContent: t('rec.useAsMock') })
        ));
        // #56 Phase 2 — start a mock from this recording. POST hits
        // /api/mocks; on success the workbench switches to the Mocks
        // overlay so the user sees the running mock immediately.
        buildGroup.appendChild(el('button', {
            className: 'bowire-recording-action-btn',
            disabled: rec.steps.length === 0 || !window.__bowireMocks,
            title: t('rec.runAsMockTitle'),
            onClick: function () {
                if (!window.__bowireMocks) return;
                window.__bowireMocks.startFromRecording(rec, 0).then(function () {
                    window.__bowireMocks.open();
                }).catch(function () { /* toast already shown */ });
            }
        },
            el('span', { innerHTML: svgIcon('plug') }),
            el('span', { textContent: t('rec.runAsMock') })
        ));
        // #131 Phase 3 — "Benchmark" opens an Add-to-envelope picker.
        if (typeof addTargetToEnvelopePicker === 'function') {
            buildGroup.appendChild(el('button', {
                className: 'bowire-recording-action-btn',
                disabled: !_hasSteps,
                title: t('rec.toBenchmarkTitle'),
                onClick: function (e) {
                    addTargetToEnvelopePicker(e.clientX, e.clientY,
                        { type: 'recording-ref', recordingId: rec.id, stepIndex: null },
                        { name: 'Benchmark: ' + (rec.name || 'recording') }
                    );
                }
            },
                el('span', { innerHTML: svgIcon('lightning') }),
                el('span', { textContent: t('collections.benchmark') })
            ));
        }
        // R3a — Recordings detail → Benchmarking transition. Skips the
        // Add-to-envelope picker for the common "I want to load-test
        // exactly this recording" path: spawn a fresh spec wired to the
        // whole recording (stepIndex null = walk every step per VU
        // iteration) and jump to the Benchmarking rail with it
        // selected. createBenchmarkSpec lives in Bowire.Benchmarking;
        // guard the call so a host that doesn't reference the package
        // still gets a graceful no-op instead of a ReferenceError.
        if (typeof createBenchmarkSpec === 'function') {
            buildGroup.appendChild(el('button', {
                className: 'bowire-recording-action-btn',
                disabled: !_hasSteps,
                title: t('rec.rerunWithLoadTitle'),
                onClick: function () {
                    var spec = createBenchmarkSpec({
                        kind: 'recording',
                        sourceId: rec.id,
                        name: 'Re-run with load: ' + (rec.name || 'recording')
                    });
                    if (!spec) return;
                    railMode = 'benchmarks';
                    try { localStorage.setItem('bowire_rail_mode', 'benchmarks'); } catch (_) { /* ignore */ }
                    if (typeof benchmarksSelectedId !== 'undefined') benchmarksSelectedId = spec.id;
                    render();
                    if (typeof toast === 'function') {
                        toast(t('rec.benchmarkSpecCreated', { name: spec.name }), 'success');
                    }
                }
            },
                el('span', { innerHTML: svgIcon('lightning') }),
                el('span', { textContent: t('rec.rerunWithLoad') })
            ));
        }
        buildGroup.appendChild(el('button', {
            className: 'bowire-recording-action-btn',
            disabled: !_hasSteps,
            title: t('rec.toTestsTitle'),
            onClick: function () {
                var added = convertRecordingToTests(rec.id);
                addConsoleEntry({
                    type: 'response', method: rec.name,
                    statusKey: added === 1
                        ? 'console.status.assertionsAdded.one' : 'console.status.assertionsAdded.many',
                    statusParams: { count: added }
                });
                render();
            }
        },
            el('span', { innerHTML: svgIcon('check') }),
            el('span', { textContent: t('rec.toTests') })
        ));
        buildGroup.appendChild(el('button', {
            className: 'bowire-recording-action-btn',
            disabled: !_hasSteps,
            title: t('rec.toFlowTitle'),
            onClick: function () {
                var flowId = convertRecordingToFlow(rec.id);
                if (!flowId) return;
                railMode = 'flows';
                try { localStorage.setItem('bowire_rail_mode', 'flows'); } catch { /* ignore */ }
                if (typeof setSidebarView === 'function') setSidebarView('flows');
                flowEditorSelectedId = flowId;
                render();
                toast(t('rec.flowCreated'), 'success');
            }
        },
            el('span', { innerHTML: svgIcon('flow') }),
            el('span', { textContent: t('rec.toFlow') })
        ));
        toolbar.appendChild(buildGroup);

        // ---- Export group ----
        // Three formats (HAR, HTML report, JSON) folded behind one
        // "Export ▾" split-button-style menu so the toolbar doesn't
        // grow three near-identical buttons. Click the chevron (or
        // the button) → drops a small menu anchored to the button.
        var exportMenuOpen = recordingExportMenuOpenId === rec.id;
        var exportBtnWrapper = el('div', { className: 'bowire-recording-export-wrapper' });
        var exportBtn = el('button', {
            className: 'bowire-recording-action-btn bowire-recording-action-export',
            disabled: !_hasSteps,
            title: t('rec.exportTitle'),
            onClick: function (e) {
                e.stopPropagation();
                recordingExportMenuOpenId = exportMenuOpen ? null : rec.id;
                render();
            }
        },
            el('span', { innerHTML: svgIcon('download') }),
            el('span', { textContent: t('collections.export') }),
            el('span', { className: 'bowire-recording-export-caret', innerHTML: svgIcon('chevron') })
        );
        exportBtnWrapper.appendChild(exportBtn);
        if (exportMenuOpen) {
            var exportMenu = el('div', { className: 'bowire-recording-export-menu', role: 'menu' });
            function _exportItem(label, hint, fn) {
                exportMenu.appendChild(el('button', {
                    type: 'button',
                    className: 'bowire-recording-export-menu-item',
                    title: hint,
                    onClick: function (e) {
                        e.stopPropagation();
                        recordingExportMenuOpenId = null;
                        fn();
                        render();
                    }
                },
                    el('span', { className: 'bowire-recording-export-menu-item-label', textContent: label }),
                    el('span', { className: 'bowire-recording-export-menu-item-hint', textContent: hint })
                ));
            }
            _exportItem('HAR', t('rec.exportHarHint'),
                function () { exportRecordingAsHar(rec.id); });
            _exportItem(t('rec.exportHtml'), t('rec.exportHtmlHint'),
                function () { exportRecordingAsHtml(rec.id); });
            _exportItem('JSON', t('rec.exportJsonHint'),
                function () { exportRecordingAsJson(rec.id); });
            exportBtnWrapper.appendChild(exportMenu);
        }
        exportGroup.appendChild(exportBtnWrapper);
        // #39 — Import HAR sits next to Export. Passing the current
        // recording enables the "append to this recording" merge mode in
        // the preview; "create new recording" stays the default.
        exportGroup.appendChild(el('button', {
            className: 'bowire-recording-action-btn',
            title: t('rec.importHarTitle'),
            onClick: function () { importHarFromFile(rec); }
        },
            el('span', { innerHTML: svgIcon('upload') }),
            el('span', { textContent: t('rec.importHar') })
        ));
        // #539 — the rail could import HAR but not its own format, so a
        // .bwr shared by a colleague (or produced by `bowire import har`
        // / "Export → JSON") was openable everywhere except the
        // workbench that writes it. Lives in recording-correlation.js.
        if (typeof importRecordingFromFile === 'function') {
            exportGroup.appendChild(el('button', {
                className: 'bowire-recording-action-btn',
                title: t('rec.importBwrTitle'),
                onClick: function () { importRecordingFromFile(); }
            },
                el('span', { innerHTML: svgIcon('upload') }),
                el('span', { textContent: t('rec.importBwr') })
            ));
        }
        toolbar.appendChild(exportGroup);

        pane.appendChild(toolbar);

        // #132 — per-session tiles for an in-flight (or just-finished)
        // parallel-sessions run on THIS recording. The helper lives
        // in collections.js (shared between collection + recording
        // parallel runs); returns null when no run targets this rec.
        if (typeof renderParallelSessionsPanel === 'function') {
            var parallelPanel = renderParallelSessionsPanel('recording', rec.id);
            if (parallelPanel) pane.appendChild(parallelPanel);
        }

        // #539 — Steps | Correlated timeline. The step list answers
        // "what did I call"; the timeline answers "was that one
        // transaction, and where did it go". Same generic tab strip the
        // request + response panes use. The timeline lives in the
        // sibling fragment recording-correlation.js, so both the tab and
        // its content are typeof-guarded: a host that somehow ships
        // recording.js without it must degrade to the step list, not
        // throw out of render().
        var _timelineAvailable = typeof renderRecordingTimeline === 'function'
            && typeof recordingActiveDetailTab === 'function';
        var _detailTab = _timelineAvailable ? recordingActiveDetailTab(rec.id) : 'steps';
        if (_timelineAvailable) {
            // Both handlers re-resolve the recording from
            // recordingManagerSelectedId at CLICK time. morphdom keeps
            // this strip alive when the operator picks a different
            // recording, so a captured `rec` would flip the tab on the
            // recording they just left.
            var detailTabs = el('div', { className: 'bowire-tabs bowire-recording-detail-tabs' });
            detailTabs.appendChild(el('div', {
                className: 'bowire-tab' + (_detailTab === 'steps' ? ' active' : ''),
                textContent: t('rec.steps'),
                onClick: function () {
                    setRecordingDetailTab(recordingManagerSelectedId, 'steps');
                    render();
                }
            }));
            detailTabs.appendChild(el('div', {
                className: 'bowire-tab' + (_detailTab === 'timeline' ? ' active' : '')
                    + (_hasSteps ? '' : ' disabled'),
                title: _hasSteps
                    ? t('rec.timelineHint')
                    : t('rec.nothingToCorrelate'),
                textContent: t('rec.timeline'),
                onClick: function () {
                    var live = recordingsList.find(function (r) { return r.id === recordingManagerSelectedId; });
                    // Same three step shapes the toolbar gates on;
                    // ensureRecordingCorrelation hydrates the
                    // manifest-only ones before it posts.
                    var liveHasSteps = live && ((Array.isArray(live.steps) && live.steps.length > 0)
                        || (Array.isArray(live.stepsManifest) && live.stepsManifest.length > 0)
                        || (typeof live.stepCount === 'number' && live.stepCount > 0));
                    if (!liveHasSteps) return;
                    setRecordingDetailTab(live.id, 'timeline');
                    // Priming the model is a click-path mutation on
                    // purpose — renderRecordingTimeline itself never
                    // fetches.
                    var k = (typeof correlationKeyOf === 'function') ? correlationKeyOf(live) : null;
                    ensureRecordingCorrelation(live.id, k && k.name, k && k.value);
                    render();
                }
            }));
            pane.appendChild(detailTabs);
        }

        if (_detailTab === 'timeline' && _timelineAvailable) {
            pane.appendChild(renderRecordingTimeline(rec));
            return pane;
        }

        // Step list
        var stepsPane = el('div', { className: 'bowire-recording-steps' });
        if (rec.steps.length === 0) {
            stepsPane.appendChild(el('div', { className: 'bowire-recording-empty',
                textContent: rec.id === recordingActiveId
                    ? t('rec.inProgressHint')
                    : t('rec.noSteps') }));
        } else {
            for (var i = 0; i < rec.steps.length; i++) {
                stepsPane.appendChild(renderRecordingStepRow(rec, i));
            }
        }
        pane.appendChild(stepsPane);

        return pane;
    }

    // #1095 - how many frames a step recorded of a stream; 0 for a unary call.
    function recordedFrameCount(step) {
        return step && Array.isArray(step.receivedMessages) ? step.receivedMessages.length : 0;
    }

    // #1095 - when the step began, on the wall clock. A step the workbench
    // captured carries the time itself; a hand-written recording carries
    // offsets, counted from the recording's own creation time.
    function recordedStepStart(rec, step) {
        var at = step && typeof step.capturedAt === 'number' ? step.capturedAt : 0;
        if (at > 1e12) return at;
        var created = rec && typeof rec.createdAt === 'number' ? rec.createdAt : 0;
        return created + at;
    }

    function renderRecordingStepRow(rec, idx) {
        var step = rec.steps[idx];
        var replayResult = null;
        if (recordingReplayState && recordingReplayState.recordingId === rec.id) {
            replayResult = recordingReplayState.results.find(function (r) { return r.stepId === step.id; });
        }

        var statusBadge = el('span', {
            className: 'bowire-recording-step-status'
                + (replayResult ? (replayResult.pass ? ' pass' : ' fail') : ''),
            textContent: replayResult ? (replayResult.pass ? 'PASS' : 'FAIL') : (step.status || '?')
        });

        var protocolBadge = el('span', {
            className: 'bowire-recording-step-protocol',
            textContent: step.protocol || 'grpc'
        });

        var label = el('div', { className: 'bowire-recording-step-label' },
            el('span', { className: 'bowire-recording-step-index', textContent: String(idx + 1) + '.' }),
            protocolBadge,
            el('span', { className: 'bowire-recording-step-method',
                textContent: (step.service || '') + ' / ' + (step.method || '') }),
            statusBadge,
            step.durationMs ? el('span', { className: 'bowire-recording-step-duration',
                textContent: step.durationMs + 'ms' }) : null
        );

        // Per-row hover-revealed tool cluster — Replay in Compose +
        // Delete. Replay-in-Compose promotes the captured step into a
        // live Compose tab so the operator can iterate without
        // touching the recording itself; origin:'recording' on the
        // tab carries the breadcrumb back.
        var tools = el('div', { className: 'bowire-recording-step-tools' });
        // #1071 - a recorded MCP App session replays in the harness, answered
        // from the recording, with no server.
        if (step.app && step.app.html && typeof replayRecordedMcpApp === 'function') {
            tools.appendChild(el('button', {
                className: 'bowire-recording-step-tool bowire-recording-step-app',
                title: t('rec.replayApp'),
                'aria-label': t('rec.replayApp'),
                innerHTML: svgIcon('play'),
                onClick: function (e) {
                    e.stopPropagation();
                    replayRecordedMcpApp(step.app).catch(function (err) {
                        if (typeof toast === 'function') toast((err && err.message) || String(err), 'error');
                    });
                }
            }));
        }
        // #1095 - a step that recorded a stream shows its frames in the
        // response pane, with the viewers they call for, without a call.
        if (recordedFrameCount(step) > 0 && typeof playRecordedStream === 'function') {
            tools.appendChild(el('button', {
                className: 'bowire-recording-step-tool bowire-recording-step-frames',
                title: t('rec.showFrames', { count: recordedFrameCount(step) }),
                'aria-label': t('rec.showFramesAria'),
                innerHTML: svgIcon('play'),
                onClick: function (e) {
                    e.stopPropagation();
                    playRecordedStream(step, recordedStepStart(rec, step));
                }
            }));
        }
        if (typeof spawnDesignTabFromItem === 'function') {
            tools.appendChild(el('button', {
                className: 'bowire-recording-step-tool',
                title: t('rec.openInCompose'),
                'aria-label': t('rec.openInComposeAria'),
                innerHTML: svgIcon('compose'),
                onClick: function (e) {
                    e.stopPropagation();
                    // Step shape mirrors collection-item: protocol +
                    // service + method + body + metadata. spawnDesignTabFromItem
                    // is tolerant of missing fields.
                    var item = {
                        protocol: step.protocol || 'grpc',
                        service: step.service || '',
                        method: step.method || '',
                        methodType: step.methodType || 'Unary',
                        body: step.body || step.request || '{}',
                        messages: step.messages ? step.messages.slice()
                            : (step.body ? [step.body] : [step.request || '{}']),
                        metadata: step.metadata || null,
                        serverUrl: step.serverUrl || null,
                        urlMode: 'inline'
                    };
                    if (typeof railMode !== 'undefined') {
                        railMode = 'compose';
                        try { localStorage.setItem('bowire_rail_mode', 'compose'); } catch { /* ignore */ }
                    }
                    spawnDesignTabFromItem(item, {
                        kind: 'recording',
                        recordingId: rec.id,
                        stepIndex: idx,
                        name: rec.name
                    });
                    if (typeof toast === 'function') {
                        toast(t('rec.replayingInCompose'), 'success');
                    }
                    render();
                }
            }));
        }
        tools.appendChild(el('button', {
            className: 'bowire-recording-step-tool bowire-recording-step-delete',
            innerHTML: svgIcon('trash'),
            title: t('rec.removeStep'),
            'aria-label': t('rec.removeStep'),
            onClick: function (e) {
                e.stopPropagation();
                deleteRecordingStep(rec.id, step.id);
            }
        }));

        var row = el('div', { className: 'bowire-recording-step' }, label, tools);
        return row;
    }

    // #285 — Server-side recording-session SSE listener. The workbench
    // already drives capture/replay locally via recordingActiveId +
    // recordingsList — this listener is purely informational, surfacing
    // server-initiated transitions (e.g. an MCP agent calling
    // bowire.record.start while the user has a browser tab open) so the
    // UI can react in a future iteration. State is exposed on the global
    // window.__bowireRecordingSession; consumers can subscribe via the
    // 'bowire:recording-session' DOM event. Best-effort connect — falls
    // silent if EventSource is unavailable or the server is older than
    // #285. Zero behavioural change in the existing recorder flow.
    function _initRecordingSessionStream() {
        if (typeof window === 'undefined' || typeof EventSource === 'undefined') return;
        if (window.__bowireRecordingSessionStream) return;
        try {
            var url = (config && config.prefix ? config.prefix : '') + '/api/recording/session/events';
            var es = new EventSource(url);
            window.__bowireRecordingSessionStream = es;
            window.__bowireRecordingSession = window.__bowireRecordingSession || null;
            function dispatch(kind, detail) {
                window.__bowireRecordingSession = detail || null;
                try {
                    window.dispatchEvent(new CustomEvent('bowire:recording-session', {
                        detail: { kind: kind, session: detail }
                    }));
                } catch (_) { /* IE11-era guard; harmless in modern browsers */ }
            }
            function parse(e) {
                try { return JSON.parse(e.data); } catch (_) { return null; }
            }
            es.addEventListener('snapshot', function (e) { dispatch('snapshot', parse(e)); });
            es.addEventListener('started', function (e) {
                var p = parse(e); dispatch('started', p && p.session ? p.session : null);
            });
            es.addEventListener('step', function (e) {
                var p = parse(e); dispatch('step', p && p.session ? p.session : null);
            });
            es.addEventListener('mode', function (e) {
                var p = parse(e); dispatch('mode', p && p.session ? p.session : null);
            });
            es.addEventListener('stopped', function (e) {
                var p = parse(e); dispatch('stopped', null);
                window.__bowireRecordingSession = null;
            });
            es.onerror = function () { /* EventSource auto-reconnects; nothing to do */ };
        } catch (_) {
            // Server doesn't expose the endpoint, or browser blocked EventSource —
            // silently disable. The existing localStorage-backed recorder flow
            // keeps working unchanged.
        }
    }
    _initRecordingSessionStream();

    function renderRecordingsSidebar() {
        var sidebar = el('div', { id: 'bowire-sidebar', className: 'bowire-sidebar bowire-sidebar-mode' });

        // Per-row context menu = same actions the hover-reveal
        // exposes, in the same order. Both surfaces wired against
        // this single source so they can't drift apart.
        function _buildRecordingContextMenu(rec) {
            var hasSteps = (Array.isArray(rec.steps) && rec.steps.length > 0)
                || (Array.isArray(rec.stepsManifest) && rec.stepsManifest.length > 0)
                || (typeof rec.stepCount === 'number' && rec.stepCount > 0);
            var items = [];
            items.push({
                label: t('rec.replay'),
                disabled: !hasSteps,
                onClick: function () {
                    if (typeof replayRecording === 'function') replayRecording(rec.id);
                }
            });
            items.push({
                label: rec.id === recordingActiveId ? t('rec.stop') : t('rec.continue'),
                onClick: function () {
                    if (rec.id === recordingActiveId) {
                        if (typeof stopRecording === 'function') stopRecording();
                    } else {
                        if (typeof continueRecording === 'function') continueRecording(rec.id);
                    }
                }
            });
            // #539 — jump straight to the correlated view. Selecting
            // the recording is part of the action: the timeline lives
            // in the detail pane, so opening it from the sidebar has to
            // bring the pane along.
            items.push({
                label: t('rec.timeline'),
                disabled: !hasSteps || typeof renderRecordingTimeline !== 'function',
                onClick: function () {
                    if (typeof setRecordingDetailTab !== 'function') return;
                    recordingManagerSelectedId = rec.id;
                    setRecordingDetailTab(rec.id, 'timeline');
                    var k = (typeof correlationKeyOf === 'function') ? correlationKeyOf(rec) : null;
                    if (typeof ensureRecordingCorrelation === 'function') {
                        ensureRecordingCorrelation(rec.id, k && k.name, k && k.value);
                    }
                    render();
                }
            });
            items.push({ separator: true });
            items.push({
                label: t('sidebar.rename'),
                onClick: function () {
                    bowirePrompt(t('rec.name'), {
                        title: t('rec.rename'),
                        defaultValue: rec.name || '',
                        confirmText: t('common.save')
                    }).then(function (newName) {
                        if (!newName) return;
                        if (typeof renameRecording === 'function') renameRecording(rec.id, newName);
                    });
                }
            });
            items.push({
                label: t('rec.useAsMock'),
                disabled: !hasSteps,
                onClick: function () {
                    if (typeof useRecordingAsMock === 'function') useRecordingAsMock(rec);
                }
            });
            // #362 — explicit cross-rail handoff to Benchmarks (was only
            // reachable by rebuilding the target by hand on that rail).
            items.push({
                label: t('rec.benchmarkThis'),
                disabled: !hasSteps || typeof createBenchmarkSpec !== 'function',
                onClick: function () {
                    if (typeof createBenchmarkSpec !== 'function') return;
                    var spec = createBenchmarkSpec({
                        kind: 'recording',
                        sourceId: rec.id,
                        name: 'Benchmark ' + (rec.name || 'recording')
                    });
                    if (typeof benchmarksSelectedId !== 'undefined') benchmarksSelectedId = spec.id;
                    railMode = 'benchmarks';
                    try { localStorage.setItem('bowire_rail_mode', 'benchmarks'); } catch (_) { /* ignore */ }
                    if (typeof setSidebarView === 'function') setSidebarView('benchmarks');
                    toast(t('rec.benchmarkCreated', {
    name: rec.name || t('rec.fallbackName')
}), 'success');
                    render();
                }
            });
            items.push({
                label: t('rec.toCollection'),
                disabled: !hasSteps || typeof recordingToCollectionItems !== 'function',
                onClick: function () {
                    if (typeof recordingToCollectionItems !== 'function') return;
                    var items2 = recordingToCollectionItems(rec);
                    if (items2.length === 0) { toast(t('rec.noUnarySteps'), 'error'); return; }
                    if (typeof createCollection !== 'function' || typeof addToCollection !== 'function') return;
                    var col = createCollection((rec.name || 'Recording') + ' (from recording)');
                    items2.forEach(function (it) { addToCollection(col.id, it); });
                    collectionsList = loadCollections();
                    collectionManagerSelectedId = col.id;
                    toast(t('rec.collectionCreated', { count: items2.length }), 'success');
                    render();
                }
            });
            items.push({ separator: true });
            items.push({
                label: t('common.delete'),
                danger: true,
                onClick: function () {
                    if (typeof deleteRecording === 'function') deleteRecording(rec.id);
                }
            });
            return items;
        }

        // Bulk handlers — same projection regardless of whether they
        // were triggered from the selection toolbar or the per-row
        // ⋮ menu later.
        function _bulkDelete(ids) {
            var removed = [];
            ids.forEach(function (rid) {
                var idx = recordingsList.findIndex(function (r) { return r.id === rid; });
                if (idx < 0) return;
                removed.push({ entry: recordingsList[idx], originalIdx: idx, deletedAt: Date.now() });
                recordingsList.splice(idx, 1);
                if (recordingManagerSelectedId === rid) recordingManagerSelectedId = null;
                if (recordingActiveId === rid) recordingActiveId = null;
            });
            for (var k = removed.length - 1; k >= 0; k--) recordingsTrash.unshift(removed[k]);
            recordingsSelected.clear();
            recordingsSelectionAnchor = null;
            persistRecordings();
            persistRecordingsTrash();
            toast(removed.length + ' recording' + (removed.length === 1 ? '' : 's') + ' moved to trash', 'success', {
                undo: function () {
                    for (var u = 0; u < removed.length; u++) {
                        var trashed = removed[u];
                        recordingsList.splice(Math.min(trashed.originalIdx, recordingsList.length), 0, trashed.entry);
                        var tIdx = recordingsTrash.findIndex(function (x) { return x.entry && x.entry.id === trashed.entry.id; });
                        if (tIdx >= 0) recordingsTrash.splice(tIdx, 1);
                    }
                    persistRecordings();
                    persistRecordingsTrash();
                    render();
                }
            });
            render();
        }
        function _bulkConvertToCollection(ids) {
            if (typeof createCollection !== 'function' || typeof addToCollection !== 'function') return;
            var picks = ids
                .map(function (id) { return recordingsList.find(function (r) { return r.id === id; }); })
                .filter(Boolean);
            var allItems = [];
            picks.forEach(function (rec) {
                allItems = allItems.concat(recordingToCollectionItems(rec));
            });
            if (allItems.length === 0) {
                toast(t('rec.noUnarySteps'), 'error');
                return;
            }
            var name = picks.length === 1
                ? (picks[0].name + ' (from recording)')
                : (picks.length + ' recordings → collection');
            var col = createCollection(name);
            allItems.forEach(function (it) { addToCollection(col.id, it); });
            collectionsList = loadCollections();
            collectionManagerSelectedId = col.id;
            recordingsSelected.clear();
            recordingsSelectionAnchor = null;
            toast(t('rec.collectionCreatedNamed', {
    name: name, count: allItems.length
}), 'success');
            render();
        }

        // Unified sidebar toolbar (#143 / sidebar-consistency pass).
        // Default state offers Start/Stop primary + Refresh +
        // overflow; selection state swaps to bulk Delete / Convert
        // to collection + Clear.
        sidebar.appendChild(renderSidebarToolbar({
            title: t('sidebar.recordings.title'),
            primary: {
                // 'stop' is the real rounded-square glyph; 'square' isn't a
                // catalogue icon and fell back to the generic placeholder.
                icon: isRecording() ? 'stop' : 'record',
                title: isRecording() ? t('rec.stopCurrent') : t('rec.startNew'),
                onClick: function () {
                    if (isRecording()) stopRecording();
                    else startRecording();
                    if (recordingActiveId) recordingManagerSelectedId = recordingActiveId;
                    render();
                }
            },
            overflow: recordingsList.length > 0 ? [
                {
                    label: t('rec.trashAll'),
                    danger: true,
                    onClick: function () {
                        var n = recordingsList.length;
                        bowireConfirm(
                            t('rec.trashAllConfirm', { count: n }),
                            function () {
                                var removed = recordingsList.map(function (r, idx) {
                                    return { entry: r, originalIdx: idx, deletedAt: Date.now() };
                                });
                                recordingsList.length = 0;
                                recordingManagerSelectedId = null;
                                recordingActiveId = null;
                                for (var k = removed.length - 1; k >= 0; k--) recordingsTrash.unshift(removed[k]);
                                persistRecordings();
                                persistRecordingsTrash();
                                // #688 - one message, two shapes.
toast(trashed(removed.length === 1 ? 'rec.movedToTrashOne' : 'rec.movedToTrashMany',
    { count: removed.length }), 'success');
                                render();
                            },
                            { title: t('rec.trashAll'), confirmText: t('rec.moveCount', { count: n }),
    danger: true }
                        );
                    }
                }
            ] : null,
            selection: recordingsSelected.size > 0 ? {
                count: recordingsSelected.size,
                actions: [
                    {
                        icon: 'folder',
                        title: t('rec.selectedToCollection'),
                        onClick: function () {
                            _bulkConvertToCollection(Array.from(recordingsSelected));
                        }
                    },
                    {
                        icon: 'trash',
                        danger: true,
                        title: t('rec.trashSelected'),
                        onClick: function () {
                            _bulkDelete(Array.from(recordingsSelected));
                        }
                    }
                ],
                onClear: function () {
                    recordingsSelected.clear();
                    recordingsSelectionAnchor = null;
                    render();
                }
            } : null,
            // #362 — search + sort once there's more than one recording.
            search: (recordingsList.length > 1 && recordingsSelected.size === 0) ? {
                placeholder: t('rec.search'),
                value: recordingsSearchQuery,
                onInput: function (v) { recordingsSearchQuery = v; render(); }
            } : null,
            sort: (recordingsList.length > 1 && recordingsSelected.size === 0) ? {
                title: t('rec.sort'),
                value: recordingsSortBy || 'manual',
                options: BOWIRE_LIST_SORT_OPTIONS_WITH_MANUAL.concat(BOWIRE_LIST_SORT_OPTIONS),
                onChange: function (v) { recordingsSortBy = v; render(); }
            } : null
        }));

        // List
        if (recordingsList.length === 0) {
            // Sidebar shows the empty state as a single low-noise hint;
            // the full call-to-action lives in the main pane so the
            // operator doesn't read "No recordings yet · Start recording"
            // twice — once on the left, once in the middle.
            sidebar.appendChild(el('div', {
                className: 'bowire-pane-empty',
                style: 'padding:12px 14px',
                textContent: t('rec.noneYetPeriod')
            }));
        } else {
            var list = el('div', { id: 'bowire-recordings-list', className: 'bowire-env-list' });
            // #362 — filter + sort. Range-selection indices key off the
            // VISIBLE list so shift-click still selects a contiguous run
            // of what the operator actually sees.
            var visibleRecordings = applyListFilterSort(recordingsList, {
                filter: recordingsSearchQuery,
                sort: recordingsSortBy,
                nameOf: function (r) { return r.name; },
                createdOf: function (r) { return r.createdAt || r.startedAt; }
            });
            var recIds = visibleRecordings.map(function (r) { return r.id; });
            // #362 — reorder only in manual sort, no filter, no active
            // multi-selection (so drag ≠ range-select).
            var recReorderable = !recordingsSearchQuery
                && (recordingsSortBy === 'manual' || recordingsSortBy === '')
                && recordingsSelected.size === 0;
            if (visibleRecordings.length === 0) {
                list.appendChild(el('div', {
                    className: 'bowire-pane-empty',
                    style: 'padding:12px 14px',
                    textContent: t('rec.noMatch', { query: recordingsSearchQuery })
                }));
            }
            visibleRecordings.forEach(function (rec, idx) {
                // #144 Phase 1.8 — for manifest-only recordings the
                // steps[] array is empty until hydration; read step
                // count from stepCount (written by the backend) or
                // stepsManifest.length as a fallback.
                var stepN = 0;
                if (rec.steps && rec.steps.length) stepN = rec.steps.length;
                else if (typeof rec.stepCount === 'number') stepN = rec.stepCount;
                else if (Array.isArray(rec.stepsManifest)) stepN = rec.stepsManifest.length;

                var recRow = renderSidebarListItem({
                    id: 'bowire-rec-row-' + rec.id,
                    icon: 'filmstrip',
                    name: rec.name,
                    meta: stepN + ' step' + (stepN === 1 ? '' : 's'),
                    active: recordingManagerSelectedId === rec.id,
                    selected: recordingsSelected.has(rec.id),
                    // #362 — the actively-recording row gets the reserved
                    // ✓ slot (was inline "· ● recording" text) so the
                    // state marker lines up with every other rail.
                    isActive: rec.id === recordingActiveId,
                    reserveActiveSlot: true,
                    activeIcon: 'record',
                    activeTitle: t('coverage.source.recording'),
                    onContextMenu: function (e) {
                        e.preventDefault();
                        e.stopPropagation();
                        if (typeof showContextMenu === 'function') {
                            showContextMenu(e.clientX, e.clientY, _buildRecordingContextMenu(rec));
                        }
                    },
                    onClick: function (e) {
                        // #143 Phase 3 — modifier-aware click handling.
                        var isMod = applyListSelectionClick(recordingsSelected, recordingsSelectionAnchor, recIds, idx, e);
                        if (isMod) {
                            recordingsSelectionAnchor = idx;
                        } else {
                            recordingsSelected.clear();
                            recordingsSelectionAnchor = idx;
                            recordingManagerSelectedId = rec.id;
                            if (typeof hydrateRecording === 'function'
                                && (!Array.isArray(rec.steps) || rec.steps.length === 0)
                                && Array.isArray(rec.stepsManifest)
                                && rec.stepsManifest.length > 0) {
                                hydrateRecording(rec).then(function () { render(); });
                            }
                        }
                        render();
                    },
                    deleteTitle: t('sidebar.recordings.delete'),
                    onDelete: function () {
                        var dIdx = recordingsList.indexOf(rec);
                        if (dIdx < 0) return;
                        var backup = recordingsList[dIdx];
                        recordingsList.splice(dIdx, 1);
                        if (recordingManagerSelectedId === rec.id) recordingManagerSelectedId = null;
                        if (recordingActiveId === rec.id) recordingActiveId = null;
                        recordingsTrash.unshift({ entry: backup, deletedAt: Date.now(), originalIdx: dIdx });
                        persistRecordings();
                        persistRecordingsTrash();
                        toast(t('rec.movedToTrash'), 'success', {
                            undo: function () {
                                var trashed = recordingsTrash.shift();
                                if (trashed) {
                                    recordingsList.splice(Math.min(dIdx, recordingsList.length), 0, trashed.entry);
                                    persistRecordings();
                                    persistRecordingsTrash();
                                    render();
                                }
                            }
                        });
                        render();
                    }
                });
                if (recReorderable && typeof attachListReorder === 'function') {
                    attachListReorder(recRow, rec.id, function (dragId, targetId, after) {
                        if (moveInArrayById(recordingsList, dragId, targetId, after)) {
                            persistRecordings();
                            render();
                        }
                    });
                }
                // #363 — cross-rail drag: drop this recording on the
                // Benchmarks / Intercept rail icon to hand it off. Layered
                // after reorder so effectAllowed ends up 'copyMove'.
                if (typeof makeCrossRailDraggable === 'function') {
                    makeCrossRailDraggable(recRow, 'application/x-bowire-recording', { recordingId: rec.id });  // i18n-exempt: a drag-and-drop MIME type
                }
                list.appendChild(recRow);
            });
            sidebar.appendChild(list);
        }

        // #143 Phase 2 — Recently deleted recordings (30-day TTL).
        sidebar.appendChild(renderTrashSection({
            trashArray: recordingsTrash,
            isOpen: recordingsTrashOpen,
            setOpen: function (v) { recordingsTrashOpen = v; },
            restoreAt: function (trashed) {
                recordingsList.splice(Math.min(trashed.originalIdx || recordingsList.length, recordingsList.length), 0, trashed.entry);
                persistRecordings();
            },
            persist: function () { persistRecordingsTrash(); },
            nameOf: function (e) { return e && e.name ? e.name : '(unnamed recording)'; }
        }));

        return sidebar;
    }

    // #306 / #314 — Recordings owns its sidebar + main pane now (moved
    // out of core render-sidebar.js / render-main.js), registered on the
    // renderer-key seam. renderRecordingsMain reproduces the core main
    // container (id bowire-main-recordings) and dispatches to the
    // package-side renderRecordingDetail; it still calls core-provided
    // helpers (renderWorkspacePrereqEmpty / renderEmptyCard) via the
    // shared IIFE scope.
    function renderRecordingsMain() {
        var recMain = el('div', { id: 'bowire-main-recordings', className: 'bowire-main bowire-main-recordings' });
        if (!activeWorkspaceId && typeof renderWorkspacePrereqEmpty === 'function') {
            recMain.appendChild(renderWorkspacePrereqEmpty({
                icon: 'recording',
                railLabel: t('sidebar.recordings.title'),
                railBody: t('rec.railBody')
            }));
            return recMain;
        }
        var selectedRec = recordingsList.find(function (r) { return r.id === recordingManagerSelectedId; });
        if (selectedRec && typeof renderRecordingDetail === 'function') {
            if (typeof hydrateRecording === 'function' && selectedRec.steps === undefined) {
                hydrateRecording(selectedRec).then(function () { render(); });
            }
            recMain.appendChild(renderRecordingDetail(selectedRec));
        } else {
            var emptyWrap = el('div', { className: 'bowire-main-pad' });
            var noRecs = recordingsList.length === 0;
            emptyWrap.appendChild(renderEmptyCard({
                icon: 'recording',
                headline: noRecs ? t('rec.noneYet') : t('rec.pickOne'),
                body: noRecs
                    ? t('rec.emptyHint')
                    : t('rec.pickHint'),
                actions: noRecs ? [
                    { label: t('sidebar.recordings.start'), primary: true, onClick: function () {
                        startRecording();
                        railMode = 'discover';
                        try { localStorage.setItem('bowire_rail_mode', 'discover'); } catch (_) { /* ignore */ }
                        render();
                    } },
                    { label: t('rec.browseDiscover'), onClick: function () {
                        railMode = 'discover';
                        try { localStorage.setItem('bowire_rail_mode', 'discover'); } catch (_) { /* ignore */ }
                        render();
                    } },
                    { label: t('rec.importHar'), onClick: function () {
                        if (typeof importHarFromFile === 'function') importHarFromFile();
                    } },
                    { id: 'bowire-recordings-empty-tour-btn', label: t('common.takeTour'), onClick: function () {
                        if (typeof window !== 'undefined'
                            && typeof window.bowireStartCaptureRecordingTour === 'function') {
                            window.bowireStartCaptureRecordingTour({ force: true });
                        }
                    } }
                ] : []
            }));
            recMain.appendChild(emptyWrap);
        }
        return recMain;
    }

    if (typeof window !== 'undefined') {
        window.__bowireRailRenderers = window.__bowireRailRenderers || {};
        window.__bowireRailRenderers.recordingsSidebar = renderRecordingsSidebar;
        window.__bowireRailRenderers.recordingsMain = renderRecordingsMain;
    }

