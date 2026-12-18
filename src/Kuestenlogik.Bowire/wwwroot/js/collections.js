    // ---- Parallel Sessions (#132 Phase 1 — local) ----
    //
    // Live state for the most recently launched parallel-sessions run.
    // Per-session tiles render under the source toolbar while a run is
    // in flight; the toast carries start + finish summary. The state
    // object is shared between collection + recording sessions because
    // the only fields that differ are `kind` ('collection'/'recording')
    // and `sourceName`; the per-session shape is identical.
    //
    // Phase 1 scope (#132):
    //   - Sessions: 1 / 2 / 4 / 8 / custom (capped at 50 for browser sanity)
    //   - Each session walks the source independently (collection split
    //     round-robin, recording replayed in full per session)
    //   - Each session owns an isolated `captured` namespace so concurrent
    //     pre/post-script writes don't collide
    //   - Per-session progress tile in the result UI (current step,
    //     pass count, duration)
    //
    // Phase 2 (separate ticket): distributed across multiple Bowire
    // hosts, stagger ramp-up, per-session env policy, failure policy,
    // landing the saved run in the Benchmarks pane.
    var parallelSessionsState = null;

    // Sessions sketch presets surfaced by the Run-options modal.
    // 1 / 2 / 4 / 8 covers the day-to-day workflow; the custom slot
    // is a free-form input for stress runs (50 cap to keep the
    // browser responsive — beyond that the operator should move to a
    // host-side runner anyway).
    var PARALLEL_SESSION_PRESETS = [1, 2, 4, 8];
    var PARALLEL_SESSION_CAP = 50;

    // Modal-driven Run-options picker. Replaces the bare bowirePrompt
    // so the operator gets the preset shortcuts + an inline preview of
    // what the run will do (collection → round-robin / recording →
    // independent). Resolves to a run-options object
    // { sessions, hosts[], rampUpSeconds, continueOnError, envPool[] }
    // or null on cancel.
    //
    // #132 Phase 2 — the modal grew Hosts / Ramp-up / Failure policy
    // / Env pool fields. When the Hosts field carries a non-empty
    // comma-separated list the workbench dispatches via the
    // coordinator endpoint (/api/parallel/start); otherwise it stays
    // on the Phase 1 in-browser runner.
    function _openRunOptionsModal(kind, sourceId, sourceName) {
        return new Promise(function (resolve) {
            var existing = document.querySelector('.bowire-confirm-overlay');
            if (existing) existing.remove();

            var selected = 2;
            var customMode = false;

            var presetRow = el('div', { className: 'bowire-parallel-presets' });
            var customInput;
            var confirmBtn;
            var hostsInput;
            var rampUpInput;
            var failureSelect;
            var envPoolInput;

            function updateConfirmEnabled() {
                if (!confirmBtn) return;
                var n = customMode ? parseInt(String(customInput.value || '').trim(), 10) : selected;
                confirmBtn.disabled = !(n && n >= 1);
            }

            function selectPreset(n) {
                customMode = false;
                selected = n;
                Array.prototype.forEach.call(
                    presetRow.querySelectorAll('.bowire-parallel-preset'),
                    function (btn) {
                        btn.classList.toggle('selected',
                            !btn.dataset.custom && parseInt(btn.dataset.n, 10) === n);
                    });
                presetRow.querySelector('.bowire-parallel-preset[data-custom="1"]')
                    .classList.remove('selected');
                customInput.disabled = true;
                updateConfirmEnabled();
            }

            PARALLEL_SESSION_PRESETS.forEach(function (n) {
                presetRow.appendChild(el('button', {
                    type: 'button',
                    className: 'bowire-parallel-preset' + (n === selected ? ' selected' : ''),
                    'data-n': String(n),
                    textContent: String(n),
                    onClick: function () { selectPreset(n); }
                }));
            });
            var customBtn = el('button', {
                type: 'button',
                className: 'bowire-parallel-preset',
                'data-custom': '1',
                textContent: t('parallel.custom'),
                onClick: function () {
                    customMode = true;
                    Array.prototype.forEach.call(
                        presetRow.querySelectorAll('.bowire-parallel-preset'),
                        function (btn) { btn.classList.remove('selected'); });
                    customBtn.classList.add('selected');
                    customInput.disabled = false;
                    customInput.focus();
                    customInput.select();
                    updateConfirmEnabled();
                }
            });
            presetRow.appendChild(customBtn);

            customInput = el('input', {
                type: 'number',
                className: 'bowire-parallel-custom-input',
                value: '16',
                min: '1',
                max: String(PARALLEL_SESSION_CAP),
                disabled: true,
                'aria-label': t('parallel.customAria'),
                onInput: updateConfirmEnabled
            });

            // Phase-2 fields — Hosts / Ramp-up / Failure / Env pool.
            // Persisted in localStorage so repeat runs against the same
            // executor fleet don't force the operator to retype the
            // host list every time. Stored as a JSON blob keyed by
            // workspace so two workspaces can target different
            // executor fleets without one stomping the other's
            // defaults.
            var savedOpts = _loadParallelDefaults();
            hostsInput = el('input', {
                type: 'text',
                className: 'bowire-parallel-field-input',
                placeholder: t('parallel.hostsPlaceholder'),
                value: savedOpts.hosts || '',
                'aria-label': t('parallel.hostsAria')
            });
            rampUpInput = el('input', {
                type: 'number',
                className: 'bowire-parallel-field-input',
                min: '0',
                step: '1',
                value: String(savedOpts.rampUpSeconds || 0),
                'aria-label': t('parallel.rampUpAria')
            });
            failureSelect = el('select', {
                className: 'bowire-parallel-field-input',
                'aria-label': t('parallel.failureAria')
            },
                el('option', { value: 'continue', textContent: t('parallel.continueOnError') }),
                el('option', { value: 'abort', textContent: t('parallel.abortOnFailure') })
            );
            failureSelect.value = savedOpts.continueOnError === false ? 'abort' : 'continue';
            envPoolInput = el('input', {
                type: 'text',
                className: 'bowire-parallel-field-input',
                placeholder: t('parallel.envPoolPlaceholder'),
                value: savedOpts.envPool || '',
                'aria-label': t('parallel.envPoolAria')
            });

            function makeField(labelText, hint, control) {
                return el('div', { className: 'bowire-parallel-field' },
                    el('label', { className: 'bowire-parallel-field-label', textContent: labelText }),
                    control,
                    hint ? el('div', { className: 'bowire-parallel-field-hint', textContent: hint }) : null
                );
            }

            var hintText = (kind === 'collection')
                ? t('parallel.hintCollection')
                : t('parallel.hintRecording');

            confirmBtn = el('button', {
                className: 'bowire-confirm-btn',
                textContent: t('parallel.run'),
                onClick: function () {
                    var n = customMode ? parseInt(String(customInput.value || '').trim(), 10) : selected;
                    if (!n || n < 1) return;
                    if (n > PARALLEL_SESSION_CAP) n = PARALLEL_SESSION_CAP;
                    var hosts = String(hostsInput.value || '')
                        .split(',').map(function (h) { return h.trim(); })
                        .filter(function (h) { return h.length > 0; });
                    var envPool = String(envPoolInput.value || '')
                        .split(',').map(function (h) { return h.trim(); })
                        .filter(function (h) { return h.length > 0; });
                    var rampUp = parseFloat(rampUpInput.value);
                    if (!isFinite(rampUp) || rampUp < 0) rampUp = 0;
                    var continueOnError = failureSelect.value !== 'abort';
                    var opts = {
                        sessions: n,
                        hosts: hosts,
                        rampUpSeconds: rampUp,
                        continueOnError: continueOnError,
                        envPool: envPool
                    };
                    _persistParallelDefaults({
                        hosts: hostsInput.value,
                        rampUpSeconds: rampUp,
                        continueOnError: continueOnError,
                        envPool: envPoolInput.value
                    });
                    overlay.remove();
                    resolve(opts);
                }
            });
            var cancelBtn = el('button', {
                className: 'bowire-confirm-btn cancel',
                textContent: t('common.cancel'),
                onClick: function () { overlay.remove(); resolve(null); }
            });

            // #140 — Presets bar at the top of the Run-options modal.
            // Saves the entire opts shape (sessions count + hosts +
            // ramp-up + failure policy + env pool) as a named preset.
            // Apply re-seeds every form field; the next run-options
            // modal open then pre-fills from the preset's snapshot via
            // the regular _loadParallelDefaults path because Apply also
            // persists the same defaults. Mirrors the renderPresetsBar
            // call shape benchmarks.js uses.
            var presetsBarSlot = null;
            if (typeof renderPresetsBar === 'function') {
                try {
                    presetsBarSlot = renderPresetsBar({
                        mode: 'parallel',
                        snapshot: function () {
                            var n = customMode ? parseInt(String(customInput.value || '').trim(), 10) : selected;
                            return {
                                sessions: n,
                                hosts: hostsInput ? hostsInput.value : '',
                                rampUpSeconds: rampUpInput ? parseFloat(rampUpInput.value) || 0 : 0,
                                continueOnError: failureSelect ? failureSelect.value !== 'abort' : true,
                                envPool: envPoolInput ? envPoolInput.value : ''
                            };
                        },
                        apply: function (cfg) {
                            if (!cfg) return;
                            if (typeof cfg.sessions === 'number' && cfg.sessions >= 1) {
                                if (PARALLEL_SESSION_PRESETS.indexOf(cfg.sessions) >= 0) {
                                    selectPreset(cfg.sessions);
                                } else {
                                    customMode = true;
                                    Array.prototype.forEach.call(
                                        presetRow.querySelectorAll('.bowire-parallel-preset'),
                                        function (btn) { btn.classList.remove('selected'); });
                                    var cb = presetRow.querySelector('.bowire-parallel-preset[data-custom="1"]');
                                    if (cb) cb.classList.add('selected');
                                    customInput.disabled = false;
                                    customInput.value = String(cfg.sessions);
                                    updateConfirmEnabled();
                                }
                            }
                            if (typeof cfg.hosts === 'string') hostsInput.value = cfg.hosts;
                            if (cfg.rampUpSeconds !== undefined) rampUpInput.value = String(cfg.rampUpSeconds);
                            if (cfg.continueOnError !== undefined) {
                                failureSelect.value = cfg.continueOnError === false ? 'abort' : 'continue';
                            }
                            if (typeof cfg.envPool === 'string') envPoolInput.value = cfg.envPool;
                            // Mirror the live form into the persisted
                            // defaults so the next plain modal-open path
                            // (no preset apply) sees the same shape.
                            _persistParallelDefaults({
                                hosts: hostsInput.value,
                                rampUpSeconds: parseFloat(rampUpInput.value) || 0,
                                continueOnError: failureSelect.value !== 'abort',
                                envPool: envPoolInput.value
                            });
                        }
                    });
                } catch (e) { /* presets.js not loaded — skip the bar */ }
            }

            var dialog = el('div', {
                className: 'bowire-confirm-dialog bowire-parallel-dialog',
                role: 'dialog',
                'aria-modal': 'true',
                'aria-labelledby': 'bowire-parallel-title'
            },
                el('div', { id: 'bowire-parallel-title', className: 'bowire-confirm-title',
                    textContent: t('parallel.dialogTitle', {
                        source: sourceName || t(kind === 'collection'
                            ? 'parallel.sourceCollection' : 'parallel.sourceRecording')
                    }) }),
                presetsBarSlot,
                el('div', { className: 'bowire-confirm-message', textContent: t('parallel.howMany') }),
                presetRow,
                customInput,
                el('div', { className: 'bowire-parallel-hint', textContent: hintText }),
                el('div', { className: 'bowire-parallel-section-label',
                    textContent: t('parallel.sectionLabel') }),
                makeField(t('parallel.hostsLabel'), t('parallel.hostsHint'), hostsInput),
                // #128 - executors a hub knows about, one click each.
                typeof renderHubExecutorPicker === 'function' ? renderHubExecutorPicker(hostsInput) : null,
                makeField(t('parallel.rampUpLabel'), t('parallel.rampUpHint'), rampUpInput),
                makeField(t('parallel.failureLabel'), null, failureSelect),
                makeField(t('parallel.envPoolLabel'), t('parallel.envPoolHint'), envPoolInput),
                el('div', { className: 'bowire-confirm-actions' }, cancelBtn, confirmBtn)
            );

            var overlay = el('div', {
                className: 'bowire-confirm-overlay',
                onClick: function (e) { if (e.target === overlay) { overlay.remove(); resolve(null); } }
            }, dialog);
            document.body.appendChild(overlay);
            updateConfirmEnabled();
        });
    }

    // Run-options defaults — persisted per-workspace so the host list
    // and ramp-up survive a page reload. Wrapped in try/catch because
    // localStorage may be unavailable (private windows, quota errors)
    // — silent fallback keeps the modal usable.
    var PARALLEL_DEFAULTS_KEY = 'bowire_parallel_defaults_v1';
    function _loadParallelDefaults() {
        try {
            var raw = localStorage.getItem(wsKey(PARALLEL_DEFAULTS_KEY));
            return raw ? JSON.parse(raw) : {};
        } catch { return {}; }
    }
    function _persistParallelDefaults(opts) {
        try {
            localStorage.setItem(wsKey(PARALLEL_DEFAULTS_KEY), JSON.stringify(opts));
        } catch { /* quota / disabled — defaults just won't survive reload */ }
    }

    function _promptAndRunParallel(kind, sourceId, sourceName) {
        _openRunOptionsModal(kind, sourceId, sourceName).then(function (opts) {
            if (opts == null) return;
            _runParallelSessions(kind, sourceId, sourceName, opts);
        });
    }

    async function _runParallelSessions(kind, sourceId, sourceName, opts) {
        // Back-compat: callers that still pass a bare number get
        // promoted to the opts shape with empty hosts (local-only,
        // matches Phase 1 behaviour).
        if (typeof opts === 'number') {
            opts = { sessions: opts, hosts: [], rampUpSeconds: 0,
                continueOnError: true, envPool: [] };
        }
        var sessionCount = opts.sessions;
        var source = (kind === 'collection')
            ? collectionsList.find(function (c) { return c.id === sourceId; })
            : recordingsList.find(function (r) { return r.id === sourceId; });
        if (!source) {
            toast(t('parallel.sourceNotFound', { kind: kind }), 'error');
            return;
        }

        var totalSteps = (kind === 'collection')
            ? (Array.isArray(source.items) ? source.items.length : 0)
            : (Array.isArray(source.steps) ? source.steps.length : 0);
        if (totalSteps === 0) {
            toast(t('parallel.sourceEmpty'), 'error');
            return;
        }

        // Phase 2 — when the operator filled the Hosts field, the
        // distributed coordinator endpoint owns the run. We POST the
        // full target list + session count + ramp-up + failure policy
        // and let the coordinator shard sessions across hosts. The
        // per-session live tiles fall back to a single
        // "distributed run" summary tile in this path because the
        // browser doesn't observe per-step progress on remote hosts.
        if (Array.isArray(opts.hosts) && opts.hosts.length > 0) {
            return _runDistributedParallel(kind, sourceId, sourceName, source, opts);
        }

        // Per-session work distribution.
        //   collection: round-robin (session k owns items where idx % N === k)
        //               so a 10-item collection across 4 sessions gives
        //               sessions {3,3,2,2} items — even load with N coprime.
        //   recording:  every session replays every step (independent
        //               sessions — the parallel-load shape, not a
        //               sharded one).
        var sessions = [];
        for (var i = 0; i < sessionCount; i++) {
            var workIndices;
            if (kind === 'collection') {
                workIndices = [];
                for (var j = i; j < totalSteps; j += sessionCount) workIndices.push(j);
            } else {
                workIndices = null; // recording — all steps
            }
            sessions.push({
                index: i,
                status: 'running',
                pass: null,
                durationMs: 0,
                error: null,
                // Per-session captured-vars bag — keeps concurrent
                // ctx.vars.captured.* writes from colliding. Each
                // session reads + writes its own object; render +
                // post-run inspection can show the per-session
                // capture set without a global-bag race.
                captured: {},
                stepIndex: -1,
                stepTotal: kind === 'collection' ? workIndices.length : totalSteps,
                workIndices: workIndices,
                passCount: 0,
                failCount: 0,
                results: []
            });
        }
        parallelSessionsState = {
            kind: kind,
            sourceId: sourceId,
            sourceName: sourceName,
            sessionCount: sessionCount,
            totalSteps: totalSteps,
            sessions: sessions,
            status: 'running',
            startedAt: Date.now(),
            durationMs: 0
        };
        render();
        toast(t('parallel.starting', { count: sessionCount, source: sourceName }), 'info');

        var runner = (kind === 'collection') ? _runCollectionSession : _runRecordingSession;
        var startMs = performance.now();
        var promises = sessions.map(function (s) {
            return runner(source, s).then(function (result) {
                s.status = 'done';
                s.pass = !!result.pass;
                s.durationMs = result.durationMs;
                s.results = result.results;
                render();
                return result;
            }, function (err) {
                s.status = 'done';
                s.pass = false;
                s.error = (err && err.message) || String(err);
                render();
                return { pass: false };
            });
        });
        await Promise.all(promises);
        parallelSessionsState.status = 'done';
        parallelSessionsState.durationMs = performance.now() - startMs;

        var passed = sessions.filter(function (s) { return s.pass; }).length;
        var failed = sessionCount - passed;
        toast(
            sessionCount + ' sessions finished — ' + passed + ' passed, ' + failed + ' failed'
            + ' in ' + Math.round(parallelSessionsState.durationMs) + ' ms',
            failed === 0 ? 'success' : 'error'
        );
        render();
    }

    // #132 Phase 2 — Build the flat target list the coordinator
    // endpoint replays. The browser pre-resolves env-var substitution
    // and turns each recording step / collection item into a
    // self-contained { url, method, body, headers, label, protocol }
    // record so the worker stays oblivious to the source shape and
    // doesn't need to ship the recording schema (or its protocol
    // plugins) on every executor host.
    //
    // Both kinds collapse to "POST against the source's serverUrl with
    // the substituted body". This is the same wire shape the
    // collection runner's runCollectionItem emits — the executor host
    // just hits the URL directly instead of routing through its own
    // invoke rpc (which would need the recording's protocol plugin to
    // be installed on every executor).
    function _buildParallelTargets(kind, source) {
        var out = [];
        var raw = (kind === 'collection') ? (source.items || []) : (source.steps || []);
        for (var i = 0; i < raw.length; i++) {
            var step = raw[i];
            if (step.methodType && step.methodType !== 'Unary') continue;
            var bodyText = step.body
                || (Array.isArray(step.messages) ? step.messages[0] : '')
                || '{}';
            var substitutedBody = (typeof substituteVars === 'function')
                ? substituteVars(bodyText) : bodyText;
            var headers = {};
            if (step.metadata) {
                Object.keys(step.metadata).forEach(function (k) {
                    var v = String(step.metadata[k]);
                    headers[k] = (typeof substituteVars === 'function')
                        ? substituteVars(v) : v;
                });
            }
            var serverUrl = step.serverUrl
                || ((typeof serverUrls !== 'undefined' && serverUrls.length > 0)
                    ? serverUrls[0] : '');
            // Default to the gRPC-style {server}/{service}/{method}
            // path. REST steps already carry the path on serverUrl
            // (Postman import seeds serverUrl with the full URL), so
            // the / service / method tail collapses to "//" which
            // most servers accept. The executor host can be a real
            // upstream or a Bowire host running in mock mode.
            var url = serverUrl;
            if (step.service && step.method
                && url && url.indexOf(step.service) === -1) {
                url = url.replace(/\/+$/, '') + '/'
                    + step.service + '/' + step.method;
            }
            out.push({
                url: url,
                method: step.httpVerb || (step.protocol === 'rest' ? 'POST' : 'POST'),
                body: substitutedBody,
                headers: Object.keys(headers).length > 0 ? headers : null,
                label: (step.service ? step.service + '/' : '')
                    + (step.method || 'step ' + (i + 1)),
                protocol: step.protocol || null
            });
        }
        return out;
    }

    async function _runDistributedParallel(kind, sourceId, sourceName, source, opts) {
        var targets = _buildParallelTargets(kind, source);
        if (targets.length === 0) {
            toast(t('parallel.noUnaryTargets', { kind: kind }), 'error');
            return;
        }
        // Render one synthetic "host" tile per remote host so the
        // operator gets at-a-glance feedback while the coordinator
        // is in flight. Per-step tiles only land after the
        // coordinator returns; this matches the Phase-1 live-tile
        // pattern within the constraints of remote execution.
        parallelSessionsState = {
            kind: kind,
            sourceId: sourceId,
            sourceName: sourceName,
            sessionCount: opts.sessions,
            totalSteps: targets.length,
            sessions: [],
            distributed: true,
            hosts: opts.hosts.slice(),
            status: 'running',
            startedAt: Date.now(),
            durationMs: 0
        };
        render();
        // #688 - one message, two shapes.
        toast(t(opts.hosts.length === 1 ? 'parallel.dispatching.one' : 'parallel.dispatching.many',
            { count: opts.sessions, hosts: opts.hosts.length }), 'info');

        var startMs = performance.now();
        var body = {
            targets: targets,
            sessionCount: opts.sessions,
            hosts: opts.hosts,
            rampUpSeconds: opts.rampUpSeconds || 0,
            continueOnError: opts.continueOnError !== false,
            envPool: Array.isArray(opts.envPool) ? opts.envPool : []
        };
        try {
            var resp = await fetch(config.prefix + '/api/parallel/start', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(body)
            });
            var json = await resp.json();
            if (!resp.ok) {
                parallelSessionsState.status = 'done';
                parallelSessionsState.durationMs = performance.now() - startMs;
                toast(t('parallel.distributedFailed', {
                    reason: (json && json.title) ? json.title : ('HTTP ' + resp.status)
                }), 'error');
                render();
                return;
            }
            // Project the wire shape onto the per-session tile model so
            // the existing renderParallelSessionsPanel can show the
            // result without a separate render path. Each session
            // tile carries its host (derived from the hosts[] roll-up
            // — sessions land in host order in the merged response).
            var perHostSessions = [];
            (json.hosts || []).forEach(function (h) {
                for (var k = 0; k < h.sessionCount; k++) perHostSessions.push(h.host);
            });
            // #132 Phase 1 polish — slot the flat per-target results
            // back onto their session so the aggregate panel (which
            // walks session.results[]) sees the same shape for local
            // and distributed runs.
            var resultsBySession = {};
            (json.results || []).forEach(function (r) {
                var key = r.sessionIndex != null ? r.sessionIndex : 0;
                if (!resultsBySession[key]) resultsBySession[key] = [];
                resultsBySession[key].push({
                    pass: !!r.pass,
                    status: r.status != null ? String(r.status) : (r.pass ? 'OK' : 'Error'),  // i18n-exempt: status label, carried on the console entry and the run summary
                    durationMs: r.durationMs || 0,
                    stepIndex: r.targetIndex != null ? r.targetIndex : 0,
                    stepLabel: r.label || ((targets[r.targetIndex] && targets[r.targetIndex].label)
                        || ('target ' + ((r.targetIndex || 0) + 1))),
                    error: r.error || null
                });
            });
            parallelSessionsState.sessions = (json.sessions || []).map(function (s, idx) {
                var sIdx = s.sessionIndex != null ? s.sessionIndex : idx;
                return {
                    index: sIdx,
                    host: perHostSessions[idx] || null,
                    envId: s.envId || null,
                    status: 'done',
                    pass: s.failCount === 0 && !s.aborted,
                    durationMs: s.durationMs || 0,
                    passCount: s.passCount || 0,
                    failCount: s.failCount || 0,
                    stepIndex: -1,
                    stepTotal: targets.length,
                    aborted: s.aborted || null,
                    error: s.aborted || null,
                    results: resultsBySession[sIdx] || []
                };
            });
            parallelSessionsState.hostSummaries = json.hosts || [];
            parallelSessionsState.status = 'done';
            parallelSessionsState.durationMs = performance.now() - startMs;
            toast(
                // #688 - one message, two shapes.
                t((json.hosts || []).length === 1
                    ? 'parallel.distributedDoneOne' : 'parallel.distributedDoneMany', {
                    passed: json.passCount || 0,
                    failed: json.failCount || 0,
                    hosts: (json.hosts || []).length,
                    ms: Math.round(parallelSessionsState.durationMs)
                }),
                (json.failCount || 0) === 0 ? 'success' : 'error'
            );
            render();
        } catch (e) {
            parallelSessionsState.status = 'done';
            parallelSessionsState.durationMs = performance.now() - startMs;
            toast(t('parallel.distributedFailed', { reason: e.message || e }), 'error');
            render();
        }
    }

    // One isolated collection session — sequential through its assigned
    // item slice. `session.workIndices` holds the round-robin slice;
    // `session.captured` is the per-session vars bag forwarded into
    // pre/post-scripts so concurrent sessions don't write each other's
    // capture state.
    //
    // #132 Phase 1 polish — each result row carries stepIndex (the
    // source-item index, NOT the per-session slice position) + label
    // so the aggregate panel can roll up the per-step histogram across
    // every session without re-derefencing the source.
    async function _runCollectionSession(col, session) {
        var startMs = performance.now();
        var results = [];
        var allPass = true;
        var indices = session.workIndices || col.items.map(function (_, i) { return i; });
        for (var k = 0; k < indices.length; k++) {
            session.stepIndex = k;
            render();
            var srcIdx = indices[k];
            var item = col.items[srcIdx];
            var stepLabel = (item && (item.name || (item.service && item.method
                ? item.service + '/' + item.method : null)))
                || ('item ' + (srcIdx + 1));
            try {
                var r = await runCollectionItem(item, { capturedBag: session.captured, collectionVars: _collectionVars(col) });
                r.stepIndex = srcIdx;
                r.stepLabel = stepLabel;
                results.push(r);
                if (r.pass) session.passCount++; else { session.failCount++; allPass = false; }
            } catch (e) {
                allPass = false;
                session.failCount++;
                results.push({ pass: false, status: 'NetworkError',  // i18n-exempt: status label, carried on the console entry and the run summary
                    error: e.message, stepIndex: srcIdx, stepLabel: stepLabel });
            }
        }
        return { pass: allPass, results: results, durationMs: performance.now() - startMs };
    }

    // One isolated recording session — sequential through every step
    // with the per-session captured bag forwarded into pre/post-scripts.
    //
    // #132 Phase 1 polish — same per-step annotation contract as the
    // collection runner so the cross-session aggregator has one shape
    // to consume regardless of source kind.
    async function _runRecordingSession(rec, session) {
        var startMs = performance.now();
        var results = [];
        var allPass = true;
        for (var i = 0; i < rec.steps.length; i++) {
            session.stepIndex = i;
            render();
            var step = rec.steps[i];
            var stepLabel = (step.service && step.method)
                ? (step.service + '/' + step.method)
                : ('step ' + (i + 1));
            try {
                var r = await replaySingleStep(step, { capturedBag: session.captured });
                r.stepIndex = i;
                r.stepLabel = stepLabel;
                results.push(r);
                if (r.pass) session.passCount++; else { session.failCount++; allPass = false; }
            } catch (e) {
                allPass = false;
                session.failCount++;
                results.push({ pass: false, status: 'NetworkError',  // i18n-exempt: status label, carried on the console entry and the run summary
                    error: e.message, stepIndex: i, stepLabel: stepLabel });
            }
        }
        return { pass: allPass, results: results, durationMs: performance.now() - startMs };
    }

    // Per-session live tiles rendered under the source toolbar while a
    // parallel run is in flight (and the post-run summary). Caller
    // passes the (kind, sourceId) of the panel it's rendering — we
    // bail when the active parallel-sessions run belongs to a
    // different source so two recordings/collections can have their
    // own panels without cross-contamination.
    function renderParallelSessionsPanel(kind, sourceId) {
        if (!parallelSessionsState) return null;
        if (parallelSessionsState.kind !== kind) return null;
        if (parallelSessionsState.sourceId !== sourceId) return null;

        var st = parallelSessionsState;
        var panel = el('div', { className: 'bowire-parallel-panel' });

        var passed = st.sessions.filter(function (s) { return s.pass; }).length;
        var failed = st.sessions.filter(function (s) { return s.status === 'done' && !s.pass; }).length;
        var running = st.sessions.filter(function (s) { return s.status === 'running'; }).length;
        var headerText = st.status === 'running'
            ? t('parallel.summaryRunning', { running: running, passed: passed, failed: failed })
            : t('parallel.summaryDone', {
                passed: passed, total: st.sessionCount, ms: Math.round(st.durationMs)
            });
        panel.appendChild(el('div', { className: 'bowire-parallel-panel-header' },
            el('strong', { textContent: t('parallel.panelTitle') }),
            el('span', { className: 'bowire-parallel-panel-summary', textContent: headerText }),
            st.status === 'done' ? el('button', {
                type: 'button',
                className: 'bowire-parallel-panel-dismiss',
                title: t('common.dismiss'),
                'aria-label': t('parallel.dismissAria'),
                textContent: '×',
                onClick: function () { parallelSessionsState = null; render(); }
            }) : null
        ));

        // #132 Phase 2 — distributed runs show a per-host roll-up
        // strip above the per-session tiles so the operator sees
        // host-level pass/fail / latency at a glance. Local runs
        // skip this (no host fan-out, no roll-up).
        if (st.distributed && Array.isArray(st.hostSummaries) && st.hostSummaries.length > 0) {
            var hostStrip = el('div', { className: 'bowire-parallel-hosts-strip' });
            st.hostSummaries.forEach(function (h) {
                var statusClass = h.error
                    ? ' fail'
                    : (h.failCount > 0 ? ' fail' : ' pass');
                hostStrip.appendChild(el('div', { className: 'bowire-parallel-host-chip' + statusClass,
                        title: h.error || (h.passCount + ' passed, ' + h.failCount + ' failed in ' + h.durationMs + ' ms') },
                    el('span', { className: 'bowire-parallel-host-chip-name', textContent: h.host }),
                    el('span', { className: 'bowire-parallel-host-chip-count',
                        textContent: h.sessionCount + 's' })
                ));
            });
            panel.appendChild(hostStrip);
        } else if (st.distributed && Array.isArray(st.hosts) && st.status === 'running') {
            // Pre-result placeholder — show the host list so the
            // operator can confirm the dispatch went out.
            var pending = el('div', { className: 'bowire-parallel-hosts-strip' });
            st.hosts.forEach(function (host) {
                pending.appendChild(el('div', { className: 'bowire-parallel-host-chip running',
                        title: t('parallel.dispatchInFlight') },
                    el('span', { className: 'bowire-parallel-host-chip-name', textContent: host })
                ));
            });
            panel.appendChild(pending);
        }

        var tiles = el('div', { className: 'bowire-parallel-tiles' });
        st.sessions.forEach(function (s) {
            var statusClass = s.status === 'done'
                ? (s.pass ? ' pass' : ' fail')
                : ' running';
            var progressText;
            if (s.status === 'running') {
                var nth = s.stepIndex >= 0 ? (s.stepIndex + 1) : 0;
                progressText = 'step ' + nth + ' / ' + s.stepTotal;
            } else {
                progressText = s.passCount + ' pass'
                    + (s.failCount > 0 ? ' / ' + s.failCount + ' fail' : '')
                    + ' · ' + Math.round(s.durationMs) + ' ms';
            }
            // Distributed sessions surface their host + env slot
            // inline so the operator can attribute a failed slot back
            // to its executor without hunting through the host strip.
            var hostBadge = s.host
                ? el('span', { className: 'bowire-parallel-tile-host',
                    title: s.host, textContent: _shortHost(s.host) })
                : null;
            var envBadge = s.envId
                ? el('span', { className: 'bowire-parallel-tile-env', textContent: s.envId })
                : null;
            var tile = el('div', { className: 'bowire-parallel-tile' + statusClass },
                el('span', { className: 'bowire-parallel-tile-index',
                    textContent: '#' + (s.index + 1) }),
                el('span', { className: 'bowire-parallel-tile-status',
                    textContent: s.status === 'done' ? (s.pass ? 'PASS' : 'FAIL') : 'RUNNING' }),
                hostBadge,
                envBadge,
                el('span', { className: 'bowire-parallel-tile-progress', textContent: progressText }),
                s.error ? el('span', { className: 'bowire-parallel-tile-error',
                    title: s.error, textContent: s.error.slice(0, 60) }) : null
            );
            tiles.appendChild(tile);
        });
        panel.appendChild(tiles);

        // #132 Phase 1 polish — aggregate percentile tiles + per-step
        // status histogram + Save-to-Benchmarks / Export toolbar. The
        // operator gets the cross-session distribution at the same
        // altitude they already see per-session tiles; the histogram
        // surfaces "did sessions diverge on the same step?" — the
        // shape that turns a 200-iteration parallel run into actual
        // load-test insight rather than a wall of OK/FAIL.
        if (st.status === 'done') {
            var agg = _computeParallelAggregates(st);
            if (agg.count > 0) {
                panel.appendChild(_renderParallelAggregateTiles(agg));
                panel.appendChild(_renderParallelStepHistogram(agg));
            }
            panel.appendChild(_renderParallelResultToolbar(st));
        }

        return panel;
    }

    // ---- #132 Phase 1 polish — aggregate math + post-run UI ----
    //
    // _computeParallelAggregates(state) → {
    //     count, success, failure,
    //     stats: { min, max, avg, p50, p90, p95, p99 },
    //     statusCounts: { OK: n, NetworkError: n, ... },
    //     perStep: { stepIndex: { label, count, success, failure,
    //                             durations[], statusCounts{} } },
    //     iterations: [{ i, sessionIndex, stepIndex, label, status,
    //                    pass, durationMs }]
    // }
    //
    // Walks every session.results[] entry. Distributed runs project
    // the coordinator's flat result list back onto sessions (see
    // _runDistributedParallel above) so this aggregator sees the same
    // shape regardless of run mode.
    function _computeParallelAggregates(state) {
        var durations = [];
        var statusCounts = {};
        var perStep = {};
        var iterations = [];
        var success = 0;
        var failure = 0;
        var i = 0;
        (state.sessions || []).forEach(function (s) {
            (s.results || []).forEach(function (r) {
                i++;
                var d = r.durationMs || 0;
                var status = r.status != null ? String(r.status) : (r.pass ? 'OK' : 'Error');  // i18n-exempt: status label, carried on the console entry and the run summary
                if (r.pass) success++; else failure++;
                durations.push(d);
                statusCounts[status] = (statusCounts[status] || 0) + 1;
                var key = r.stepIndex != null ? String(r.stepIndex) : '?';
                var slot = perStep[key];
                if (!slot) {
                    slot = perStep[key] = {
                        stepIndex: r.stepIndex != null ? r.stepIndex : -1,
                        label: r.stepLabel || ('step ' + key),
                        count: 0, success: 0, failure: 0,
                        durations: [], statusCounts: {}
                    };
                }
                slot.count++;
                if (r.pass) slot.success++; else slot.failure++;
                slot.durations.push(d);
                slot.statusCounts[status] = (slot.statusCounts[status] || 0) + 1;
                iterations.push({
                    i: i, sessionIndex: s.index, stepIndex: r.stepIndex,
                    label: r.stepLabel || '', status: status,
                    pass: !!r.pass, durationMs: d
                });
            });
        });
        var sorted = durations.slice().sort(function (a, b) { return a - b; });
        return {
            count: sorted.length,
            success: success,
            failure: failure,
            stats: _parallelStatsFromSorted(sorted),
            statusCounts: statusCounts,
            perStep: perStep,
            durations: sorted,
            iterations: iterations
        };
    }

    function _parallelPercentile(sorted, p) {
        if (!sorted || sorted.length === 0) return 0;
        var idx = Math.ceil((p / 100) * sorted.length) - 1;
        return sorted[Math.max(0, Math.min(idx, sorted.length - 1))];
    }

    function _parallelStatsFromSorted(sorted) {
        if (!sorted || sorted.length === 0) {
            return { min: 0, max: 0, avg: 0, p50: 0, p90: 0, p95: 0, p99: 0 };
        }
        var sum = 0;
        for (var i = 0; i < sorted.length; i++) sum += sorted[i];
        return {
            min: sorted[0],
            max: sorted[sorted.length - 1],
            avg: sum / sorted.length,
            p50: _parallelPercentile(sorted, 50),
            p90: _parallelPercentile(sorted, 90),
            p95: _parallelPercentile(sorted, 95),
            p99: _parallelPercentile(sorted, 99)
        };
    }

    function _formatParallelMs(v) {
        if (v == null) return '—';
        if (v >= 1000) return (v / 1000).toFixed(2) + ' s';
        if (v >= 100) return Math.round(v) + ' ms';
        return Math.round(v * 10) / 10 + ' ms';
    }

    function _renderParallelAggregateTiles(agg) {
        var s = agg.stats;
        var row = el('div', { className: 'bowire-parallel-agg-row' });
        function tile(label, value, klass) {
            return el('div', { className: 'bowire-parallel-agg-tile' + (klass ? ' ' + klass : '') },
                el('span', { className: 'bowire-parallel-agg-label', textContent: label }),
                el('span', { className: 'bowire-parallel-agg-value', textContent: value })
            );
        }
        row.appendChild(tile('p50', _formatParallelMs(s.p50)));
        row.appendChild(tile('p90', _formatParallelMs(s.p90)));
        row.appendChild(tile('p95', _formatParallelMs(s.p95)));
        row.appendChild(tile('p99', _formatParallelMs(s.p99), 'tight'));
        row.appendChild(tile('min', _formatParallelMs(s.min)));
        row.appendChild(tile('max', _formatParallelMs(s.max)));
        row.appendChild(tile('avg', _formatParallelMs(s.avg)));
        row.appendChild(tile('n', String(agg.count)));
        return row;
    }

    function _renderParallelStepHistogram(agg) {
        var section = el('div', { className: 'bowire-parallel-histogram' });
        section.appendChild(el('div', { className: 'bowire-parallel-histogram-title',
            textContent: t('parallel.histogramTitle') }));

        var stepKeys = Object.keys(agg.perStep)
            .sort(function (a, b) { return agg.perStep[a].stepIndex - agg.perStep[b].stepIndex; });
        if (stepKeys.length === 0) {
            section.appendChild(el('div', { className: 'bowire-parallel-histogram-empty',
                textContent: t('parallel.histogramEmpty') }));
            return section;
        }

        var table = el('table', { className: 'bowire-parallel-histogram-table' });
        var thead = el('thead', null,
            el('tr', null,
                el('th', { textContent: t('parallel.colStep') }),
                el('th', { textContent: 'n' }),
                el('th', { textContent: 'success' }),
                el('th', { textContent: 'failure' }),
                el('th', { textContent: 'p50' }),
                el('th', { textContent: 'p95' }),
                el('th', { textContent: 'p99' }),
                el('th', { textContent: t('parallel.colStatusMix') })
            )
        );
        table.appendChild(thead);
        var tbody = el('tbody');
        stepKeys.forEach(function (k) {
            var slot = agg.perStep[k];
            var sorted = slot.durations.slice().sort(function (a, b) { return a - b; });
            var stats = _parallelStatsFromSorted(sorted);
            // status-mix bar — proportional segments of success / failure
            // / abort buckets. Same 3-bucket logic the per-step row uses
            // so the bar matches the count columns visually.
            var bar = el('span', { className: 'bowire-parallel-histogram-bar' });
            var passPct = slot.count > 0 ? Math.round(100 * slot.success / slot.count) : 0;
            var failPct = slot.count > 0 ? Math.round(100 * slot.failure / slot.count) : 0;
            if (passPct > 0) {
                bar.appendChild(el('span', { className: 'bowire-parallel-histogram-bar-pass',
                    style: 'width:' + passPct + '%', title: slot.success + ' success' }));
            }
            if (failPct > 0) {
                bar.appendChild(el('span', { className: 'bowire-parallel-histogram-bar-fail',
                    style: 'width:' + failPct + '%', title: slot.failure + ' failure' }));
            }
            var statusMix = Object.keys(slot.statusCounts).sort().map(function (sk) {
                return sk + '=' + slot.statusCounts[sk];
            }).join(' · ');
            tbody.appendChild(el('tr', null,
                el('td', { className: 'bowire-parallel-histogram-step', title: slot.label,
                    textContent: slot.label }),
                el('td', { textContent: String(slot.count) }),
                el('td', { className: 'bowire-parallel-histogram-pass',
                    textContent: String(slot.success) }),
                el('td', { className: 'bowire-parallel-histogram-fail',
                    textContent: String(slot.failure) }),
                el('td', { textContent: _formatParallelMs(stats.p50) }),
                el('td', { textContent: _formatParallelMs(stats.p95) }),
                el('td', { textContent: _formatParallelMs(stats.p99) }),
                el('td', { className: 'bowire-parallel-histogram-mix' },
                    bar,
                    el('span', { className: 'bowire-parallel-histogram-mix-text',
                        textContent: statusMix })
                )
            ));
        });
        table.appendChild(tbody);
        section.appendChild(table);
        return section;
    }

    // Save-to-Benchmarks + Export toolbar. Routes through the
    // benchmarks rail's exporters (#234) so CSV / k6-summary / OTLP
    // for a parallel run is byte-identical to the same export off a
    // regular benchmark envelope — operators only learn one format
    // shape across both runners.
    function _renderParallelResultToolbar(state) {
        var bar = el('div', { className: 'bowire-parallel-toolbar' });

        // Save to Benchmarks — lands a fresh benchmark spec keyed on
        // (kind, sourceId, ranAt) so a parallel run is replayable +
        // diff-able alongside regular benchmark history. Subsequent
        // runs against the same source land additional `runs[]`
        // entries on the same spec (history cap honoured by the
        // existing #233 ring).
        bar.appendChild(el('button', {
            className: 'bowire-recording-action-btn',
            title: t('parallel.saveToBenchmarksTitle'),
            onClick: function () { _saveParallelRunToBenchmarks(state); }
        },
            el('span', { innerHTML: typeof svgIcon === 'function' ? svgIcon('lightning') : '' }),
            el('span', { textContent: t('parallel.saveToBenchmarks') })
        ));

        // Export — same three formats as #234, accessed off the
        // benchmarks rail. We build a transient spec.lastRun shape,
        // call the exporter, and pipe the bytes through a download
        // anchor; no benchmark spec is created when the operator
        // just wants the file.
        ['csv', 'k6-summary', 'otlp'].forEach(function (fmt) {
            var label = fmt === 'csv' ? 'CSV'
                : fmt === 'k6-summary' ? 'k6-summary' : 'OTLP';
            bar.appendChild(el('button', {
                className: 'bowire-recording-action-btn',
                title: t('parallel.exportAs', { format: label }),
                onClick: function () { _exportParallelRun(state, fmt); }
            },
                el('span', { innerHTML: typeof svgIcon === 'function' ? svgIcon('download') : '' }),
                el('span', { textContent: label })
            ));
        });

        return bar;
    }

    // Project the parallel-sessions state into the same shape
    // exportRunAsCsv / exportRunAsK6Summary / exportRunAsOtlpJson
    // consume from benchmarks.js (spec.lastRun.{stats, statusCounts,
    // targetStats, iterations, durations, total, success, failure,
    // startTimeMs, endTimeMs, ranAt, ranAtWallClock}). One projection
    // keeps the three exporters DRY — and any new exporter the
    // benchmarks rail adds (Grafana, Datadog) automatically picks up
    // parallel-sessions runs.
    function _parallelStateToBenchmarkSpec(state) {
        var agg = _computeParallelAggregates(state);
        var startWall = state.startedAt || Date.now();
        var endWall = startWall + Math.round(state.durationMs || 0);
        var totalSeconds = (state.durationMs || 0) / 1000;
        // Per-step rollup → benchmark targetStats shape.
        var targetStats = {};
        Object.keys(agg.perStep).forEach(function (k) {
            var slot = agg.perStep[k];
            var sorted = slot.durations.slice().sort(function (a, b) { return a - b; });
            targetStats['step_' + k] = {
                key: 'step_' + k,
                label: slot.label,
                count: slot.count,
                errors: slot.failure,
                durations: sorted,
                statusCounts: Object.assign({}, slot.statusCounts)
            };
        });
        var iterationsForExport = agg.iterations.map(function (it) {
            return {
                i: it.i,
                target: it.label,
                targetKey: 'step_' + (it.stepIndex != null ? it.stepIndex : '?'),
                durationMs: it.durationMs,
                status: it.status,
                pass: !!it.pass,
                ranAt: startWall
            };
        });
        var stats = Object.assign({}, agg.stats, {
            count: agg.count,
            totalSeconds: totalSeconds,
            throughput: totalSeconds > 0 ? agg.count / totalSeconds : 0
        });
        var lastRun = {
            ranAt: startWall,
            ranAtWallClock: startWall,
            durations: agg.durations,
            statusCounts: agg.statusCounts,
            iterationTargets: [],
            success: agg.success,
            failure: agg.failure,
            total: agg.count,
            startTimeMs: startWall,
            endTimeMs: endWall,
            cancelled: false,
            stats: stats,
            iterations: iterationsForExport,
            targetStats: targetStats,
            // Parallel-sessions marker — lets the Benchmarks pane label
            // the run distinctly from a "regular" envelope iteration.
            parallelSessions: {
                kind: state.kind,
                sourceId: state.sourceId,
                sourceName: state.sourceName,
                sessionCount: state.sessionCount,
                distributed: !!state.distributed,
                hosts: Array.isArray(state.hosts) ? state.hosts.slice() : null,
                // #313 — what each executor did, a refusal included
                // ("refused: requireSignedExecutor …"), so the history shows
                // why a run had fewer hosts than it asked for.
                hostSummaries: Array.isArray(state.hostSummaries)
                    ? state.hostSummaries.map(function (h) { return Object.assign({}, h); })
                    : null
            }
        };
        return {
            id: 'parallel_' + (state.kind || 'src') + '_' + (state.sourceId || 'unknown'),
            name: 'Parallel: ' + (state.sourceName || state.kind || 'sessions'),
            kind: 'parallel',
            mode: 'parallel',
            sourceKind: state.kind,
            sourceId: state.sourceId,
            // Synthetic single envelope target — the run already happened,
            // so the spec exists for replay + diff bookkeeping only.
            targets: [{
                type: state.kind === 'collection' ? 'collection-ref'
                    : state.kind === 'recording' ? 'recording-ref' : 'method',
                collectionId: state.kind === 'collection' ? state.sourceId : undefined,
                recordingId: state.kind === 'recording' ? state.sourceId : undefined,
                label: state.sourceName
            }],
            phases: [{
                vus: state.sessionCount || 1,
                totalIterations: agg.count,
                durationMs: null,
                rampToVus: null,
                arrivalRate: null
            }],
            lastRun: lastRun,
            runs: [lastRun],
            createdAt: startWall
        };
    }

    function _saveParallelRunToBenchmarks(state) {
        var transient = _parallelStateToBenchmarkSpec(state);
        if (typeof loadBenchmarks === 'function') {
            try { loadBenchmarks(); } catch { /* ignore — list is empty */ }
        }
        if (typeof benchmarksList === 'undefined' || !Array.isArray(benchmarksList)) {
            toast(t('parallel.noBenchmarksRail'), 'error');
            return;
        }
        // Stable key — every parallel-sessions run on the SAME source
        // lands additional history entries on the SAME spec so the
        // diff banner (#233 prev-run delta) just works on the second
        // run onwards. Cross-source runs get their own spec.
        var existing = benchmarksList.find(function (s) { return s.id === transient.id; });
        if (existing) {
            existing.lastRun = transient.lastRun;
            if (!Array.isArray(existing.runs)) existing.runs = [];
            existing.runs.push(transient.lastRun);
            var cap = (typeof _benchmarkHistoryCap === 'function') ? _benchmarkHistoryCap() : 5;
            if (existing.runs.length > cap) {
                existing.runs.splice(0, existing.runs.length - cap);
            }
            existing.sourceKind = transient.sourceKind;
            existing.sourceId = transient.sourceId;
        } else {
            benchmarksList.push(transient);
        }
        if (typeof persistBenchmarks === 'function') persistBenchmarks();
        var savedId = (existing && existing.id) || transient.id;
        if (typeof benchmarksSelectedId !== 'undefined') {
            benchmarksSelectedId = savedId;
        }
        toast(t('parallel.savedToBenchmarks'),
            'success', {
                action: {
                    label: t('parallel.openBenchmarks'),
                    onClick: function () {
                        railMode = 'benchmarks';
                        try { localStorage.setItem('bowire_rail_mode', 'benchmarks'); }
                        catch { /* ignore */ }
                        if (typeof benchmarksSelectedId !== 'undefined') {
                            benchmarksSelectedId = savedId;
                        }
                        render();
                    }
                }
            });
        render();
    }

    function _exportParallelRun(state, format) {
        var spec = _parallelStateToBenchmarkSpec(state);
        var stem = ((state.sourceName || 'parallel') + '_'
            + (state.sessionCount || 1) + 'x_' + Date.now())
            .replace(/[^\w\-]+/g, '_');
        var content;
        var mime;
        var ext;
        if (format === 'csv') {
            if (typeof exportRunAsCsv !== 'function') {
                toast(t('parallel.exporterMissing', { format: 'CSV' }), 'error');
                return;
            }
            content = exportRunAsCsv(spec, 'per-method');
            mime = 'text/csv;charset=utf-8'; ext = '.results.csv';
        } else if (format === 'k6-summary') {
            if (typeof exportRunAsK6Summary !== 'function') {
                toast(t('parallel.exporterMissing', { format: 'k6' }), 'error');
                return;
            }
            content = JSON.stringify(exportRunAsK6Summary(spec), null, 2);
            mime = 'application/json'; ext = '.k6-summary.json';
        } else if (format === 'otlp') {
            if (typeof exportRunAsOtlpJson !== 'function') {
                toast(t('parallel.exporterMissing', { format: 'OTLP' }), 'error');
                return;
            }
            content = JSON.stringify(exportRunAsOtlpJson(spec), null, 2);
            mime = 'application/json'; ext = '.otlp.json';
        } else {
            return;
        }
        var blob = new Blob([content], { type: mime });
        var a = document.createElement('a');
        a.href = URL.createObjectURL(blob);
        a.download = stem + ext;
        a.click();
        URL.revokeObjectURL(a.href);
        toast(t('parallel.exported', { format: format.toUpperCase() }), 'success');
    }

    // Compact host label for the per-session tile — strip scheme and
    // trailing slashes so a 60-char URL doesn't blow out the tile
    // width. The full URL stays in the tile's title attribute so the
    // operator can still hover to see it.
    function _shortHost(url) {
        if (!url) return '';
        var s = String(url).replace(/^https?:\/\//, '').replace(/\/+$/, '');
        return s.length > 28 ? s.slice(0, 26) + '…' : s;
    }

    // ---- Collection Runner ----
    // Executes all items in a collection sequentially against the
    // current environment. Variable substitution runs per-item via
    // substituteVars, so ${baseUrl}, ${token}, etc. resolve fresh.
    // Response chaining carries ${response.X} values forward between
    // items (the last response's JSON feeds the next item's
    // substitution context).

    // #675 — with a data set attached (the DataSets package's datasets.js,
    // bowireCollectionDataSet), the items run once per row: the row's values
    // shadow the environment through bowireRunIteration (history-env.js),
    // and every iteration's outcome is kept for the per-row results table.
    async function runCollection(id) {
        var col = collectionsList.find(function (c) { return c.id === id; });
        if (!col || col.items.length === 0) return;

        var dataSet = (typeof bowireCollectionDataSet === 'function') ? bowireCollectionDataSet(id) : null;
        var rows = dataSet ? dataSet.rows : [null];

        collectionRunState = {
            collectionId: id,
            stepIndex: -1,
            status: 'running',
            results: [],
            iterations: dataSet ? [] : null,
            iterationIndex: 0,
            iterationCount: rows.length,
            dataSetName: dataSet ? dataSet.fileName : null,
            stoppedEarly: false
        };
        render();

        try {
            for (var r = 0; r < rows.length; r++) {
                var row = rows[r];
                bowireRunIteration = {
                    iteration: row ? row.iteration : 1,
                    count: rows.length,
                    vars: row ? (row.values || {}) : {}
                };
                collectionRunState.iterationIndex = r + 1;
                collectionRunState.results = [];

                for (var i = 0; i < col.items.length; i++) {
                    collectionRunState.stepIndex = i;
                    render();

                    var item = col.items[i];
                    try {
                        var result = await runCollectionItem(item, { collectionVars: _collectionVars(col) });
                        collectionRunState.results.push({
                            itemId: item.id,
                            pass: result.pass,
                            status: result.status,
                            durationMs: result.durationMs,
                            response: result.response,
                            error: result.error
                        });
                        // Capture response for chaining
                        if (result.response) captureResponse(result.response);
                    } catch (e) {
                        collectionRunState.results.push({
                            itemId: item.id,
                            pass: false,
                            status: 'NetworkError',  // i18n-exempt: status label, carried on the console entry and the run summary
                            error: e.message
                        });
                    }
                    render();
                }

                if (dataSet) {
                    var failed = collectionRunState.results.filter(function (x) { return !x.pass; });
                    collectionRunState.iterations.push({
                        iteration: row.iteration,
                        source: dataSet.fileName + ' ' + (dataSet.format === 'json' ? t('collections.dataItem', { n: row.sourceLine }) : t('collections.dataLine', { n: row.sourceLine })),
                        pass: failed.length === 0,
                        failed: failed.map(function (x) {
                            var it = col.items.find(function (c) { return c.id === x.itemId; });
                            return { name: it ? (it.name || ((it.service || '') + ' / ' + (it.method || ''))) : x.itemId, status: x.status, error: x.error };
                        })
                    });
                    if (failed.length > 0 && dataSet.failFast && r < rows.length - 1) {
                        collectionRunState.stoppedEarly = true;
                        break;
                    }
                }
            }
        } finally {
            bowireRunIteration = null;
        }

        collectionRunState.status = 'done';
        render();
    }

    // One line per iteration: its row, pass / fail, and which items failed how.
    function renderCollectionIterations(state) {
        var box = el('div', { className: 'bowire-collection-iterations' });
        var passedRows = state.iterations.filter(function (x) { return x.pass; }).length;
        var summary = t('collections.rowsPassed', { passed: passedRows, total: state.iterations.length });
        if (state.stoppedEarly) summary += ' · ' + t('collections.stoppedEarly', { n: state.iterations.length, count: state.iterationCount });
        box.appendChild(el('div', { className: 'bowire-collection-iterations-summary', textContent: summary }));
        var list = el('ol', { className: 'bowire-collection-iterations-list' });
        for (var i = 0; i < state.iterations.length; i++) {
            var it = state.iterations[i];
            var row = el('li', { className: 'bowire-collection-iteration' + (it.pass ? ' pass' : ' fail') },
                el('span', { className: 'bowire-recording-step-status' + (it.pass ? ' pass' : ' fail'), textContent: it.pass ? 'PASS' : 'FAIL' }),
                el('span', { className: 'bowire-collection-iteration-label', textContent: t('collections.iterationLabel', { n: it.iteration, source: it.source }) }));
            if (!it.pass) {
                row.appendChild(el('span', { className: 'bowire-collection-iteration-failed',
                    textContent: it.failed.map(function (f) { return f.name + ' (' + (f.status || '') + ')'; }).join(', ') }));
            }
            list.appendChild(row);
        }
        box.appendChild(list);
        return box;
    }

    // #1111 — ctx.vars.collection: the values a collection's scripts keep,
    // stored with the collection in the workspace store. The scripts change
    // the object in place; it is saved after each item that has a script.
    function _collectionVars(col) {
        if (!col) return {};
        if (!col.vars || typeof col.vars !== 'object') col.vars = {};
        return col.vars;
    }

    function runCollectionItem(item, opts) {
        // Optional opts.capturedBag — per-session captured-vars bag
        // the item's pre/post-scripts share (#132 parallel sessions);
        // without one, the workbench's own bag, as a tab uses (#1060).
        var capturedBag = opts && opts.capturedBag ? opts.capturedBag : null;
        if (!capturedBag && typeof window !== 'undefined') {
            window.__bowire_captured = window.__bowire_captured || {};
            capturedBag = window.__bowire_captured;
        }
        capturedBag = capturedBag || {};
        // Only unary items can be replayed — streaming would need
        // the SSE endpoint and is skipped (same as recording replay).
        if (item.methodType && item.methodType !== 'Unary') {
            return Promise.resolve({
                pass: false,
                status: 'Skipped (' + item.methodType + ')',  // i18n-exempt: status label, carried on the console entry and the run summary
                durationMs: 0,
                error: 'Only Unary methods are executed; streaming methods are skipped.'
            });
        }

        var messages = (item.messages && item.messages.length > 0)
            ? item.messages
            : [item.body || '{}'];

        var substituted = messages.map(function (m) { return substituteVars(m); });
        var meta = item.metadata
            ? Object.fromEntries(Object.entries(item.metadata).map(function (kv) {
                return [kv[0], substituteVars(String(kv[1]))];
            }))
            : null;

        // #252 — resolve the SCHEMA url (where the item was saved against)
        // at execute time. For urlMode='source' the snapshot's serverUrl is a
        // HINT re-checked against the live workspace Source list so a rename /
        // retire propagates (resolveSourceUrl, invocation-url.js — the shared
        // drift helper). 'inline'/unset uses the self-contained url as-is.
        var schemaUrl;
        if (item.urlMode === 'source') {
            schemaUrl = resolveSourceUrl(item.serverUrl, 'collection item');  // i18n-exempt: a label in a developer console warning
        } else {
            schemaUrl = item.serverUrl || (serverUrls.length > 0 ? serverUrls[0] : '');
        }
        // #253 — the invocation url may override the schema url per item
        // (same-as-schema default reproduces #252's behaviour).
        var serverUrl = resolveItemInvocationUrl(item, schemaUrl);
        var body = {
            service: item.service,
            method: item.method,
            messages: substituted,
            metadata: meta,
            protocol: item.protocol || undefined
        };

        // #253 — substitute {{vars}} in the resolved URL, matching the live
        // invoke path (serverUrlParam does this) so an inline override or a
        // Source URL containing {{baseUrl}} replays against the real host,
        // not the literal template.
        var sentUrl = (serverUrl && typeof substituteVars === 'function') ? substituteVars(serverUrl) : serverUrl;

        // #1060 — the item's pre-request script, as its tab runs it: it
        // sees the request about to go out and may change it; a failure
        // stops the item before the call.
        var preSource = item.preScript && String(item.preScript).trim() ? item.preScript : '';
        var postSource = item.postScript && String(item.postScript).trim() ? item.postScript : '';
        // #1062 — an item with a script waits for the sandbox once, then runs.
        if ((preSource || postSource) && !_scriptSandbox && !(opts && opts.__sandboxAwaited)) {
            return ensureScriptSandbox().then(function () {
                return runCollectionItem(item, Object.assign({}, opts || {}, { capturedBag: capturedBag, __sandboxAwaited: true }));
            });
        }
        var shape = (preSource || postSource) ? detectScriptProtocolShape(item.protocol, item.protocol) : 'rest';
        var scriptRequest = {
            body: substituted[0] || '{}',
            headers: Object.assign({}, meta || {}),
            query: {},
            method: item.httpMethod || item.method || '',
            url: sentUrl || ''
        };
        // #1111 — the request scope lives from this item's pre-request to its
        // post-response script; the collection scope is the collection's.
        var requestVars = {};
        var collectionVars = (opts && opts.collectionVars) || {};
        var hasScript = !!(preSource || postSource);
        var preRun = preSource
            ? runSandboxedPreScript({
                source: preSource,
                protocolShape: shape,
                service: item.service,
                method: item.method,
                request: scriptRequest,
                env: (typeof getMergedVars === 'function') ? getMergedVars() : {},
                captured: capturedBag,
                requestVars: requestVars,
                collectionVars: collectionVars,
                onEnvSet: writeScriptEnvVar
            })
            : Promise.resolve(null);

        return preRun.then(function (pre) {
        if (pre && !pre.ok) {
            if (hasScript && typeof persistCollections === 'function') persistCollections();
            return {
                pass: false,
                status: 'ScriptError',  // i18n-exempt: status label, carried on the console entry and the run summary
                durationMs: 0,
                error: t('execute.script.preError', { reason: pre.error })
            };
        }
        if (pre) {
            substituted[0] = scriptRequest.body;
            body.messages = substituted;
            body.metadata = scriptRequest.headers;
            sentUrl = _withQuery(scriptRequest.url, scriptRequest.query);
            // #1176 — a gRPC script's ctx.deadline.setSeconds, as the call's deadline.
            var scriptDeadline = bowireScriptDeadline(scriptRequest, body.deadline);
            if (scriptDeadline) body.deadline = scriptDeadline;
        }

        body.serverUrl = sentUrl || '';
        return bowireInvoke(body).then(function (json) {
            return { json: json, failure: null };
        }, function (err) {
            if (!(err instanceof BowireCallError)) throw err;
            return { json: { status: 'Error', durationMs: 0, response: null, metadata: {} }, failure: err.message };  // i18n-exempt: status label, carried on the run summary
        }).then(function (outcome) {
            var json = outcome.json;
            // #943 — the invoke rpc answers a failed call (discovery,
            // connection, plugin error) with status "Error" and the
            // reason in metadata.error; that is a failure too.
            var invokeError = (json.metadata && json.metadata.error) || null;
            var ok = !outcome.failure && json.status !== 'Error' && !invokeError;  // i18n-exempt: the status value the invoke rpc reports, not prose
            var result = {
                pass: ok,
                status: json.status || (ok ? 'OK' : 'Error'),  // i18n-exempt: status label, carried on the console entry and the run summary
                durationMs: json.durationMs || 0,
                response: json.response,
                error: outcome.failure || invokeError || null
            };
            // #1060 — the post-response script reads what came back;
            // its failure fails the item, as a failed assertion would.
            if (ok && postSource) {
                var parsed = json.response;
                try { parsed = JSON.parse(json.response); } catch (_) { /* not JSON: the script gets the text */ }
                return runSandboxedPostScript({
                    source: postSource,
                    protocolShape: shape,
                    service: item.service,
                    method: item.method,
                    request: scriptRequest,
                    response: {
                        body: parsed,
                        status: json.status || null,
                        durationMs: json.durationMs || 0,
                        headers: json.metadata || {}
                    },
                    env: (typeof getMergedVars === 'function') ? getMergedVars() : {},
                    captured: capturedBag,
                    requestVars: requestVars,
                    collectionVars: collectionVars,
                    onEnvSet: writeScriptEnvVar
                }).then(function (post) {
                    if (!post.ok) {
                        result.pass = false;
                        result.error = t('execute.script.postError', { reason: post.error });
                    }
                    if (typeof persistCollections === 'function') persistCollections();
                    return result;
                });
            }
            if (hasScript && typeof persistCollections === 'function') persistCollections();
            return result;
        });
        });
    }

    // A pre-request script's ctx.request.query entries, on the URL the
    // call goes to.
    function _withQuery(url, query) {
        var keys = Object.keys(query || {});
        if (!url || keys.length === 0) return url;
        var pairs = keys.map(function (k) { return encodeURIComponent(k) + '=' + encodeURIComponent(query[k]); });
        return url + (url.indexOf('?') >= 0 ? '&' : '?') + pairs.join('&');
    }

    // ---- Collection Manager ----
    // renderCollectionManager modal retired in #133 Phase 3.
    // Standalone Collections rail retired in v2.1 (#295) — every
    // entry path jumps to railMode = 'compose' and opens the Compose
    // side panel; the Workspaces-rail collection-detail leaf renders
    // renderCollectionDetail (below) directly.

    function renderCollectionDetail(col) {
        var pane = el('div', { className: 'bowire-recording-detail' });

        // Header
        var header = el('div', { className: 'bowire-recording-detail-header' });
        header.appendChild(el('input', {
            id: 'bowire-collection-name-input',
            type: 'text',
            className: 'bowire-recording-name-input',
            value: col.name,
            onChange: function (e) {
                col.name = e.target.value;
                persistCollections();
            }
        }));
        pane.appendChild(header);

        // Toolbar
        var toolbar = el('div', { className: 'bowire-recording-toolbar' });
        var isRunning = collectionRunState
            && collectionRunState.collectionId === col.id
            && collectionRunState.status === 'running';

        toolbar.appendChild(el('button', {
            className: 'bowire-recording-action-btn',
            disabled: isRunning || col.items.length === 0,
            title: t('collections.runAllTitle'),
            onClick: function () { runCollection(col.id); }
        },
            el('span', { innerHTML: svgIcon('play') }),
            el('span', { textContent: isRunning && collectionRunState.iterations
                ? t('collections.runningRow', { n: collectionRunState.iterationIndex, count: collectionRunState.iterationCount })
                : t(isRunning ? 'collections.running' : 'collections.runAll') })
        ));

        // #675 — "Data file…" and the attached data set's chip, from the
        // DataSets package when it is installed.
        if (typeof bowireDataSetToolbarItems === 'function') {
            var dataItems = bowireDataSetToolbarItems(col, isRunning);
            for (var di = 0; di < dataItems.length; di++) toolbar.appendChild(dataItems[di]);
        }

        // #132 minimal \u2014 fire N parallel sessions of this collection.
        // Each session runs the items sequentially in its own context.
        // No per-session env policy yet (single shared env); phase 2
        // adds per-session env slot, stagger, failure policy.
        toolbar.appendChild(el('button', {
            className: 'bowire-recording-action-btn',
            disabled: col.items.length === 0,
            title: t('collections.parallelTitle'),
            onClick: function () { _promptAndRunParallel('collection', col.id, col.name); }
        },
            el('span', { innerHTML: svgIcon('repeat') }),
            el('span', { textContent: t('parallel.panelTitle') })
        ));

        // #131 Phase 3 \u2014 "Benchmark" now opens an Add-to-envelope
        // picker. The operator can drop this collection into an
        // existing envelope or spawn a new one seeded with the
        // collection as its first target.
        if (typeof addTargetToEnvelopePicker === 'function') {
            toolbar.appendChild(el('button', {
                className: 'bowire-recording-action-btn',
                disabled: col.items.length === 0,
                title: t('collections.benchmarkTitle'),
                onClick: function (e) {
                    addTargetToEnvelopePicker(e.clientX, e.clientY,
                        { type: 'collection-ref', collectionId: col.id, itemIndex: null },
                        { name: 'Benchmark: ' + (col.name || 'collection') }
                    );
                }
            },
                el('span', { innerHTML: svgIcon('lightning') }),
                el('span', { textContent: t('collections.benchmark') })
            ));
        }

        toolbar.appendChild(el('button', {
            className: 'bowire-recording-action-btn',
            disabled: col.items.length === 0,
            title: t('collections.exportTitle'),
            onClick: function () {
                var blob = new Blob([JSON.stringify(col, null, 2)], { type: 'application/json' });
                var a = document.createElement('a');
                a.href = URL.createObjectURL(blob);
                a.download = (col.name || 'collection').replace(/[^a-zA-Z0-9._-]/g, '_') + '.bwc';
                a.click();
                URL.revokeObjectURL(a.href);
            }
        },
            el('span', { innerHTML: svgIcon('download') }),
            el('span', { textContent: t('collections.export') })
        ));

        // Import Postman Collection
        toolbar.appendChild(el('button', {
            className: 'bowire-recording-action-btn',
            title: t('collections.importTitle'),
            onClick: function () {
                var input = document.createElement('input');
                input.type = 'file';
                input.accept = '.json,application/json';
                input.onchange = async function () {
                    if (!input.files || !input.files[0]) return;
                    try {
                        var text = await input.files[0].text();
                        var imported = importPostmanCollection(text);
                        if (imported) {
                            toast(t('collections.imported', {
                                name: imported.name, count: imported.items.length
                            }), 'success');
                            collectionManagerSelectedId = imported.id;
                            render();
                        }
                    } catch (e) {
                        toast(t('collections.importFailed', { reason: e.message }), 'error');
                    }
                };
                input.click();
            }
        },
            el('span', { innerHTML: svgIcon('upload') }),
            el('span', { textContent: t('collections.import') })
        ));

        // #673 / #674 — Insomnia, Bruno and .http in, .http out. Rendered
        // by the Interop package's fragment when it is installed.
        if (typeof bowireInteropToolbarButtons === 'function') {
            var interopButtons = bowireInteropToolbarButtons(col);
            for (var ib = 0; ib < interopButtons.length; ib++) toolbar.appendChild(interopButtons[ib]);
        }

        toolbar.appendChild(el('button', {
            className: 'bowire-recording-action-btn bowire-recording-action-danger',
            title: t('collections.deleteTitle'),
            onClick: function () {
                bowireConfirm(t('collections.deleteConfirm', { name: col.name }), function () {
                    var backup = JSON.parse(JSON.stringify(col));
                    deleteCollection(col.id);
                    render();
                    toast(t('collections.deleted', { name: backup.name || t('collections.unnamed') }), 'info', {
                        undo: function () { collectionsList.push(backup); persistCollections(); render(); },
                        logAction: { kind: 'collection-delete',
                            titleKey: 'actionLog.collectionDeleted',
                            titleParams: { name: backup.name || t('collections.unnamed') } }
                    });
                }, { title: t('collections.deleteHeading'), danger: true, confirmText: t('common.delete') });
            }
        },
            el('span', { innerHTML: svgIcon('trash') }),
            el('span', { textContent: t('common.delete') })
        ));

        pane.appendChild(toolbar);

        // #132 — per-session tiles for an in-flight (or just-finished)
        // parallel-sessions run on THIS collection. Returns null when
        // there's no run targeting this source; cheap when present.
        var parallelPanel = renderParallelSessionsPanel('collection', col.id);
        if (parallelPanel) pane.appendChild(parallelPanel);

        // Item list
        var stepsPane = el('div', { className: 'bowire-recording-steps' });
        if (col.items.length === 0) {
            stepsPane.appendChild(el('div', { className: 'bowire-recording-empty',
                textContent: t('collections.noItems') }));
        } else {
            for (var i = 0; i < col.items.length; i++) {
                (function (item, idx) {
                    var runResult = null;
                    if (collectionRunState && collectionRunState.collectionId === col.id) {
                        runResult = collectionRunState.results.find(function (r) { return r.itemId === item.id; });
                    }

                    var statusBadge = el('span', {
                        className: 'bowire-recording-step-status'
                            + (runResult ? (runResult.pass ? ' pass' : ' fail') : ''),
                        textContent: runResult ? (runResult.pass ? 'PASS' : 'FAIL') : ''
                    });

                    var label = el('div', { className: 'bowire-recording-step-label' },
                        el('span', { className: 'bowire-recording-step-index', textContent: String(idx + 1) + '.' }),
                        el('span', { className: 'bowire-recording-step-protocol', textContent: item.protocol || 'grpc' }),
                        el('span', { className: 'bowire-recording-step-method',
                            textContent: (item.service || '') + ' / ' + (item.method || '') }),
                        statusBadge,
                        runResult && runResult.durationMs
                            ? el('span', { className: 'bowire-recording-step-duration',
                                textContent: runResult.durationMs + 'ms' })
                            : null
                    );

                    var deleteBtn = el('button', {
                        className: 'bowire-recording-step-delete',
                        innerHTML: svgIcon('trash'),
                        title: t('collections.removeItem'),
                        'aria-label': t('collections.removeItem'),
                        onClick: function (e) {
                            e.stopPropagation();
                            removeFromCollection(col.id, item.id);
                            render();
                        }
                    });

                    stepsPane.appendChild(el('div', { className: 'bowire-recording-step' }, label, deleteBtn));
                })(col.items[i], i);
            }
        }

        // #675 — per-row results of a data-driven run, as the rows come in.
        if (collectionRunState && collectionRunState.collectionId === col.id && collectionRunState.iterations) {
            stepsPane.appendChild(renderCollectionIterations(collectionRunState));
        }

        // Run results summary
        if (collectionRunState && collectionRunState.collectionId === col.id && !collectionRunState.iterations
            && collectionRunState.status === 'done' && collectionRunState.results.length > 0) {
            var passed = collectionRunState.results.filter(function (r) { return r.pass; }).length;
            var total = collectionRunState.results.length;
            stepsPane.appendChild(el('div', {
                className: 'bowire-recording-empty',
                style: 'border-top: 1px solid var(--bowire-border); margin-top: 8px; padding-top: 8px',
                textContent: passed + ' / ' + total + ' passed'
            }));
        }

        pane.appendChild(stepsPane);
        return pane;
    }

    // ---- "Save to Collection" dropdown ----
    function renderSaveToCollectionDropdown(parentBtn) {
        var existing = document.querySelector('.bowire-save-col-dropdown');
        if (existing) { existing.remove(); return; }

        var dropdown = el('div', { className: 'bowire-save-col-dropdown bowire-dropdown-menu visible' });

        if (collectionsList.length === 0) {
            dropdown.appendChild(el('div', {
                className: 'bowire-dropdown-item',
                textContent: t('collections.newCollection'),
                onClick: function () {
                    var col = createCollection();
                    saveCurrentRequestToCollection(col.id);
                    dropdown.remove();
                }
            }));
        } else {
            for (var i = 0; i < collectionsList.length; i++) {
                (function (col) {
                    dropdown.appendChild(el('div', {
                        className: 'bowire-dropdown-item',
                        textContent: col.name + ' (' + col.items.length + ')',
                        onClick: function () {
                            saveCurrentRequestToCollection(col.id);
                            dropdown.remove();
                        }
                    }));
                })(collectionsList[i]);
            }
            dropdown.appendChild(el('div', { style: 'border-top:1px solid var(--bowire-border);margin:4px 0' }));
            dropdown.appendChild(el('div', {
                className: 'bowire-dropdown-item',
                textContent: t('collections.newCollection'),
                onClick: function () {
                    var col = createCollection();
                    saveCurrentRequestToCollection(col.id);
                    dropdown.remove();
                }
            }));
        }

        parentBtn.parentElement.appendChild(dropdown);
        // Close on next outside click
        setTimeout(function () {
            document.addEventListener('click', function handler() {
                dropdown.remove();
                document.removeEventListener('click', handler);
            }, { once: true });
        }, 0);
    }

    // ---- Postman Collection Import ----
    // Parses a Postman Collection v2.1 JSON file and converts it to a
    // Bowire collection. Maps {{variable}} → ${variable} in URLs,
    // headers, and body. Supports nested folders (flattened).
    function importPostmanCollection(jsonText) {
        var pm = JSON.parse(jsonText);
        if (!pm || !pm.info || !pm.item) {
            throw new Error('Not a valid Postman Collection v2.1 file');
        }

        var col = createCollection(pm.info.name || 'Postman Import');
        var items = flattenPostmanItems(pm.item);

        for (var i = 0; i < items.length; i++) {
            var pmItem = items[i];
            var req = pmItem.request;
            if (!req) continue;

            var httpMethod = (typeof req.method === 'string' ? req.method : 'GET').toUpperCase();
            var url = postmanUrlToString(req.url);
            var body = '';
            if (req.body && req.body.raw) {
                body = convertPostmanVars(req.body.raw);
            }

            var metadata = {};
            if (req.header && Array.isArray(req.header)) {
                for (var hi = 0; hi < req.header.length; hi++) {
                    var hdr = req.header[hi];
                    if (hdr.key && !hdr.disabled) {
                        metadata[hdr.key] = convertPostmanVars(hdr.value || '');
                    }
                }
            }

            addToCollection(col.id, {
                protocol: 'rest',
                service: url,
                method: httpMethod,
                methodType: 'Unary',
                body: body || '{}',
                messages: [body || '{}'],
                metadata: Object.keys(metadata).length > 0 ? metadata : null,
                serverUrl: convertPostmanVars(url)
            });
        }

        return col;
    }

    function flattenPostmanItems(items) {
        var result = [];
        for (var i = 0; i < items.length; i++) {
            if (items[i].item && Array.isArray(items[i].item)) {
                // Folder — recurse
                result = result.concat(flattenPostmanItems(items[i].item));
            } else {
                result.push(items[i]);
            }
        }
        return result;
    }

    function postmanUrlToString(url) {
        if (typeof url === 'string') return convertPostmanVars(url);
        if (url && url.raw) return convertPostmanVars(url.raw);
        return '';
    }

    // Convert Postman {{variable}} syntax to Bowire ${variable}
    function convertPostmanVars(text) {
        if (typeof text !== 'string') return text;
        return text.replace(/\{\{([^}]+)\}\}/g, function (_, name) {
            return '${' + name.trim() + '}';
        });
    }
