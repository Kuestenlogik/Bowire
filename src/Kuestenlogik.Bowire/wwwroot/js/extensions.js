// Copyright 2026 Küstenlogik · Apache-2.0
// ----------------------------------------------------------------------
// Frame-semantics extension framework — JS side (Phase 3).
//
// Implements the contract pinned in
// docs/architecture/frame-semantics-framework.md, "Extension framework"
// section. Built-in widgets (widgets/map.js) AND third-party bundles
// loaded later via /api/ui/extensions/{id}/{bundle} both call
// window.BowireExtensions.register({...}); the routing logic in
// mountWidgetsForMethod(...) picks viewers based on the semantic
// annotations returned by /api/semantics/effective.
//
// The v1.0 ctx surface is deliberately tight (frames$, selection$,
// theme, viewport, host). Anything beyond it is a v1.1+ additive
// concern; widgets that reach for a missing field should fall back
// gracefully. `prefs` (#238) is the first such additive: per-workspace,
// per-extension widget preferences, which a bundle loading outside this
// IIFE cannot otherwise scope for itself.
//
// selection$ — added in Phase 3.1 — is a snapshot stream (not a
// delta stream) of `{ selectedFrameIds }` events bridged from the
// `bowire:frames-selection-changed` custom event the workbench
// dispatches when the user clicks frames in the Streaming-Frames pane.
// "Snapshot" means a viewer doesn't have to accumulate state to know
// what's selected — every yielded value is the complete current
// selection. A widget that joins mid-stream gets the current snapshot
// on its first `await` and stays in sync from there.
// ----------------------------------------------------------------------

    /**
     * Internal registry of extensions, keyed by their primary `kind`. A
     * kind can have multiple registrations — the first one to register
     * is the default; later ones are still callable but won't auto-mount
     * unless the user explicitly picks them.
     */
    var bowireExtensions = {
        byKind: {},          // kind → array of registrations, insertion order
        byId: {},            // id → registration
        builtInIds: {}       // id → true; built-ins win tie-breaks
    };

    /**
     * Tag a registration as built-in. extensions.js runs inside the
     * core IIFE so any register() call from the concat'd bundle counts
     * as built-in. Third-party bundles loaded dynamically later don't
     * see this flag and default to "third-party".
     */
    function bowireMarkBuiltIn(id) {
        if (id) bowireExtensions.builtInIds[id] = true;
    }

    /**
     * Trivial semver compatibility check for the `bowireApi: '1.x'`
     * shape. The contract is intentionally narrow — only `Major.x` or
     * an exact `Major.Minor` string is supported in v1.3. Anything
     * unparseable returns true (we trust the extension author over a
     * brittle parser).
     */
    var BOWIRE_API_MAJOR = 1;
    function bowireIsApiCompatible(range) {
        if (typeof range !== 'string') return true;
        var m = range.match(/^(\d+)\.(x|\d+)/);
        if (!m) return true;
        return parseInt(m[1], 10) === BOWIRE_API_MAJOR;
    }

    /**
     * Validate the registration shape — fast-fail with a console
     * warning if a required field is missing rather than letting the
     * extension half-mount and produce confusing failures downstream.
     *
     * Phase 3.2 adds the per-block `selectionMode` capability — a
     * `'single' | 'multi'` flag declared at registration time. Unknown
     * values don't silently coerce: the offending block is dropped
     * from the registration with a `console.warn`, so a typo'd
     * `selectionMode: 'multiple'` produces a loud failure instead of a
     * widget that quietly never sees the selection stream's deltas.
     * Default is `'single'` when omitted — safe for new widget authors
     * who haven't thought about multi-select yet.
     */
    function bowireValidateRegistration(reg) {
        if (!reg || typeof reg !== 'object') {
            throw new Error('BowireExtensions.register: payload must be an object');
        }
        if (typeof reg.id !== 'string' || !reg.id) {
            throw new Error('BowireExtensions.register: missing or empty id');
        }
        if (typeof reg.kind !== 'string' || !reg.kind) {
            throw new Error('BowireExtensions.register[' + reg.id + ']: missing kind');
        }
        if (!reg.viewer && !reg.editor) {
            throw new Error('BowireExtensions.register[' + reg.id + ']: must define viewer or editor');
        }
        if (reg.viewer && typeof reg.viewer.mount !== 'function') {
            throw new Error('BowireExtensions.register[' + reg.id + ']: viewer.mount must be a function');
        }
        if (reg.editor && typeof reg.editor.mount !== 'function') {
            throw new Error('BowireExtensions.register[' + reg.id + ']: editor.mount must be a function');
        }
        // Phase 3.2 — validate + normalise selectionMode per block. The
        // field is per-block (viewer vs editor) so a viewer can declare
        // 'multi' while the editor sticks to 'single' (a coordinate
        // editor only cares about one (lat, lon) pair).
        if (reg.viewer && !bowireNormaliseSelectionMode(reg, 'viewer')) {
            delete reg.viewer;
        }
        if (reg.editor && !bowireNormaliseSelectionMode(reg, 'editor')) {
            delete reg.editor;
        }
        if (!reg.viewer && !reg.editor) {
            throw new Error('BowireExtensions.register[' + reg.id + ']: all blocks rejected (invalid selectionMode)');
        }
        // #1084 — where the viewer opens by default: 'tab' (beside the
        // answer's JSON tab) or 'split-horizontal' / 'split-vertical'.
        // An unknown value is dropped with a warning, so the viewer
        // opens as a tab rather than not at all.
        if (reg.viewer && reg.viewer.defaultLayout !== undefined
            && bowireViewerLayouts.indexOf(reg.viewer.defaultLayout) < 0) {
            console.warn(
                '[bowire] extension ' + reg.id + '.viewer: unknown defaultLayout "'
                + String(reg.viewer.defaultLayout) + '" — must be one of '
                + bowireViewerLayouts.join(', ') + '. Opening as a tab.');
            delete reg.viewer.defaultLayout;
        }
    }

    var bowireViewerLayouts = ['tab', 'split-horizontal', 'split-vertical'];

    /**
     * Phase 3.2 — coerce `block.selectionMode` to a known value or
     * reject the block. Returns `true` when the block is keep-able,
     * `false` when the caller should drop it. Missing → default
     * `'single'`. Anything other than `'single'` / `'multi'` produces
     * a `console.warn` and drops the block; the caller deletes the
     * field so the rest of the registry stays consistent.
     */
    function bowireNormaliseSelectionMode(reg, blockName) {
        var block = reg[blockName];
        if (!block) return false;
        if (block.selectionMode === undefined || block.selectionMode === null) {
            block.selectionMode = 'single';
            return true;
        }
        if (block.selectionMode === 'single' || block.selectionMode === 'multi') {
            return true;
        }
        console.warn(
            '[bowire] extension ' + reg.id + '.' + blockName
            + ': unknown selectionMode "' + String(block.selectionMode)
            + '" — must be \'single\' or \'multi\'. Block ignored.');
        return false;
    }

    /**
     * Register an extension. Idempotent in the soft sense — re-registering
     * the same `id` replaces the previous record, which lets a hot-reload
     * scenario work without losing state. Conflict on `kind` is allowed
     * (multiple extensions can target the same kind); the default
     * resolution rule for v1.3 is "built-in wins, otherwise first-to-
     * register wins". Phase 4 will add a per-binding override picker.
     */
    function bowireRegisterExtension(reg) {
        bowireValidateRegistration(reg);

        if (!bowireIsApiCompatible(reg.bowireApi)) {
            console.warn(
                '[bowire] skipping extension ' + reg.id
                + ' — declares bowireApi=' + reg.bowireApi
                + ' but workbench is v' + BOWIRE_API_MAJOR + '.x');
            return;
        }

        // Replace by-id (hot-reload). Drop the old kind binding first
        // so we don't leave a dangling pointer in byKind.
        if (bowireExtensions.byId[reg.id]) {
            var old = bowireExtensions.byId[reg.id];
            var bucket = bowireExtensions.byKind[old.kind] || [];
            for (var i = 0; i < bucket.length; i++) {
                if (bucket[i].id === old.id) { bucket.splice(i, 1); break; }
            }
        }

        bowireExtensions.byId[reg.id] = reg;
        if (!bowireExtensions.byKind[reg.kind]) {
            bowireExtensions.byKind[reg.kind] = [];
        }
        bowireExtensions.byKind[reg.kind].push(reg);
    }

    /**
     * Pick the preferred extension for a kind. Built-ins win against
     * third-party registrations; among extensions of the same class,
     * registration order is the tie-breaker. Phase 4 adds a user
     * override stored in bowire.schema-hints.json under a `viewers`
     * companion field — this function will consult it then.
     */
    function bowirePreferredExtension(kind) {
        var bucket = bowireExtensions.byKind[kind];
        if (!bucket || bucket.length === 0) return null;
        if (bucket.length === 1) return bucket[0];

        // Built-ins win.
        for (var i = 0; i < bucket.length; i++) {
            if (bowireExtensions.builtInIds[bucket[i].id]) return bucket[i];
        }
        return bucket[0];
    }

    /** Whether a registered viewer opens beside the answer by default (#1084). */
    function bowireViewerSplits(ext) {
        var mode = ext && ext.viewer && ext.viewer.defaultLayout;
        return typeof mode === 'string' && mode.indexOf('split-') === 0;
    }

    /**
     * The viewer for a (service, method), from the kinds its cached
     * effective annotations carry: a viewer registered for one of the
     * kinds, or one whose pairing.required lists it (lat/lon annotations
     * bring up the wgs84 map; the auto-detector never emits wgs84
     * itself). With `split` true only viewers that open in a split
     * count, otherwise only the others.
     *
     * null while the /api/semantics/effective cache is cold (the first
     * render before it lands): bowireFetchEffective re-renders once it
     * does. A resolved cache, even an empty one, is authoritative: a
     * method with no matching kind gets no viewer pane, even when the
     * map plugin is loaded — no empty Map pane on getPetById.
     */
    function bowirePreferredViewerForMethod(serviceId, methodId, split) {
        if (!serviceId || !methodId) return null;
        var anns = bowireEffectiveCacheFor(serviceId, methodId);
        if (anns === null) return null;
        var seenKinds = {};
        for (var i = 0; i < anns.length; i++) {
            var k = anns[i] && anns[i].semantic;
            if (!k || seenKinds[k]) continue;
            seenKinds[k] = 1;
            var ext = bowirePreferredExtension(k);
            if (ext && ext.viewer && bowireViewerSplits(ext) === split) return ext;
            for (var rid in bowireExtensions.byId) {
                if (!Object.prototype.hasOwnProperty.call(bowireExtensions.byId, rid)) continue;
                var rext = bowireExtensions.byId[rid];
                if (!rext.viewer || bowireViewerSplits(rext) !== split) continue;
                if (rext.pairing && rext.pairing.required
                    && rext.pairing.required.indexOf(k) >= 0) {
                    return rext;
                }
            }
        }
        return null;
    }

    /**
     * Public registration entry point. Made available on `window` so
     * dynamically-imported third-party bundles can reach it without
     * being inside the workbench IIFE. Built-in bundles call the
     * internal `bowireRegisterExtension` directly so the `builtInIds`
     * flag can be set.
     */
    window.BowireExtensions = {
        register: function (reg) {
            bowireRegisterExtension(reg);
        },
        // ---- Response-tree decoration hooks (Phase 4.1) ----
        //
        // The core workbench owns the response-tree DOM (JSON tree
        // for unary, streaming-detail body for streams) but does NOT
        // know about specific semantic kinds (coordinate.wgs84,
        // image.bytes, &c.). Extensions register callbacks to:
        //
        //   - decorate the tree post-render (stamp data-attributes,
        //     bind hover listeners) — `registerResponseTreeDecorator`
        //   - contribute entries to the unified right-click context
        //     menu — `registerResponseTreeMenuContributor`
        //
        // Both are extension-agnostic from the core's side: the map
        // widget's "Center on map" lives in Kuestenlogik.Bowire.Map,
        // a hypothetical image previewer's "Open viewer" would live
        // in Kuestenlogik.Bowire.ImagePreview, &c. Core just
        // multiplexes the hooks.
        //
        // The decorator callback gets `({ treeRoot, service, method,
        // explicitRoot })`. The menu-contributor callback gets
        // `({ target, treeRoot, jsonPath, service, method })` and
        // returns an array of `{ label, action, meta?, divider? }`
        // entries to surface; returns `[]` when nothing applies.
        registerResponseTreeDecorator: function (fn) {
            if (typeof fn === 'function') bowireResponseTreeDecorators.push(fn);
        },
        registerResponseTreeMenuContributor: function (fn) {
            if (typeof fn === 'function') bowireResponseTreeMenuContributors.push(fn);
        },
        // ---- Control panel elements (#1193) ----
        //
        // An extension adds element kinds to the control panel: an
        // instrument such as an attitude indicator. The registration is
        // `{ kind, label, values, render(ctx), update?(node, ctx) }`:
        // `kind` carries a dot ('vendor.attitude') so it never meets a
        // built-in kind; `values` are the names its feeds fill; `render`
        // returns the node the panel places, from `ctx = { element,
        // values, feeds, error, at }`; `update`, when given, moves that
        // node to new values in place, as messages arrive faster than the
        // workbench renders. The extension's server-side descriptor
        // declares the same kinds, so the host takes cockpits that use them.
        // #1246: `takesInput: true` makes the element a binding input as
        // well; ctx then carries its `bindings`, `inControl` and
        // `input(raw)`, which sends a whole step as a stepper does.
        registerControlElement: function (def) {
            if (!def || typeof def.kind !== 'string' || def.kind.indexOf('.') < 0) return;
            if (!Array.isArray(def.values) || !def.values.length || typeof def.render !== 'function') return;
            if (bowireControlElementKinds[def.kind]) return;
            bowireControlElementKinds[def.kind] = def;
            bowireControlElementOrder.push(def.kind);
            // A bundle loads after the workbench drew the panel.
            render();
        },
        controlElement: function (kind) {
            return Object.prototype.hasOwnProperty.call(bowireControlElementKinds, kind) ? bowireControlElementKinds[kind] : null;
        },
        controlElements: function () {
            return bowireControlElementOrder.map(function (kind) { return bowireControlElementKinds[kind]; });
        },
        // ---- Translation (#117) ----
        //
        // An external bundle loads as its own <script>, outside the
        // workbench IIFE, so the core's one-letter `t` is not in its
        // scope — a bundle that calls it throws ReferenceError on the
        // first mount, which is exactly how the map widget's nineteen
        // strings were found. Extensions need the same catalogue the
        // core reads: their keys live in the core's en.json/de.json (a
        // second catalogue per package would be a second answer to
        // "what language is this session in?").
        //
        // Delegating rather than assigning `t` itself matters: setLocale
        // swaps the active catalogue behind this handle, so a bundle
        // that captured the function once still follows the language.
        t: function (key, params) { return t(key, params); },
        tNodes: function (key, slot, nodes, params) {
            return tNodes(key, slot, nodes, params);
        },
        // Inspection surface used by /tests + by hot-reload code.
        _internal: {
            byId: function (id) { return bowireExtensions.byId[id] || null; },
            byKind: function (kind) { return (bowireExtensions.byKind[kind] || []).slice(); }
        }
    };

    // Extension-registered response-tree hooks. Mutated by the
    // public-surface methods above; consumed by render-main.js's
    // bowireWireResponseTreeGestures / bowireOpenResponseTreeContextMenu
    // via the `__bowireExtFramework` handle below.
    var bowireResponseTreeDecorators = [];
    // Control panel element kinds extensions registered (#1193), by kind and in order.
    var bowireControlElementKinds = {};
    var bowireControlElementOrder = [];
    var bowireResponseTreeMenuContributors = [];

    // ---------------------------------------------------------------
    // Pairing checks
    // ---------------------------------------------------------------

    /**
     * Parent path of a JSONPath expression. `$.position.lat` →
     * `$.position`; `$.lat` → `$`; non-rooted paths fall back to the
     * empty string so degenerate inputs don't crash the matcher.
     */
    function bowireParentPath(jsonPath) {
        if (typeof jsonPath !== 'string') return '';
        var idx = jsonPath.lastIndexOf('.');
        return idx > 0 ? jsonPath.substring(0, idx) : (jsonPath || '');
    }

    /**
     * Group annotations by parent path. Used by the pairing matcher to
     * find "all annotations at $.position", "all annotations at $.geo",
     * etc. — the framework's "same-parent" pairing scope means a
     * latitude + longitude paired widget mounts only when both live
     * under the same parent object.
     */
    function bowireGroupByParent(annotations) {
        var groups = {};
        for (var i = 0; i < annotations.length; i++) {
            var ann = annotations[i];
            var parent = bowireParentPath(ann.jsonPath);
            (groups[parent] = groups[parent] || []).push(ann);
        }
        return groups;
    }

    /**
     * Find pairing matches for the given extension against a flat
     * annotation list. Returns an array of `{ parentPath, kinds: { kind:
     * jsonPath } }` records — one per group that satisfies the pairing.
     * Returns the empty array when no group satisfies, in which case
     * the caller should render the "missing companion" hint.
     */
    function bowireFindPairingMatches(extension, annotations) {
        if (!extension.pairing || !extension.pairing.required) {
            // Single-kind extension with no pairing — every annotation
            // that matches the extension's kind triggers a mount on its
            // own parent group.
            var matches = [];
            for (var i = 0; i < annotations.length; i++) {
                if (annotations[i].semantic === extension.kind) {
                    matches.push({
                        parentPath: bowireParentPath(annotations[i].jsonPath),
                        kinds: makeKindMap([extension.kind], [annotations[i].jsonPath])
                    });
                }
            }
            return matches;
        }

        var required = extension.pairing.required;
        var scope = extension.pairing.scope || 'same-parent';

        if (scope === 'any') {
            // Each kind found anywhere counts — collect one jsonPath
            // per kind and emit a single match if all kinds are covered.
            var byKindAny = {};
            for (var k = 0; k < annotations.length; k++) {
                var a = annotations[k];
                if (required.indexOf(a.semantic) >= 0 && !byKindAny[a.semantic]) {
                    byKindAny[a.semantic] = a.jsonPath;
                }
            }
            for (var r = 0; r < required.length; r++) {
                if (!byKindAny[required[r]]) return [];
            }
            bowireAddOptionalKinds(extension, annotations, byKindAny);
            return [{ parentPath: '$', kinds: byKindAny }];
        }

        // Default scope: same-parent (treat same-object as the same for v1.3
        // — same-object is a strict subset; the ADR distinguishes them but
        // the only difference is array-element grouping which Phase 4 will
        // tighten).
        var groups = bowireGroupByParent(annotations);
        var pairMatches = [];
        for (var parent in groups) {
            if (!Object.prototype.hasOwnProperty.call(groups, parent)) continue;
            var byKind = {};
            var group = groups[parent];
            for (var g = 0; g < group.length; g++) {
                if (required.indexOf(group[g].semantic) >= 0) {
                    byKind[group[g].semantic] = group[g].jsonPath;
                }
            }
            var covered = true;
            for (var rr = 0; rr < required.length; rr++) {
                if (!byKind[required[rr]]) { covered = false; break; }
            }
            if (covered) {
                bowireAddOptionalKinds(extension, group, byKind);
                pairMatches.push({ parentPath: parent, kinds: byKind });
            }
        }
        return pairMatches;
    }

    /**
     * #1048 — `pairing.optional`: kinds a viewer uses when they are there
     * (a timestamp, a correlation) but does not need to mount. Each one
     * found among `annotations` (the matched group, for same-parent)
     * joins the match's kinds; one that is missing leaves no hint.
     */
    function bowireAddOptionalKinds(extension, annotations, byKind) {
        var optional = extension.pairing && extension.pairing.optional;
        if (!Array.isArray(optional)) return;
        for (var i = 0; i < annotations.length; i++) {
            var a = annotations[i];
            if (optional.indexOf(a.semantic) >= 0 && !byKind[a.semantic]) {
                byKind[a.semantic] = a.jsonPath;
            }
        }
    }

    function makeKindMap(kinds, paths) {
        var m = {};
        for (var i = 0; i < kinds.length; i++) m[kinds[i]] = paths[i];
        return m;
    }

    /**
     * Same as findPairingMatches but for the half-satisfied case — used
     * to render the "latitude marked, longitude needed" hint. Returns the
     * list of (parentPath, presentKinds, missingKinds) records.
     */
    function bowireFindPairingHints(extension, annotations) {
        if (!extension.pairing || !extension.pairing.required) return [];
        var required = extension.pairing.required;
        var groups = bowireGroupByParent(annotations);
        var hints = [];
        for (var parent in groups) {
            if (!Object.prototype.hasOwnProperty.call(groups, parent)) continue;
            var seen = {};
            var group = groups[parent];
            for (var g = 0; g < group.length; g++) {
                if (required.indexOf(group[g].semantic) >= 0) {
                    seen[group[g].semantic] = true;
                }
            }
            var present = [];
            var missing = [];
            for (var i = 0; i < required.length; i++) {
                if (seen[required[i]]) present.push(required[i]);
                else missing.push(required[i]);
            }
            if (present.length > 0 && missing.length > 0) {
                hints.push({ parentPath: parent, present: present, missing: missing });
            }
        }
        return hints;
    }

    // ---------------------------------------------------------------
    // ctx factory — the v1.0 surface frozen in the ADR.
    // ---------------------------------------------------------------

    /**
     * Construct an "async iterable of frame events" view of the live
     * stream. The implementation pulls from a callback that the host
     * wires to whichever stream is currently active (sseSource for unary
     * server-streaming, duplexChannel for channel-style methods). When
     * no stream is active, the iterable just doesn't yield — the widget
     * sits idle until frames start flowing.
     */
    function bowireMakeFramesAsyncIterable() {
        var buffered = [];
        var resolveNext = null;
        var rejectNext = null;
        var failure = null;
        var closed = false;

        function push(frame) {
            if (closed) return;
            if (resolveNext) {
                var r = resolveNext;
                resolveNext = null;
                rejectNext = null;
                r({ value: frame, done: false });
            } else {
                buffered.push(frame);
            }
        }

        function close() {
            if (closed) return;
            closed = true;
            if (resolveNext) {
                var r = resolveNext;
                resolveNext = null;
                r({ value: undefined, done: true });
            }
        }

        // Ends the iteration with an error: the frames buffered before it
        // still arrive, then next() rejects.
        function fail(err) {
            if (closed) return;
            closed = true;
            failure = err;
            if (rejectNext) {
                var r = rejectNext;
                resolveNext = null;
                rejectNext = null;
                failure = null;
                r(err);
            }
        }

        var iter = {
            next: function () {
                if (buffered.length > 0) {
                    return Promise.resolve({ value: buffered.shift(), done: false });
                }
                if (failure) {
                    var err = failure;
                    failure = null;
                    return Promise.reject(err);
                }
                if (closed) {
                    return Promise.resolve({ value: undefined, done: true });
                }
                return new Promise(function (resolve, reject) { resolveNext = resolve; rejectNext = reject; });
            },
            return: function () { close(); return Promise.resolve({ value: undefined, done: true }); }
        };
        iter[Symbol.asyncIterator] = function () { return iter; };
        return { iterator: iter, push: push, close: close, fail: fail };
    }

    /**
     * Module-local mirror of the most recently dispatched selection
     * snapshot. The Streaming-Frames pane writes to it via
     * `bowireRecordSelectionSnapshot`; new ctxs read it on
     * construction so a widget that mounts AFTER the user has already
     * made a selection (e.g. switched tabs) sees the current state on
     * its first `await ctx.selection$.next()`. Empty by default — no
     * frames selected.
     */
    var bowireCurrentSelection = { selectedFrameIds: [] };

    /**
     * Called by render-main.js whenever the workbench's selected-frame
     * set changes. Updates the module-local mirror and dispatches the
     * `bowire:frames-selection-changed` custom event so every active
     * ctx's selection$ iterator yields the new snapshot. The contract
     * is "one event = one full N-snapshot"; callers MUST NOT dispatch
     * one event per delta entry.
     */
    function bowireRecordSelectionSnapshot(selectedFrameIds) {
        var ids = Array.isArray(selectedFrameIds) ? selectedFrameIds.slice() : [];
        bowireCurrentSelection = { selectedFrameIds: ids };
        try {
            document.dispatchEvent(new CustomEvent('bowire:frames-selection-changed', {
                detail: bowireCurrentSelection
            }));
        } catch (e) {
            console.error('[bowire-ext] dispatchSelection', e);
        }
    }

    /**
     * Phase 3.2 — apply a widget's declared `selectionMode` to one
     * incoming snapshot. Pure function: no side effects beyond the
     * `state` ledger the caller hands in (one ledger per ctx so two
     * widgets on the same method stay independent).
     *
     * `'multi'` → pass-through, the widget gets the full snapshot.
     * `'single'` → deliver `[lastSelected]`, where lastSelected is:
     *   - the LAST id newly added vs the previous snapshot (delta-add
     *     case — handles Shift-click extending from `a` to `c` by
     *     picking `c`, and select-all by picking the last array entry);
     *   - the previous `lastSelected` if it survives the new snapshot
     *     (deselect of some other id — the widget shouldn't jump);
     *   - the last entry of the new snapshot as a fallback (the prior
     *     lastSelected was deselected but others remain).
     * Empty snapshots stay empty in both modes — a widget needs to be
     * able to render "nothing selected".
     */
    function bowireApplySelectionMode(currentIds, mode, state) {
        if (mode === 'multi') {
            state.prev = currentIds.slice();
            // lastSelected still tracked for parity with mode flips, even
            // though it's unused in multi mode.
            state.lastSelected = currentIds.length === 0
                ? null
                : currentIds[currentIds.length - 1];
            return currentIds;
        }
        if (currentIds.length === 0) {
            state.prev = [];
            state.lastSelected = null;
            return [];
        }
        var prev = state.prev || [];
        var prevSet = {};
        for (var i = 0; i < prev.length; i++) prevSet[prev[i]] = true;
        var newest = null;
        for (var j = 0; j < currentIds.length; j++) {
            if (!prevSet[currentIds[j]]) newest = currentIds[j];
        }
        var pick;
        if (newest !== null) {
            pick = newest;
        } else if (state.lastSelected !== null
                   && currentIds.indexOf(state.lastSelected) >= 0) {
            pick = state.lastSelected;
        } else {
            pick = currentIds[currentIds.length - 1];
        }
        state.prev = currentIds.slice();
        state.lastSelected = pick;
        return [pick];
    }

    /**
     * Build a viewer ctx for a specific (extension, pairing-match,
     * stream-subscription) tuple. Each mount gets its own ctx so
     * unsubscribe / cleanup happens on the right scope when the widget
     * is unmounted.
     */
    function bowireMakeViewerCtx(opts) {
        var framesPipe = bowireMakeFramesAsyncIterable();

        // Subscribe to stream-message events fired by execute.js / api.js.
        // The handler is installed once per ctx; the widget receives
        // every frame-shaped event the workbench produces, plus the
        // pairing's resolved JSON paths as `interpretations`.
        function pushFrame(detail) {
            if (!detail) return;
            framesPipe.push(detail);
        }
        var streamHandler = function (evt) {
            pushFrame(evt && evt.detail);
        };
        document.addEventListener('bowire:stream-message', streamHandler);

        // Drain the dispatch-replay cache for this method synchronously
        // so a widget that came up AFTER the first frame already fired
        // still gets that frame in order. Without this, the first frame
        // of a stream slipped through the gap between dispatch (sync,
        // happens during the SSE onmessage handler) and listener attach
        // (async, gated behind bowireFetchEffective's round-trip). The
        // TacticalAPI SubscribeSituationObjectEvents sample exposed it
        // cleanly: stream emits ONE snapshot then idles, and that one
        // snapshot used to disappear into the void.
        if (opts.serviceId && opts.methodId) {
            bowireReplayCachedFrames(opts.serviceId, opts.methodId, pushFrame);
        }

        // Selection stream — snapshot semantics. The pipe yields the
        // current selection immediately (priming the first `await`)
        // and then one snapshot per dispatched event.
        //
        // Phase 3.2 — the snapshot is filtered through `bowireApplySelectionMode`
        // at push time so each ctx applies its declared `selectionMode`
        // independently. State for the filter (the previous snapshot +
        // the running lastSelected pointer) lives on the closure below
        // — per-ctx, never shared, so two widgets on the same method
        // with different selectionModes don't cross wires.
        var selectionPipe = bowireMakeFramesAsyncIterable();
        var selectionFilterState = { prev: [], lastSelected: null };
        var selectionMode = opts.selectionMode === 'multi' ? 'multi' : 'single';
        function pushSelection(snapshot) {
            var raw = Array.isArray(snapshot && snapshot.selectedFrameIds)
                ? snapshot.selectedFrameIds.slice()
                : [];
            var delivered = bowireApplySelectionMode(raw, selectionMode, selectionFilterState);
            selectionPipe.push({ selectedFrameIds: delivered });
        }
        // Prime — the framework's spec is "first awaited value IS the
        // current selection". We run it through the same filter as
        // subsequent events so a single-mode widget that mounts AFTER
        // a multi-select sees `[lastSelected]` and not the full set.
        pushSelection(bowireCurrentSelection);
        var selectionHandler = function (evt) {
            var detail = evt && evt.detail;
            if (!detail) return;
            pushSelection(detail);
        };
        document.addEventListener('bowire:frames-selection-changed', selectionHandler);

        // Viewport: a minimal resize-observer-backed object. on('resize')
        // delivers width + height; the widget bursts out a re-layout on
        // demand. The contract pins on(event, cb) → unsubscribe, so we
        // return the un-listen lambda directly.
        var viewportListeners = [];
        function fireViewport(event, payload) {
            for (var i = 0; i < viewportListeners.length; i++) {
                var l = viewportListeners[i];
                if (l.event === event) {
                    try { l.cb(payload); } catch (e) { console.error('[bowire-ext]', e); }
                }
            }
        }
        var ro = null;
        if (typeof ResizeObserver === 'function' && opts.container) {
            ro = new ResizeObserver(function (entries) {
                if (!entries || entries.length === 0) return;
                var r = entries[0].contentRect;
                fireViewport('resize', { width: r.width, height: r.height });
            });
            ro.observe(opts.container);
        }

        return {
            ctx: {
                frames$: framesPipe.iterator,
                selection$: selectionPipe.iterator,
                interpretations: opts.kinds || {},
                // #1048, additive — the method the viewer was mounted
                // for. frames$ carries every stream's frames; a frame's
                // id starts with "<service>/<method>#", so a viewer that
                // must not mix two streams keeps to its own.
                method: { service: opts.serviceId || null, method: opts.methodId || null },
                discriminator: opts.discriminator || '*',
                theme: bowireExtensionTheme(),
                viewport: {
                    get width() { return opts.container ? opts.container.clientWidth : 0; },
                    get height() { return opts.container ? opts.container.clientHeight : 0; },
                    on: function (event, cb) {
                        viewportListeners.push({ event: event, cb: cb });
                        return function () {
                            for (var i = 0; i < viewportListeners.length; i++) {
                                if (viewportListeners[i].cb === cb) {
                                    viewportListeners.splice(i, 1);
                                    return;
                                }
                            }
                        };
                    }
                },
                // v1.1 additive — per-workspace widget preferences.
                //
                // A widget bundle loads as its own <script>, outside the
                // core IIFE, so it can reach neither `wsKeyFor` nor
                // `activeWorkspaceId`. Without this a widget that wants
                // to remember a toggle has to re-derive the workspace
                // key format for itself and then drift from it the next
                // time the core's changes — the map widget already
                // documents the same problem for `config`, which is why
                // it reads its basemap from `window.__BOWIRE_CONFIG__`.
                //
                // Keys are namespaced by extension id, so two widgets
                // can both store 'trajectory' without colliding, and a
                // widget can never reach a core key by naming one.
                // Reads and writes are individually guarded: private
                // mode and "block site data" both make localStorage
                // throw rather than return null, and a widget losing a
                // preference must never take its mount down with it.
                prefs: (function () {
                    var ns = 'bowire_ext_' + (opts.extensionId || 'unknown') + '_';
                    // A store is a get/set pair over one key prefix. Two of
                    // them ship: the widget-wide one, and `.method`, which
                    // adds the (service, method) tuple. Some settings are a
                    // property of the operator (a toggle they like), others
                    // of the data (which field on THIS response is the track
                    // id) — the second is wrong to carry to the next method,
                    // and asking every widget to build that key itself is
                    // how the two drift apart.
                    function storeFor(prefix) {
                        function scopedKey(key) {
                            return wsKeyFor(activeWorkspaceId, prefix + String(key));
                        }
                        return {
                            get: function (key, fallback) {
                                try {
                                    var raw = localStorage.getItem(scopedKey(key));
                                    return raw === null ? fallback : JSON.parse(raw);
                                } catch { return fallback; }
                            },
                            set: function (key, value) {
                                try {
                                    localStorage.setItem(scopedKey(key), JSON.stringify(value));
                                    return true;
                                } catch { return false; }
                            }
                        };
                    }
                    var store = storeFor(ns);
                    // Mounted outside a method (the editor surface, a test
                    // harness) there is no tuple to scope by. Falling back to
                    // the widget-wide store keeps `.method` always callable,
                    // so a widget never has to branch on its own mount
                    // context to read a setting.
                    store.method = (opts.serviceId && opts.methodId)
                        ? storeFor(ns + 'm_' + opts.serviceId + '_' + opts.methodId + '_')
                        : store;
                    return store;
                })(),
                // v1.x additive (#1083) — open another method with its
                // request filled in; the user runs it. See
                // bowireWorkbenchOpen. A widget tolerates its absence on
                // an older host.
                workbench: {
                    open: function (request) {
                        return bowireWorkbenchOpen(opts.extensionId, request);
                    }
                },
                host: {
                    subscribeSse: function (url) {
                        // Returns a same-shape async-iterable backed by an
                        // EventSource. Auto-closes on cleanup.
                        var pipe = bowireMakeFramesAsyncIterable();
                        var es = new EventSource(url);
                        es.onmessage = function (e) {
                            try { pipe.push(JSON.parse(e.data)); }
                            catch { pipe.push(e.data); }
                        };
                        es.onerror = function () { pipe.close(); };
                        var closeFn = function () { try { es.close(); } catch {} pipe.close(); };
                        pipe.iterator.return = function () { closeFn(); return Promise.resolve({ done: true }); };
                        return pipe.iterator;
                    },
                    fetch: function (url, init) {
                        // Same-origin fetch through the workbench — no
                        // additional auth wiring in v1.0 (the host
                        // already attaches cookies on same-origin).
                        return fetch(url, init);
                    },
                    // A call of the widget's plugin through bowire.invoke.v1,
                    // in the active workspace: { protocol, service, method,
                    // messages, metadata?, serverUrl? }. Resolves the
                    // response ({ response, status, durationMs, … });
                    // rejects with the call's error (message, code, reason).
                    invoke: function (call) {
                        return bowireInvoke(call);
                    },
                    // The frames of a server-streaming call as an async
                    // iterable. It ends with the stream, throws the call's
                    // error after the frames that came before it, and
                    // leaving the loop stops the stream.
                    invokeStream: function (call) {
                        var pipe = bowireMakeFramesAsyncIterable();
                        var handle = bowireStartStream(call, {
                            onFrame: function (frame) { pipe.push(frame); },
                            onEnd: function (err) { if (err) pipe.fail(err); else pipe.close(); },
                        });
                        pipe.iterator.return = function () {
                            handle.close();
                            pipe.close();
                            return Promise.resolve({ value: undefined, done: true });
                        };
                        return pipe.iterator;
                    }
                }
            },
            cleanup: function () {
                document.removeEventListener('bowire:stream-message', streamHandler);
                document.removeEventListener('bowire:frames-selection-changed', selectionHandler);
                if (ro) { try { ro.disconnect(); } catch {} }
                framesPipe.close();
                selectionPipe.close();
            }
        };
    }

    /**
     * #1083 — open a method of the workbench with its request filled in,
     * for a widget that offers an action ("watch this actor"). The method
     * opens in a new request tab, so the widget that asked stays where it
     * is, and the user still runs the call. A method the workbench does
     * not list is refused with a toast naming the extension, never
     * silently. Returns whether the method was opened.
     *
     * `request` is { protocol?, service, method, body? }: `protocol` is the
     * plugin id that discovered the service (narrows a service name two
     * plugins share); `body` is an object (sent as JSON) or a string.
     */
    function bowireWorkbenchOpen(extensionId, request) {
        var req = request || {};
        var found = null;
        var list = (typeof services !== 'undefined' && Array.isArray(services)) ? services : [];
        for (var i = 0; i < list.length && !found; i++) {
            var svc = list[i];
            if (!svc || svc.name !== req.service) continue;
            if (req.protocol && svc.source && svc.source !== req.protocol) continue;
            var methods = svc.methods || [];
            for (var j = 0; j < methods.length; j++) {
                if (methods[j].name === req.method) { found = { svc: svc, method: methods[j] }; break; }
            }
        }
        if (!found) {
            if (typeof toast === 'function') {
                toast(t('extensions.openUnknownMethod', {
                    extension: String(extensionId),
                    method: String(req.service) + '/' + String(req.method)
                }), 'error');
            }
            return false;
        }
        var opts = { inNewTab: true };
        if (req.body !== undefined && req.body !== null) {
            opts.requestMessages = [typeof req.body === 'string'
                ? req.body
                : JSON.stringify(req.body, null, 2)];
        }
        openTab(found.svc, found.method, opts);
        return true;
    }

    /**
     * Extract the active theme info for ctx.theme. Mirrors the
     * data-theme attribute the rest of the workbench reads.
     */
    function bowireExtensionTheme() {
        var mode = document.documentElement.getAttribute('data-theme') === 'light' ? 'light' : 'dark';
        return {
            mode: mode,
            accent: mode === 'light' ? '#4f46e5' : '#6366f1',
            font: getComputedStyle(document.body).fontFamily || 'system-ui, sans-serif'
        };
    }

    // ---------------------------------------------------------------
    // Mount decision
    // ---------------------------------------------------------------

    /**
     * Cache for /api/semantics/effective responses. Keyed by
     * `${service}::${method}` — short-lived, cleared whenever the user
     * navigates to a new method tab. The framework re-fetches when the
     * cache misses; refetching during streaming is intentionally OFF —
     * the resolver is stable per binding by ADR design.
     */
    var bowireEffectiveCache = {};

    function bowireEffectiveCacheKey(serviceId, methodId) {
        return serviceId + '::' + methodId;
    }

    function bowireFetchEffective(serviceId, methodId) {
        var key = bowireEffectiveCacheKey(serviceId, methodId);
        if (bowireEffectiveCache[key]) return Promise.resolve(bowireEffectiveCache[key]);
        var url = config.prefix + '/api/semantics/effective?service='
            + encodeURIComponent(serviceId)
            + '&method=' + encodeURIComponent(methodId);
        return fetch(url, { headers: { 'Accept': 'application/json' } })
            .then(function (r) { return r.ok ? r.json() : { annotations: [] }; })
            .then(function (data) {
                bowireEffectiveCache[key] = data;
                // First resolution for this (service, method): the render
                // that kicked off this fetch decided the split layout from
                // a cold cache (no viewer — see preferredViewerExtensionForMethod).
                // Re-render once so a response that DOES carry a split-kind
                // annotation gets its widget pane. The cache hit at the top
                // of this function makes this a one-shot per key.
                try { if (typeof render === 'function') render(); } catch (e) { /* pre-boot */ }
                return data;
            })
            .catch(function () {
                // Cache the failure too — otherwise an unreachable
                // semantics endpoint would leave the cache cold and
                // re-trigger this fetch on every render, forever.
                var empty = { annotations: [] };
                bowireEffectiveCache[key] = empty;
                return empty;
            });
    }

    /**
     * Forget cached effective-schema entries — Phase-4's right-click
     * persistence path calls this when a user-supplied annotation
     * changes the resolution. The semantics-menu fragment dispatches
     * `bowire:semantics-changed` after a successful write; the listener
     * installed at the bottom of this fragment clears the cache and
     * lets render-main.js's next call re-fetch the effective schema.
     */
    function bowireClearEffectiveCache() {
        bowireEffectiveCache = {};
    }

    /**
     * Expose the cached effective-schema entries for the Phase-4
     * companion-field suggestion. Returns the annotations array for
     * the (service, method) pair, or null when the cache has nothing
     * for that pair. Read-only — callers must not mutate the returned
     * list.
     */
    function bowireEffectiveCacheFor(serviceId, methodId) {
        var key = bowireEffectiveCacheKey(serviceId, methodId);
        var entry = bowireEffectiveCache[key];
        return entry && Array.isArray(entry.annotations) ? entry.annotations : null;
    }

    /**
     * Public entry point used by render-main.js when the response pane
     * for a (service, method) tab is being mounted. Fetches the
     * effective annotations, walks every registered extension, and
     * mounts those whose pairing requirements are satisfied as tabs in
     * `paneContainer`. Returns a cleanup function the caller invokes
     * before re-mounting (tab switch, method change).
     */
    /**
     * Call what a viewer's mount() handed back. The contract says
     * `() => void`, but a mount that has to wait for its renderer — the
     * map widget loads MapLibre before it can draw — is `async`, and an
     * async function returns a Promise of that cleanup, not the cleanup.
     * Until #707 the teardown checked `typeof unmount === 'function'`,
     * saw a Promise, and skipped it: the widget stayed registered, kept
     * its frames$ consumer and its map, and the next render mounted a
     * second one beside it. Both shapes are honoured here; anything
     * else (a mount that returned nothing) is nothing to do.
     */
    function bowireRunUnmount(unmount) {
        if (typeof unmount === 'function') { unmount(); return; }
        if (unmount && typeof unmount.then === 'function') {
            unmount.then(function (fn) {
                if (typeof fn === 'function') fn();
            }, function () { /* a mount that failed has nothing to tear down */ });
        }
    }

    /**
     * Keep a rejected async mount from surfacing as an unhandled
     * rejection, and say which extension it was. Returns the value
     * unchanged so the cleanup still sees the original Promise.
     */
    function bowireNoteMountFailure(ext, unmount) {
        if (unmount && typeof unmount.then === 'function') {
            unmount.then(null, function (e) {
                console.error('[bowire-ext] viewer.mount rejected for ' + ext.id, e);
            });
        }
        return unmount;
    }

    function bowireMountWidgetsForMethod(serviceId, methodId, paneContainer) {
        var cleanups = [];
        // Set once the caller has torn this mount down. The annotation
        // fetch below is asynchronous, so a teardown can arrive before
        // it resolves — a tab switch right after execute does exactly
        // that — and a mount that then went ahead would have nobody
        // left to unmount it.
        var disposed = false;
        function unmountAll() {
            disposed = true;
            for (var i = 0; i < cleanups.length; i++) {
                try { cleanups[i](); } catch (e) { console.error('[bowire-ext]', e); }
            }
            cleanups = [];
        }

        bowireFetchEffective(serviceId, methodId).then(function (data) {
            if (disposed) return;
            var annotations = (data && data.annotations) || [];
            if (annotations.length === 0) return;

            // Build a unique list of kinds present in the response.
            var kindsSeen = {};
            for (var i = 0; i < annotations.length; i++) {
                kindsSeen[annotations[i].semantic] = true;
            }

            // Phase 3-R — placeholder cards for any annotation kind
            // that has NO extension registered. We render one card per
            // distinct package suggestion so a method that lights up
            // both `coordinate.latitude` and `coordinate.longitude`
            // doesn't double-render the MapLibre placeholder. The
            // suggestion table only ships well-known coordinate kinds
            // today; future kinds (image.bytes, audio.bytes) plug in
            // additively without changing the routing code.
            var placeholdersEmitted = {};
            for (var kind in kindsSeen) {
                if (!Object.prototype.hasOwnProperty.call(kindsSeen, kind)) continue;
                var suggestion = bowirePackageSuggestions[kind];
                if (!suggestion) continue;
                // Skip when the kind is already covered by a registered
                // extension — either directly (the umbrella kind has a
                // viewer) or as a `pairing.required` companion.
                if (bowireExtensions.byKind[kind] && bowireExtensions.byKind[kind].length > 0) {
                    continue;
                }
                var covered = false;
                for (var rid in bowireExtensions.byId) {
                    if (!Object.prototype.hasOwnProperty.call(bowireExtensions.byId, rid)) continue;
                    var rext = bowireExtensions.byId[rid];
                    if (rext.pairing && rext.pairing.required
                        && rext.pairing.required.indexOf(kind) >= 0) {
                        covered = true; break;
                    }
                }
                if (covered) continue;
                if (placeholdersEmitted[suggestion]) continue;
                placeholdersEmitted[suggestion] = true;

                var placeholder = bowireRenderPlaceholder(kind, suggestion);
                paneContainer.appendChild(placeholder);
                cleanups.push((function (el) {
                    return function () {
                        if (el.parentNode) el.parentNode.removeChild(el);
                    };
                })(placeholder));
            }

            // For each registered extension whose primary kind shows up
            // (or whose pairing.required[0] shows up), find pairing
            // matches and mount one tab per match.
            for (var id in bowireExtensions.byId) {
                if (!Object.prototype.hasOwnProperty.call(bowireExtensions.byId, id)) continue;
                var ext = bowireExtensions.byId[id];

                // Skip third-party extensions when a built-in claims
                // the same kind (built-ins-win tie-break rule).
                var preferred = bowirePreferredExtension(ext.kind);
                if (preferred && preferred.id !== ext.id) continue;

                if (!kindsSeen[ext.kind]
                    && !(ext.pairing
                         && ext.pairing.required
                         && ext.pairing.required.some(function (k) { return kindsSeen[k]; }))) {
                    continue;
                }

                var matches = bowireFindPairingMatches(ext, annotations);
                if (matches.length === 0) {
                    // No pairing — render the hint(s).
                    var hints = bowireFindPairingHints(ext, annotations);
                    if (hints.length > 0 && ext.viewer) {
                        var hintEl = bowireRenderPairingHint(ext, hints);
                        paneContainer.appendChild(hintEl);
                        cleanups.push(function () {
                            if (hintEl.parentNode) hintEl.parentNode.removeChild(hintEl);
                        });
                    }
                    continue;
                }

                if (!ext.viewer) continue;

                // Aggregate sibling pairings when the viewer opts into
                // multi-select. Without this, a response with N nested
                // pairings (e.g. TacticalAPI's situationObjects[N].…
                // .geoPoint) stamps N independent slots, so a map widget
                // ends up with N empty canvases instead of one canvas
                // with N pins. The viewer.selectionMode === 'multi'
                // declaration is the framework's existing signal that
                // the widget can render >1 thing — we extend it here to
                // mean "and >1 pairing path too". Single-match callers
                // keep the legacy single-slot behaviour so widgets that
                // need separate canvases per pairing aren't affected.
                var aggregate = matches.length > 1
                    && ext.viewer.selectionMode === 'multi';

                if (aggregate) {
                    var slot = document.createElement('div');
                    slot.className = 'bowire-ext-mount bowire-ext-mount-' + ext.kind.replace(/\./g, '-');
                    slot.dataset.extensionId = ext.id;
                    // dataset.parentPath stays single-valued for backwards
                    // compat (single-match callers still set it); the
                    // aggregated counterpart lists every parent so test
                    // queries / DOM inspectors can see the full set.
                    slot.dataset.parentPaths = matches.map(function (mm) { return mm.parentPath; }).join(',');
                    paneContainer.appendChild(slot);

                    // ctx.interpretations is an Array<kindMap> in
                    // aggregated mode — one kindMap per pairing path.
                    // Single-match callers continue to receive the
                    // existing object shape; viewers detect Array.isArray
                    // and walk each entry. Documented in the extension
                    // SPI for third parties.
                    var aggregatedKinds = matches.map(function (mm) { return mm.kinds; });
                    var ctxBundle = bowireMakeViewerCtx({
                        container: slot,
                        kinds: aggregatedKinds,
                        discriminator: '*',
                        selectionMode: ext.viewer.selectionMode,
                        extensionId: ext.id,
                        // Carry the (service, method) tuple through so the
                        // ctx can drain the dispatch-replay cache for
                        // frames that fired before this mount existed.
                        serviceId: serviceId,
                        methodId: methodId
                    });

                    var unmount;
                    try {
                        unmount = bowireNoteMountFailure(ext, ext.viewer.mount(slot, ctxBundle.ctx));
                    } catch (e) {
                        console.error('[bowire-ext] viewer.mount threw for ' + ext.id, e);
                        unmount = null;
                    }

                    cleanups.push((function (slot, ctxBundle, unmount) {
                        return function () {
                            try { bowireRunUnmount(unmount); }
                            catch (e) { console.error('[bowire-ext]', e); }
                            ctxBundle.cleanup();
                            if (slot.parentNode) slot.parentNode.removeChild(slot);
                        };
                    })(slot, ctxBundle, unmount));
                    continue;
                }

                for (var m = 0; m < matches.length; m++) {
                    var match = matches[m];
                    var slot = document.createElement('div');
                    slot.className = 'bowire-ext-mount bowire-ext-mount-' + ext.kind.replace(/\./g, '-');
                    slot.dataset.extensionId = ext.id;
                    slot.dataset.parentPath = match.parentPath;
                    paneContainer.appendChild(slot);

                    var ctxBundle = bowireMakeViewerCtx({
                        container: slot,
                        kinds: match.kinds,
                        discriminator: '*',
                        // Phase 3.2 — propagate the viewer block's
                        // declared selectionMode into the ctx so the
                        // selection-stream filter knows whether to
                        // truncate to [lastSelected]. Default 'single'
                        // is enforced at registration time.
                        selectionMode: ext.viewer && ext.viewer.selectionMode,
                        extensionId: ext.id,
                        serviceId: serviceId,
                        methodId: methodId
                    });

                    var unmount;
                    try {
                        unmount = bowireNoteMountFailure(ext, ext.viewer.mount(slot, ctxBundle.ctx));
                    } catch (e) {
                        console.error('[bowire-ext] viewer.mount threw for ' + ext.id, e);
                        unmount = null;
                    }

                    cleanups.push((function (slot, ctxBundle, unmount) {
                        return function () {
                            try { bowireRunUnmount(unmount); }
                            catch (e) { console.error('[bowire-ext]', e); }
                            ctxBundle.cleanup();
                            if (slot.parentNode) slot.parentNode.removeChild(slot);
                        };
                    })(slot, ctxBundle, unmount));
                }
            }
        });

        return unmountAll;
    }

    function bowireRenderPairingHint(ext, hints) {
        var div = document.createElement('div');
        div.className = 'bowire-ext-pairing-hint';
        var label = ext.viewer && ext.viewer.label ? ext.viewer.label : ext.id;
        var lines = [];
        for (var i = 0; i < hints.length; i++) {
            var h = hints[i];
            lines.push(t('extensions.pairingHint', {
                label: label,
                present: h.present.join(', '),  // i18n-exempt: the separator in a list of kinds
                path: h.parentPath,
                missing: h.missing.join(', ')  // i18n-exempt: the separator in a list of kinds
            }));
        }
        div.textContent = lines.join(' ');
        return div;
    }

    /**
     * Bridge from execute.js / api.js / protocols.js — they call this
     * whenever a stream frame arrives so the framework can dispatch
     * the frame to mounted viewers. Implementation is a simple custom
     * event on document; each viewer's ctx.frames$ async iterator picks
     * it up via the document-level listener installed in
     * bowireMakeViewerCtx.
     *
     * Plus a tiny replay cache so the FIRST frame doesn't get swallowed
     * by the mount/remount race that Phase 3 introduced. Sequence on a
     * fresh method execution: SSE arrives → render() rebuilds the
     * streaming pane → mountWidgetsForMethod kicks off `bowireFetchEffective()`
     * (a round-trip to /api/semantics/effective) → THEN bowireMakeViewerCtx
     * runs and attaches its document listener. The first dispatch
     * happens before that listener exists. Without the cache, the
     * widget came up to an empty pipe and the only useful frame
     * (TacticalAPI's SubscribeSituationObjectEvents emits a single
     * snapshot then idles) was lost — the map never plotted pins.
     *
     * Cache size is small (32 frames per method) — high enough to
     * absorb a burst of early frames while the effective-cache fetch
     * resolves, low enough that long-running streams don't accumulate
     * memory. Eviction is per-(service, method) so switching methods
     * doesn't leak.
     */
    var bowireDispatchReplayCache = {
        byMethod: Object.create(null),
        MAX_PER_METHOD: 32
    };
    function bowireDispatchStreamMessage(detail) {
        try {
            var key = bowireReplayKeyFor(detail);
            if (key) {
                var bucket = bowireDispatchReplayCache.byMethod[key];
                if (!bucket) {
                    bucket = [];
                    bowireDispatchReplayCache.byMethod[key] = bucket;
                }
                bucket.push(detail);
                if (bucket.length > bowireDispatchReplayCache.MAX_PER_METHOD) {
                    bucket.shift();
                }
            }
            document.dispatchEvent(new CustomEvent('bowire:stream-message', { detail: detail }));
        } catch (e) {
            console.error('[bowire-ext] dispatchStreamMessage', e);
        }
    }

    /**
     * Replay every cached frame for the given (service, method) tuple
     * synchronously to a freshly-attached listener. Called by
     * bowireMakeViewerCtx on mount so a widget that came up after the
     * first dispatch still gets the buffered frames in order.
     */
    function bowireReplayCachedFrames(serviceId, methodId, handler) {
        var key = bowireReplayKey(serviceId, methodId);
        var bucket = bowireDispatchReplayCache.byMethod[key];
        if (!bucket) return;
        for (var i = 0; i < bucket.length; i++) {
            try { handler(bucket[i]); }
            catch (e) { console.error('[bowire-ext] replayCachedFrames', e); }
        }
    }

    /**
     * Frame ids are minted as `${service}/${method}#${index}` by the
     * SSE consumer in api.js — we slice the leading `${service}/${method}`
     * out to key the cache. Falls back to null when the detail shape
     * doesn't carry an id (rare, but defensive).
     */
    function bowireReplayKeyFor(detail) {
        var id = detail && detail.id;
        if (typeof id !== 'string') return null;
        var hashIdx = id.lastIndexOf('#');
        return hashIdx > 0 ? id.substring(0, hashIdx) : null;
    }
    function bowireReplayKey(serviceId, methodId) {
        return serviceId + '/' + methodId;
    }
    function bowireResetReplayCacheFor(serviceId, methodId) {
        var key = bowireReplayKey(serviceId, methodId);
        delete bowireDispatchReplayCache.byMethod[key];
    }

    // ---------------------------------------------------------------
    // Phase 3-R — external-extension bootstrap + placeholder-tab
    //
    // Built-in widgets used to be concat'd into core's bowire.js. After
    // Phase 3-R every viewer/editor (including MapLibre) ships as a
    // separate NuGet package — its JS bundle lives as an
    // EmbeddedResource on the extension assembly and is served at
    // `/api/ui/extensions/{id}/{bundle}` by the core asset endpoint.
    // The workbench fetches `/api/ui/extensions` at boot and
    // dynamic-loads each declared bundle via `<script src=…>` + an
    // optional `<link rel="stylesheet">`. Same-origin only — bundles
    // are served by Bowire itself, never an external CDN.
    //
    // The placeholder-tab path runs INSIDE mountWidgetsForMethod: when
    // an annotation references a `kind` for which no extension has
    // registered, the framework mounts a grey-text "Install
    // Kuestenlogik.Bowire.Extension.X" placeholder card so the user
    // discovers extensions organically when their payload's data shape
    // suggests one.
    // ---------------------------------------------------------------

    /**
     * Map from semantic-kind → suggested package id. Used to render
     * helpful "Install Kuestenlogik.Bowire.Map" messages
     * when an annotation exists but no extension has registered against
     * the kind. Generic across kinds — the kind name is the lookup key,
     * the package id is the recommendation text.
     */
    var bowirePackageSuggestions = {
        // Direct umbrella-kind hits — when an annotation explicitly
        // carries `coordinate.wgs84` (rather than the per-axis latitude
        // / longitude companions the auto-detector produces).
        'coordinate.wgs84': 'Kuestenlogik.Bowire.Map',
        // Companion-kind hits — the auto-detector writes
        // `coordinate.latitude` + `coordinate.longitude` annotations;
        // the umbrella kind never lands in the store. Suggest the map
        // extension as soon as EITHER companion shows up so the user
        // discovers the package on day one.
        'coordinate.latitude': 'Kuestenlogik.Bowire.Map',
        'coordinate.longitude': 'Kuestenlogik.Bowire.Map',
        // #1048 — a sender and a recipient: the sequence view draws them.
        'message.sender': 'Kuestenlogik.Bowire.Sequence',
        'message.recipient': 'Kuestenlogik.Bowire.Sequence',
        // #1049 — a topology: the topology view draws it.
        'topology.graph': 'Kuestenlogik.Bowire.Topology'
    };

    /**
     * Pull the listing of server-side-declared extensions and load each
     * one's JS bundle + optional stylesheet. Idempotent — calling twice
     * is safe; already-loaded ids are skipped. Returns a promise that
     * resolves when every declared bundle has either loaded or failed
     * (the framework never blocks on a single misbehaving extension).
     */
    var bowireExternalsLoaded = null;
    function bowireLoadExternalExtensions() {
        if (bowireExternalsLoaded) return bowireExternalsLoaded;
        var url = config.prefix + '/api/ui/extensions';
        bowireExternalsLoaded = fetch(url, { headers: { 'Accept': 'application/json' } })
            .then(function (r) { return r.ok ? r.json() : { extensions: [] }; })
            .then(function (data) {
                var list = (data && data.extensions) || [];
                var loads = [];
                for (var i = 0; i < list.length; i++) {
                    loads.push(bowireLoadOneExtension(list[i]));
                }
                return Promise.allSettled(loads);
            })
            .catch(function (e) {
                console.warn('[bowire-ext] failed to enumerate /api/ui/extensions', e);
                return [];
            });
        return bowireExternalsLoaded;
    }

    /**
     * Inject the stylesheet + script tags for one extension descriptor.
     * Both URLs are same-origin (the asset endpoint serves the embedded
     * resource out of the extension's assembly). Failure of one tag
     * doesn't fail the whole bootstrap — the warning sticks in the
     * console and the placeholder-tab path renders for the missing kind.
     */
    function bowireLoadOneExtension(desc) {
        if (!desc || typeof desc.id !== 'string' || !desc.id) {
            return Promise.resolve();
        }
        // Already-registered? Skip — built-ins (if any future fragment
        // re-registers under the same id) win the tie-break, and a
        // second script tag would be wasted bandwidth.
        if (bowireExtensions.byId[desc.id]) return Promise.resolve();

        var stylesPromise = Promise.resolve();
        if (desc.stylesUrl) {
            var cssId = 'bowire-ext-css-' + desc.id.replace(/[^a-z0-9]/gi, '-');
            if (!document.getElementById(cssId)) {
                var link = document.createElement('link');
                link.id = cssId;
                link.rel = 'stylesheet';
                link.href = desc.stylesUrl;
                document.head.appendChild(link);
            }
        }
        if (!desc.bundleUrl) return stylesPromise;

        return stylesPromise.then(function () {
            return new Promise(function (resolve) {
                var script = document.createElement('script');
                script.src = desc.bundleUrl;
                script.async = false; // preserve register-order
                script.onload = function () { resolve(); };
                script.onerror = function () {
                    console.warn('[bowire-ext] failed to load bundle for ' + desc.id
                        + ' from ' + desc.bundleUrl);
                    resolve();
                };
                document.head.appendChild(script);
            });
        });
    }

    /**
     * Render a placeholder card when the workbench sees an annotation
     * kind for which no extension is registered. Generic across kinds —
     * the message names the kind so the user knows what data the
     * suggested package would render. Includes a small copy-to-clipboard
     * affordance next to the package id; Bowire core can't install
     * packages from the workbench, but a one-click clipboard write keeps
     * the friction low.
     */
    function bowireRenderPlaceholder(kind, suggestion) {
        var card = document.createElement('div');
        card.className = 'bowire-ext-placeholder';
        card.dataset.kind = kind;
        card.setAttribute('role', 'note');
        // Inline styles so the card renders against any theme without
        // depending on bowire.css being loaded yet. Mirrors the same
        // independent-rendering rule the map widget itself follows.
        card.style.padding = '14px 16px';
        card.style.margin = '8px 0';
        card.style.borderRadius = '6px';
        card.style.font = '13px system-ui, sans-serif';
        card.style.color = 'var(--bowire-fg-muted, #6b7280)';
        card.style.background = 'var(--bowire-bg-elevated, rgba(120, 120, 120, 0.06))';
        card.style.border = '1px dashed var(--bowire-border-muted, rgba(120, 120, 120, 0.25))';

        var msg = document.createElement('span');
        msg.textContent = t('extensions.install') + ' ';
        card.appendChild(msg);

        var code = document.createElement('code');
        code.textContent = suggestion;
        code.style.padding = '2px 6px';
        code.style.borderRadius = '4px';
        code.style.background = 'var(--bowire-bg-code, rgba(0, 0, 0, 0.08))';
        code.style.fontFamily = 'ui-monospace, SFMono-Regular, Menlo, monospace';
        // Operator feedback — without a small inline margin the chip
        // butted straight up against the Copy button (reading as
        // "Kuestenlogik.Bowire.MapCopy"). 6 px is the minimum that
        // lets the eye separate the package id from the affordance.
        code.style.marginLeft = '6px';
        code.style.marginRight = '6px';
        card.appendChild(code);

        var copyBtn = document.createElement('button');
        copyBtn.type = 'button';
        copyBtn.textContent = t('extensions.copy');
        copyBtn.title = t('extensions.copyTitle');
        copyBtn.style.marginLeft = '8px';
        copyBtn.style.padding = '2px 8px';
        copyBtn.style.font = 'inherit';
        copyBtn.style.cursor = 'pointer';
        copyBtn.addEventListener('click', function () {
            try {
                if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
                    navigator.clipboard.writeText(suggestion).then(function () {
                        copyBtn.textContent = t('extensions.copied');
                        setTimeout(function () { copyBtn.textContent = t('extensions.copy'); }, 1200);
                    });
                }
            } catch { /* clipboard API unavailable — ignore */ }
        });
        card.appendChild(copyBtn);

        var tail = document.createElement('span');
        tail.textContent = ' ' + t('extensions.toRenderOnMap', { kind: kind });
        card.appendChild(tail);

        return card;
    }

    // Public-from-the-IIFE handles used by other fragments — kept on
    // the closure-local namespace so the existing window contract stays
    // minimal (just `BowireExtensions`).
    window.__bowireExtFramework = {
        markBuiltIn: bowireMarkBuiltIn,
        register: bowireRegisterExtension,
        mountWidgetsForMethod: bowireMountWidgetsForMethod,
        dispatchStreamMessage: bowireDispatchStreamMessage,
        // #1095 - a recorded stream played into a tab starts with no frames of an
        // earlier run of the method cached for late-mounting viewers.
        resetReplayCacheFor: bowireResetReplayCacheFor,
        recordSelectionSnapshot: bowireRecordSelectionSnapshot,
        clearEffectiveCache: bowireClearEffectiveCache,
        // Phase 4 — read-only accessor for the cached effective-schema
        // entries so the semantics-menu's companion-field suggester
        // can find already-marked siblings without re-fetching.
        effectiveCacheFor: bowireEffectiveCacheFor,
        fetchEffective: bowireFetchEffective,
        // Phase 3.1 — expose the preferred-extension lookup so the
        // workbench (render-main.js) can ask "which built-in viewer
        // handles coordinate.wgs84?" without having to walk byId itself.
        preferredExtension: bowirePreferredExtension,
        findPairingMatches: bowireFindPairingMatches,
        makeViewerCtx: bowireMakeViewerCtx,
        // #1083 — the same open an editor's ctx will carry.
        workbenchOpen: bowireWorkbenchOpen,
        // Read-only accessor for the current selection snapshot.
        currentSelection: function () { return bowireCurrentSelection; },
        // Phase 3-R — kicks off the external-bundle bootstrap. Init
        // calls this once after services are loaded so every declared
        // extension's JS lands before the first mountWidgetsForMethod.
        loadExternalExtensions: bowireLoadExternalExtensions,
        // Phase 3-R — placeholder-card factory exposed for tests +
        // future widget overrides. Returns a detached DOM node.
        renderPlaceholder: bowireRenderPlaceholder,
        // Phase 3-R — kind → package-id suggestion table. Read-only
        // for callers; framework consults it in mountWidgetsForMethod
        // when an unregistered kind shows up in the annotations.
        packageSuggestionFor: function (kind) {
            return bowirePackageSuggestions[kind] || null;
        },
        // Phase 4.1 — preferred split-default extension lookup.
        //
        // Core's render-main.js used to hardcode
        // `preferredExtension('coordinate.wgs84')` to find out
        // whether the active method should render in split or tab
        // mode. That coupled core to a specific kind (and to the
        // map widget). This helper walks every registered viewer +
        // asks the layout primitive whether its kind defaults to
        // a split layout, returning the first that does. The
        // workbench renderer iterates kinds that appear in the
        // cached effective annotations first (so the right
        // extension wins when multiple split-default kinds are
        // registered), then falls back to "any registered
        // split-default" for the pre-fetch render.
        //
        // Returns the extension record (id, kind, viewer, &c.) or
        // null when no split-default viewer is registered.
        preferredSplitExtensionForMethod: function (serviceId, methodId) {
            return bowirePreferredViewerForMethod(serviceId, methodId, true);
        },
        // #1084 — the viewer the response pane opens for this method,
        // whatever its default layout: a split-default one first (so the
        // map keeps winning where it applies), then any other. The
        // caller reads the layout from the user's saved choice or the
        // viewer's declared default. Null while the effective cache is
        // cold and when no registered viewer matches the method.
        preferredViewerExtensionForMethod: function (serviceId, methodId) {
            return bowirePreferredViewerForMethod(serviceId, methodId, true)
                || bowirePreferredViewerForMethod(serviceId, methodId, false);
        },
        // Phase 4.1 — response-tree extension hooks. The workbench
        // owns the JSON-tree DOM but defers per-kind decoration +
        // context-menu items to whichever extension registered
        // them. Core never imports kind-specific knowledge.
        runResponseTreeDecorators: function (opts) {
            for (var i = 0; i < bowireResponseTreeDecorators.length; i++) {
                try { bowireResponseTreeDecorators[i](opts); }
                catch (e) { console.error('[bowire-ext] tree decorator threw', e); }
            }
        },
        collectResponseTreeMenuItems: function (ctx) {
            var out = [];
            for (var i = 0; i < bowireResponseTreeMenuContributors.length; i++) {
                try {
                    var batch = bowireResponseTreeMenuContributors[i](ctx);
                    if (Array.isArray(batch)) {
                        for (var j = 0; j < batch.length; j++) out.push(batch[j]);
                    }
                } catch (e) { console.error('[bowire-ext] tree menu contributor threw', e); }
            }
            return out;
        },
        // Test seams
        _findPairingMatches: bowireFindPairingMatches,
        _findPairingHints: bowireFindPairingHints,
        _parentPath: bowireParentPath,
        // Phase 3.2 — pure-function test seam for the selection-mode
        // filter. Callers pass their own ledger so each invocation
        // simulates a single ctx's per-event state machine.
        _applySelectionMode: bowireApplySelectionMode
    };

    // Phase 4 — listen for the semantics-changed event the menu
    // dispatches after a successful write. Clear the effective-schema
    // cache so the next mountWidgetsForMethod / fetchEffective sees the
    // new resolution. Listening here (in extensions.js, not the menu
    // fragment) keeps the cache-internals private to the framework.
    document.addEventListener('bowire:semantics-changed', function () {
        bowireClearEffectiveCache();
    });

    // Phase 4 — every stream message also updates the workbench-local
    // discriminator + path catalogue so the scope picker can offer
    // "all message types in this method" without enumerating the
    // entire schema universe. The catalogue is a write-only sink from
    // here — the semantics-menu reads it through
    // `window.__bowireSemanticsCatalogue`.
    document.addEventListener('bowire:stream-message', function (evt) {
        var d = evt && evt.detail;
        if (!d || !d.service || !d.method) return;
        if (window.__bowireSemanticsMenu) {
            try {
                window.__bowireSemanticsMenu.recordSeenDiscriminator(
                    d.service, d.method, d.discriminator);
            } catch (e) { /* swallow */ }
        }
    });
