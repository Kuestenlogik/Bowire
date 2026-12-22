// @generated
// This file is the closing fragment of the assembled `wwwroot/bowire.js`
// bundle — the MSBuild step at compile-time concatenates every
// <BowireJsFragment> in `.csproj` into a single runtime file. This
// fragment closes the IIFE that prologue.js opens; per-file it has
// a stray `})();` at the bottom and is syntactically incomplete. The
// `@generated` marker above tells CodeQL (and other static analysers)
// to skip parse-level checks here — the assembled bundle is what
// actually runs in the browser.

    // #124 — Palette command extension API. Plugins / external scripts
    // register their own command-palette entries via this global so
    // the omnibox surfaces them under the "Commands" group. Each call
    // pushes onto a window-scoped array the suggestion builder reads
    // at search time.
    //
    // Shape:
    //   bowireRegisterPaletteCommand({
    //       id:       'myplugin:do-thing',          // stable for dedup / debug
    //       label:    'Do the thing',
    //       sublabel: 'Run myplugin.doThing()',     // optional
    //       icon:     'lightning',                  // catalog id, or raw SVG via { html }
    //       keywords: 'thing run myplugin',          // optional substring match haystack
    //       when:     function () { return ready; }, // optional guard
    //       run:      function () { /* … */ }
    //   })
    //
    // Idempotent on id: re-registering an id overwrites the prior
    // entry so a plugin hot-reload doesn't stack duplicates in the
    // palette.
    if (typeof window !== 'undefined') {
        if (!Array.isArray(window.__bowirePaletteCommands)) window.__bowirePaletteCommands = [];
        window.bowireRegisterPaletteCommand = function (cmd) {
            if (!cmd || typeof cmd.run !== 'function' || !cmd.label) return;
            var list = window.__bowirePaletteCommands;
            if (cmd.id) {
                var idx = list.findIndex(function (e) { return e.id === cmd.id; });
                if (idx >= 0) { list[idx] = cmd; return; }
            }
            list.push(cmd);
        };
        window.bowireUnregisterPaletteCommand = function (id) {
            var list = window.__bowirePaletteCommands;
            if (!Array.isArray(list) || !id) return;
            var idx = list.findIndex(function (e) { return e.id === id; });
            if (idx >= 0) list.splice(idx, 1);
        };
    }

    // ---- Init ----
    function init() {
        // #115 — check the app-version marker first so a major-bump
        // cosmetic reset (drawer-open / split-mode / rail-mode / …)
        // lands BEFORE any rendering reads those keys. Data and user
        // settings (theme, watch-interval) are untouched; see the
        // checkAppVersionMarker contract in prologue.js for the list.
        try { checkAppVersionMarker(); }
        catch (e) { console.warn('[bowire] version-marker check failed', e); }

        // #117 - resolve the language before anything renders. The catalogues
        // are embedded in the bundle, so this reads a stored preference and
        // the browser's language and picks one; nothing is fetched and
        // nothing can arrive late.
        try { loadLocale(); }
        catch (e) { console.warn('[bowire] locale resolution failed', e); }

        // #251 — the Shelf's document-level listeners (focus tracking and
        // drop acceptance) plus its pinned items. Wrapped like its
        // neighbours so a failure here cannot take the workbench down with
        // it; the shelf is an accessory, not a prerequisite.
        try { initShelf(); }
        catch (e) { console.warn('[bowire] shelf init failed', e); }

        // #682 — learn the host's secret-store prefixes early, so a code or
        // .http export holds {{vault.…}} back even before the first send.
        // Fire-and-forget: a failure retries on the next send.
        if (typeof loadSecretSourcePrefixes === 'function') loadSecretSourcePrefixes();

        // Apply stored theme preference (or auto → OS) immediately so
        // the first paint is correct. Replaces the old
        // `setAttribute('data-theme', config.theme)` hard-wire, which
        // ignored the saved user preference and didn't track OS theme
        // changes.
        applyTheme();

        // Keep Bowire in sync with OS dark-mode toggles while the
        // preference is 'auto'. When the user has explicitly pinned
        // dark or light, the OS change is ignored (matches typical
        // web-app expectations).
        try {
            var mq = window.matchMedia('(prefers-color-scheme: dark)');
            var handleMqChange = function () {
                if (themePreference === 'auto') {
                    applyTheme();
                    render();
                }
            };
            if (typeof mq.addEventListener === 'function') {
                mq.addEventListener('change', handleMqChange);
            } else if (typeof mq.addListener === 'function') {
                // Safari < 14 fallback
                mq.addListener(handleMqChange);
            }
        } catch { /* matchMedia not available — skip live tracking */ }

        document.addEventListener('keydown', function (e) {
            if (isExecuteChord(e)) {
                e.preventDefault();
                handleExecute();
                return;
            }

            // Ctrl/Cmd+B — toggle the sidebar. VS Code convention;
            // composes with the edge-chevron (pattern A), the rail-
            // icon double-click (pattern B), and the splitter
            // collapse-on-drag (pattern C). No-op on modes that
            // have no sidebar in the first place (handled inside
            // toggleSidebarCollapsed).
            if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey
                && (e.key === 'b' || e.key === 'B')) {
                e.preventDefault();
                toggleSidebarCollapsed();
                return;
            }

            // #1212 — Ctrl/Cmd+Shift+F enters and leaves focus mode.
            if (typeof focusModeIsChord === 'function' && focusModeIsChord(e)) {
                e.preventDefault();
                focusModeToggle();
                return;
            }

            // #154 Phase 3 — F1 opens the Help drawer at the topic
            // most relevant to the current rail mode. Esc closes it
            // when it's open and nothing else is competing for Esc.
            // Both no-ops when the Help package isn't installed
            // (helpAvailable === false from the boot probe).
            if (e.key === 'F1' && helpAvailable && typeof helpOpenDrawer === 'function') {
                e.preventDefault();
                helpOpenDrawer();
                return;
            }
            // #296 — Esc closes the global Trash drawer first. It's
            // a modal overlay so it gets priority over the other Esc
            // bindings; without this the operator has to click the
            // backdrop or the close X.
            if (e.key === 'Escape'
                && typeof globalTrashOpen !== 'undefined' && globalTrashOpen
                && !searchSuggestionsOpen) {
                e.preventDefault();
                globalTrashOpen = false;
                render();
                return;
            }
            // #324 — Esc leaves the Help rail (back to the rail the
            // operator came from, or Home as the safe default). Esc
            // is still spammable for the omnibox / streaming-stop
            // when Help isn't the active surface, so the guard is
            // narrowed to the rail-active case.
            if (e.key === 'Escape' && railMode === 'help'
                && typeof helpCloseDrawer === 'function'
                && !searchSuggestionsOpen) {
                e.preventDefault();
                helpCloseDrawer();
                return;
            }

            // #127 — Cmd/Ctrl+S Force-Flush. Writes every persist*()
            // slot in one sweep so the operator can pin the current
            // state without waiting for the throttled autosave path.
            // The browser's native Cmd+S (save page as) is intercepted;
            // the workbench surface is dynamic and 'save page' has no
            // useful semantics here anyway.
            if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey
                && (e.key === 's' || e.key === 'S')) {
                e.preventDefault();
                flushAllPersists();
                return;
            }

            // #166 — Ctrl/Cmd+/ opens the keyboard shortcut sheet so
            // the operator can discover every binding without
            // hunting through code or docs. Same chord as VS Code /
            // GitHub / Slack — universal "show me the shortcuts"
            // convention. Esc / Cmd+/ closes; see the keydown branch
            // below.
            if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey
                && e.key === '/') {
                e.preventDefault();
                shortcutSheetOpen = !shortcutSheetOpen;
                render();
                return;
            }

            // #168 — Ctrl/Cmd+Z and Ctrl/Cmd+Shift+Z: workbench-wide
            // undo / redo across rails. Skip when focus is in a text-
            // edit context so the browser's per-input undo keeps
            // working unmolested.
            if ((e.ctrlKey || e.metaKey) && !e.altKey
                && (e.key === 'z' || e.key === 'Z')) {
                var tgt = e.target;
                var tag = tgt && tgt.tagName ? tgt.tagName : '';
                var isEditable = tag === 'INPUT' || tag === 'TEXTAREA'
                    || tag === 'SELECT' || (tgt && tgt.isContentEditable);
                if (isEditable) return;
                e.preventDefault();
                if (e.shiftKey) {
                    if (typeof redoLastAction === 'function') {
                        var r = redoLastAction();
                        if (r) {
                            if (typeof toast === 'function') toast(t('actionLog.redone', { title: r.title }), 'info');
                            render();
                        } else if (typeof toast === 'function') {
                            toast(t('actionLog.nothingToRedo'), 'info');
                        }
                    }
                } else {
                    if (typeof undoLastAction === 'function') {
                        var u = undoLastAction();
                        if (u) {
                            if (typeof toast === 'function') toast(t('actionLog.undone', { title: u.title }), 'info');
                            render();
                        } else if (typeof toast === 'function') {
                            toast(t('actionLog.nothingToUndo'), 'info');
                        }
                    }
                }
                return;
            }

            // #192 (B) — Ctrl/Cmd+Shift+U: quick-add a URL or schema
            // reference to the active workspace without navigating
            // the Workspaces rail / Sources rail / hunting for a +
            // button. Pops the same prompt the Sources tree node's +
            // affordance uses. No-op if no active workspace exists
            // or the helper hasn't loaded yet (defensive).
            if ((e.ctrlKey || e.metaKey) && e.shiftKey && !e.altKey
                && (e.key === 'u' || e.key === 'U')) {
                e.preventDefault();
                var aw = (typeof activeWorkspace === 'function') ? activeWorkspace() : null;
                if (aw && typeof _quickAddUrlToWorkspace === 'function') {
                    _quickAddUrlToWorkspace(aw);
                }
                return;
            }

            // #124 Cmd/Ctrl+K — open the command palette omnibox.
            // Same input as the topbar palette; this shortcut focuses
            // it from anywhere and pops the suggestion dropdown so
            // operators can search methods, recordings, mocks, and
            // rail-mode jumps without reaching for the mouse.
            if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey
                && (e.key === 'k' || e.key === 'K')) {
                e.preventDefault();
                searchSuggestionsOpen = true;
                searchSuggestionIndex = 0;
                render();
                afterRender(function () {
                    var input = document.getElementById('bowire-command-palette-input');
                    if (input) {
                        input.focus();
                        input.select();
                    }
                });
                return;
            }

            // Ctrl/Cmd+Shift+A — toggle the AI drawer (#90). Shift is in
            // the chord deliberately: Ctrl+A is "select all" inside text
            // inputs and we don't want to steal it.
            if ((e.ctrlKey || e.metaKey) && e.shiftKey
                && (e.key === 'A' || e.key === 'a')) {
                e.preventDefault();
                aiDrawerOpen = !aiDrawerOpen;
                try { localStorage.setItem('bowire_ai_drawer_open', aiDrawerOpen ? '1' : '0'); } catch { /* ignore */ }
                // #299 — opening via shortcut also makes Assistant the
                // active tab in the unified right-side drawer.
                if (aiDrawerOpen) {
                    rightDrawerActiveTab = 'assistant';
                    try { localStorage.setItem('bowire_right_drawer_active_tab', 'assistant'); } catch { /* ignore */ }
                }
                render();
                return;
            }

            // Ctrl/Cmd+Alt+\ — toggle the request/response split
            // orientation (#135). Browser-style: '\' lives on the
            // same key as '|' on US/EU keyboards, mirrors the
            // 'split editor' chord most editors use.
            // #251 — Ctrl/Cmd+Shift+C puts the focused field's value on the
            // shelf. One chord away from the copy that still goes to the OS
            // clipboard, and deliberately not overriding it: the shelf is
            // additive, so the reflex every operator already has must keep
            // working untouched.
            if ((e.ctrlKey || e.metaKey) && e.shiftKey && (e.key === 'C' || e.key === 'c')) {
                e.preventDefault();
                if (typeof shelfAddFromFocus === 'function') shelfAddFromFocus();
                return;
            }

            if ((e.ctrlKey || e.metaKey) && e.altKey && e.key === '\\') {
                e.preventDefault();
                // #250 — the chord flips between the two concrete
                // layouts and deliberately skips Auto: a shortcut is for
                // "show me the other one now", and Auto answers a
                // different question. Auto is reachable from the button's
                // cycle and its right-click menu. The write lands on the
                // active tab, like every other way of changing it.
                var chordFrom = (typeof currentSplitMode === 'function')
                    ? currentSplitMode() : splitMode;
                setCurrentSplitMode(chordFrom === 'horizontal' ? 'vertical' : 'horizontal');
                render();
                return;
            }

            // #143 Phase 3 — Del / Backspace on a list sidebar with
            // a non-empty selection moves the selection to trash.
            // Falls back to the row that the rail-mode list has
            // visually selected (recordingManagerSelectedId etc.)
            // when the multi-select set is empty. Skip when typing
            // in a text field so the chord doesn't intercept real
            // editing.
            var inTextForDel = document.activeElement
                && (/^(INPUT|TEXTAREA|SELECT)$/i.test(document.activeElement.tagName)
                    || document.activeElement.isContentEditable);
            if (!inTextForDel && (e.key === 'Delete' || e.key === 'Backspace')) {
                if (railMode === 'recordings' && typeof recordingsSelected !== 'undefined') {
                    var rIds = recordingsSelected.size > 0
                        ? Array.from(recordingsSelected)
                        : (recordingManagerSelectedId ? [recordingManagerSelectedId] : []);
                    if (rIds.length > 0) {
                        e.preventDefault();
                        var rRemoved = [];
                        rIds.forEach(function (id) {
                            var idx = recordingsList.findIndex(function (r) { return r.id === id; });
                            if (idx < 0) return;
                            rRemoved.push({ entry: recordingsList[idx], originalIdx: idx, deletedAt: Date.now() });
                            recordingsList.splice(idx, 1);
                            if (recordingManagerSelectedId === id) recordingManagerSelectedId = null;
                            if (recordingActiveId === id) recordingActiveId = null;
                        });
                        for (var rk = rRemoved.length - 1; rk >= 0; rk--) recordingsTrash.unshift(rRemoved[rk]);
                        recordingsSelected.clear();
                        recordingsSelectionAnchor = null;
                        if (typeof persistRecordings === 'function') persistRecordings();
                        persistRecordingsTrash();
                        toast(rRemoved.length + ' recording' + (rRemoved.length === 1 ? '' : 's') + ' moved to trash', 'success');
                        render();
                        return;
                    }
                }
                // Collections rail retired (v2.1) — Delete/Backspace on
                // the standalone Collections sidebar is gone. The
                // Workspaces-rail collection leaf has its own per-row
                // delete affordance via the tree's context menu.
            }

            // Ctrl/Cmd+Shift+S — toggle the Security drawer (#111).
            // Paired with the AI shortcut for muscle-memory consistency.
            if ((e.ctrlKey || e.metaKey) && e.shiftKey
                && (e.key === 'S' || e.key === 's')) {
                e.preventDefault();
                securityDrawerOpen = !securityDrawerOpen;
                try { localStorage.setItem('bowire_security_drawer_open', securityDrawerOpen ? '1' : '0'); } catch { /* ignore */ }
                render();
                return;
            }

            // #123 — tab keyboard shortcuts. Ignored while the user is
            // typing in an input / textarea / contenteditable so the
            // chords don't intercept normal text editing.
            var inText = document.activeElement
                && (/^(INPUT|TEXTAREA|SELECT)$/i.test(document.activeElement.tagName)
                    || document.activeElement.isContentEditable);
            // Ctrl/Cmd+T — new (freeform) tab. T alone is browser
            // 'new tab'; Shift+ makes it ours without breaking the
            // browser shortcut for users who want it.
            if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey
                && (e.key === 't' || e.key === 'T')
                && !inText) {
                e.preventDefault();
                startFreeformRequest();
                return;
            }
            // Ctrl/Cmd+W — close the active tab. Skip when no tabs
            // are open so the browser's close-window stays available.
            if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey
                && (e.key === 'w' || e.key === 'W')
                && requestTabs.length > 0 && activeTabId !== null) {
                e.preventDefault();
                closeTab(activeTabId);
                return;
            }
            // Ctrl+Tab / Ctrl+Shift+Tab — cycle the tabs of the focused
            // pane (#250: the other pane's strip is its own ring).
            var stripTabs = paneTabs(focusedPane());
            if (e.ctrlKey && !e.metaKey && !e.altKey && e.key === 'Tab'
                && stripTabs.length >= 2) {
                e.preventDefault();
                var idx = -1;
                for (var ti = 0; ti < stripTabs.length; ti++) {
                    if (stripTabs[ti].id === activeTabId) { idx = ti; break; }
                }
                if (idx < 0) idx = 0;
                var nextIdx = e.shiftKey
                    ? (idx - 1 + stripTabs.length) % stripTabs.length
                    : (idx + 1) % stripTabs.length;
                switchTab(stripTabs[nextIdx].id);
                return;
            }
            // Ctrl+1..9 — jump to the Nth tab of the focused pane.
            if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey
                && /^[1-9]$/.test(e.key) && !inText) {
                var pos = parseInt(e.key, 10) - 1;
                if (pos < stripTabs.length) {
                    e.preventDefault();
                    switchTab(stripTabs[pos].id);
                    return;
                }
            }
            // #250 Phase 2 — Alt+1..3 focuses pane 1..3. Ctrl+1..9 stays
            // with the tabs above: moving it would break a shortcut people
            // already have in their hands. On macOS Option+digit types a
            // character (¡ ™ £) in a text field, so there it only acts
            // outside one; Windows and Linux type nothing and it acts
            // everywhere. `e.code` rather than `e.key`, because with Option
            // held `e.key` is the character, not the digit.
            if (e.altKey && !e.ctrlKey && !e.metaKey && !e.shiftKey
                && /^Digit[1-9]$/.test(e.code || '')) {
                var isMac = /Mac|iPhone|iPad/.test(navigator.platform || '');
                var paneTarget = requestPanes[parseInt(e.code.slice(5), 10) - 1];
                if (paneTarget && !(isMac && inText)) {
                    e.preventDefault();
                    focusPane(paneTarget.id);
                    return;
                }
            }
            // #250 — Ctrl/Cmd+\ splits the active tab along the row (or
            // moves it on to the next pane when it cannot open one).
            // Ctrl/Cmd+Alt+\ is the within-tab split cycle; this one has
            // no Alt.
            if ((e.ctrlKey || e.metaKey) && !e.altKey && !e.shiftKey
                && e.key === '\\' && activeTabId !== null) {
                e.preventDefault();
                splitTabRight(activeTabId);
                return;
            }

            // #289 / #293 — Ctrl/Cmd+L: open the Compose rail with a
            // fresh request-builder tab. Browsers normally bind Ctrl+L
            // to focus the address bar; the preventDefault() keeps that
            // from happening and routes the operator into the
            // workbench's own URL bar instead. inText guard so a half-
            // typed URL in another input isn't interrupted.
            //
            // Pre-#293 this called startHoppRequest() which lived
            // inside Discover; now it routes through the Compose rail's
            // own tab strip so the operator's discovered-method view
            // isn't clobbered.
            if ((e.ctrlKey || e.metaKey) && !e.shiftKey && !e.altKey
                && (e.key === 'l' || e.key === 'L')
                && !inText
                && typeof gotoComposeAndSpawn === 'function') {
                e.preventDefault();
                gotoComposeAndSpawn();
                // Defer focus to the next frame so the freshly-rendered
                // input is in the DOM by the time we reach for it.
                afterRender(function () {
                    var inp = document.querySelector('.bowire-request-builder-url-input');
                    if (inp) inp.focus();
                });
                return;
            }

            // Esc: close overlay, stop streaming, or disconnect channel
            if (e.key === 'Escape') {
                // #281 — Guided tour Esc handler. Lands FIRST so the
                // overlay-modal eats Esc before anything else (palette,
                // overflow popovers, &c.) — same priority ordering as
                // the global Trash drawer below.
                if (typeof window !== 'undefined'
                    && typeof window.bowireTourIsRunning === 'function'
                    && window.bowireTourIsRunning()) {
                    e.preventDefault();
                    if (typeof window.bowireStopTour === 'function') {
                        window.bowireStopTour();
                    }
                    return;
                }
                if (shortcutSheetOpen) {
                    shortcutSheetOpen = false;
                    render();
                    return;
                }
                if (searchSuggestionsOpen) {
                    searchSuggestionsOpen = false;
                    searchQuery = '';
                    render();
                    return;
                }
                if (topbarOverflowOpen) {
                    topbarOverflowOpen = false;
                    render();
                    return;
                }
                // #297 — Esc dismisses the responsive topbar overflow.
                // Same ordering as the legacy ⋮ menu above so a single
                // Esc reliably closes whichever overflow is open.
                if (typeof topbarRightOverflowOpen !== 'undefined' && topbarRightOverflowOpen) {
                    topbarRightOverflowOpen = false;
                    render();
                    return;
                }
                if (workspaceMenuOpen) {
                    workspaceMenuOpen = false;
                    render();
                    return;
                }
                // #143 Phase 3 — Esc clears any in-progress
                // multi-select on the active list sidebar.
                if ((typeof sourcesSelected !== 'undefined' && sourcesSelected.size > 0)) {
                    sourcesSelected.clear();
                    sourcesSelectionAnchor = null;
                    render();
                    return;
                }
                if ((typeof recordingsSelected !== 'undefined' && recordingsSelected.size > 0)
                    || (typeof collectionsSelected !== 'undefined' && collectionsSelected.size > 0)) {
                    if (typeof recordingsSelected !== 'undefined') {
                        recordingsSelected.clear();
                        recordingsSelectionAnchor = null;
                    }
                    if (typeof collectionsSelected !== 'undefined') {
                        collectionsSelected.clear();
                        collectionsSelectionAnchor = null;
                    }
                    render();
                    return;
                }
                if (aboutOpen) {
                    closeAbout();
                    return;
                }
                if (settingsOpen) {
                    closeSettings();
                    return;
                }
                // recordingManagerOpen / collectionManagerOpen /
                // mocksManagerOpen modal branches dropped in
                // #133 Phase 3 — those surfaces are rail modes.
                // Esc on a rail mode falls through to the default
                // (no-op or the streaming/channel branches below).
                // envManagerOpen modal removed — envs are inline now
                if (showShortcutsOverlay) {
                    showShortcutsOverlay = false;
                    renderShortcutsOverlay();
                    return;
                }
                // Restore a maximized widget pane (map widget, future
                // viewers) before stop-streaming so a user mashing Esc
                // to "make this small again" doesn't accidentally kill
                // the live stream too. CSS toggle only, no render() —
                // see the maximize-button click handler in render-main.js
                // for why a full render would dispose the live widget.
                if (widgetPaneMaximized) {
                    widgetPaneMaximized = false;
                    // The maximised one: with a viewer in each pane of a
                    // split work area, the first in the document may not be it.
                    var maxPane = document.querySelector('.bowire-widget-pane.is-maximized');
                    if (maxPane) maxPane.classList.remove('is-maximized');
                    var maxBtn = maxPane && maxPane.querySelector('.bowire-widget-pane-maximize');
                    if (maxBtn) {
                        // Same SVG path bowireLayoutIcon('maximize')
                        // produces — inlined because the icon helper
                        // lives in render-main.js's IIFE and isn't
                        // reachable from here.
                        maxBtn.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">'
                            + '<polyline points="4 9 4 4 9 4"/>'
                            + '<polyline points="20 9 20 4 15 4"/>'
                            + '<polyline points="20 15 20 20 15 20"/>'
                            + '<polyline points="4 15 4 20 9 20"/>'
                            + '</svg>';
                        maxBtn.title = t('init.maximizeWidget');
                    }
                    return;
                }
                // #1212 — Esc leaves focus mode, before it would stop a
                // stream, unless a surface holds the key: an armed control
                // panel disarms first (its own listener), and the next Esc
                // leaves. An Esc a field already used (the palette input
                // closing itself, a stick re-centring) is spent, too.
                var focusEsc = typeof focusEscAction === 'function'
                    ? focusEscAction(focusMode, e.defaultPrevented || focusEscHeld()) : 'none';
                if (focusEsc !== 'none') {
                    if (focusEsc === 'leave') {
                        e.preventDefault();
                        focusModeSet(false);
                    }
                    return;
                }
                var S = activeState();
                if (S.isExecuting && S.sseSource) {
                    stopStreaming();
                    render();
                    return;
                }
                if (S.duplexConnected) {
                    channelDisconnect();
                    return;
                }
                return;
            }

            // Skip single-key shortcuts when focused on input or textarea
            var tag = document.activeElement && document.activeElement.tagName;
            if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return;

            // Every shortcut below is a key on its own. Ctrl+R, Ctrl+F,
            // Cmd+T, Alt+J belong to the browser - see isPlainKeypress.
            if (!isPlainKeypress(e)) return;

            if (e.key === '?') {
                e.preventDefault();
                toggleShortcutsOverlay();
                return;
            }

            if (e.key === '/') {
                e.preventDefault();
                // The search lives in the topbar command palette now.
                // Fall back to the old class selector in case any
                // embedded host still has the legacy sidebar search
                // markup somewhere.
                var searchInput = document.getElementById('bowire-command-palette-input')
                    || $('.bowire-search-input');
                if (searchInput) searchInput.focus();
                return;
            }

            if (e.key === 't') {
                e.preventDefault();
                // Cycle through the same three states as the click on
                // the theme toggle button: auto → dark → light → auto.
                // Goes through setThemePreference so localStorage and
                // the CSS data-theme attribute stay in sync.
                var curPref = themePreference;
                var nextPref = curPref === 'auto' ? 'dark'
                             : curPref === 'dark' ? 'light'
                             : 'auto';
                setThemePreference(nextPref);
                render();
                return;
            }

            if (e.key === 'f') {
                e.preventDefault();
                var S2 = activeState();
                if (S2.requestInputMode === 'form') {
                    syncFormToJson(S2);
                    S2.requestInputMode = 'json';
                } else {
                    syncJsonToForm(S2);
                    S2.requestInputMode = 'form';
                }
                render();
                return;
            }

            if (e.key === 'r') {
                e.preventDefault();
                repeatLastCall();
                return;
            }

            // Vim-style method navigation through the sidebar's flat
            // visible list. j moves forward, k moves backward, both
            // wrap. Skipped automatically when focus is in an input
            // (covered by the early-return at the top of this block)
            // so typing j or k into the search field still works.
            if (e.key === 'j' || e.key === 'J') {
                e.preventDefault();
                navigateMethodSequence(1);
                return;
            }
            if (e.key === 'k' || e.key === 'K') {
                e.preventDefault();
                navigateMethodSequence(-1);
                return;
            }
        });

        // Clean up open channels on page navigation
        window.addEventListener('beforeunload', function () {
            if (activeState().duplexConnected) channelDisconnect();
        });

        // Global outside-click handler for popups that don't need to
        // self-close: protocol filter popup and command-palette
        // suggestions dropdown. Both use stopPropagation inside their
        // own item handlers, so any click that reaches document is by
        // definition outside. The command palette also closes on
        // clicks outside the palette wrapper, which lets the user
        // dismiss the dropdown by clicking anywhere in the main pane.
        document.addEventListener('click', function (e) {
            var changed = false;
            if (protocolFilterOpen) {
                protocolFilterOpen = false;
                changed = true;
            }
            if (searchSuggestionsOpen) {
                // Keep the dropdown open when the user is clicking
                // inside the command-palette wrapper (e.g. the input
                // itself or the dropdown items). Also exclude the
                // trigger button: its onClick fires before this
                // bubble-phase handler, so without the exclusion the
                // very click that OPENS the palette would close it on
                // the same event tick.
                var palette = document.getElementById('bowire-topbar-palette');
                var trigger = document.getElementById('bowire-omnibox-trigger');
                var inPalette = palette && palette.contains(e.target);
                var onTrigger = trigger && trigger.contains(e.target);
                if (!inPalette && !onTrigger) {
                    searchSuggestionsOpen = false;
                    changed = true;
                }
            }
            if (topbarOverflowOpen) {
                // Same idea: clicks inside the overflow button or its
                // menu keep it open; clicks anywhere else close it.
                var ovBtn = document.getElementById('bowire-topbar-overflow');
                var ovMenu = document.querySelector('.bowire-topbar-overflow-menu');
                var inside = (ovBtn && ovBtn.contains(e.target)) || (ovMenu && ovMenu.contains(e.target));
                if (!inside) {
                    topbarOverflowOpen = false;
                    changed = true;
                }
            }
            if (workspaceMenuOpen) {
                var wsBtn = document.getElementById('bowire-workspace-chip');
                var wsMenu = document.querySelector('.bowire-workspace-menu');
                var wsInside = (wsBtn && wsBtn.contains(e.target)) || (wsMenu && wsMenu.contains(e.target));
                if (!wsInside) {
                    workspaceMenuOpen = false;
                    changed = true;
                }
            }
            // Freeform builder protocol picker — same outside-click
            // contract as the other popovers above. The button + menu
            // both have stopPropagation on their own handlers so any
            // click that bubbles to document is by definition outside.
            if (typeof freeformProtocolPickerOpen !== 'undefined' && freeformProtocolPickerOpen) {
                var protoBtnEl = document.getElementById('bowire-freeform-protocol-btn');
                var protoMenuEl = document.querySelector('.bowire-freeform-proto-menu');
                var protoInside = (protoBtnEl && protoBtnEl.contains(e.target))
                    || (protoMenuEl && protoMenuEl.contains(e.target));
                if (!protoInside) {
                    freeformProtocolPickerOpen = false;
                    changed = true;
                }
            }
            // Recording detail pane: Export ▾ split-button popup.
            // Re-resolved at click time, not via closure capture
            // (Memory: morphdom-stale-handler-pitfall).
            if (typeof recordingExportMenuOpenId !== 'undefined' && recordingExportMenuOpenId != null) {
                var reBtn = document.querySelector('.bowire-recording-action-export');
                var reMenu = document.querySelector('.bowire-recording-export-menu');
                var reInside = (reBtn && reBtn.contains(e.target))
                    || (reMenu && reMenu.contains(e.target));
                if (!reInside) {
                    recordingExportMenuOpenId = null;
                    changed = true;
                }
            }
            // #164 v3 — Rail overflow '…' popover. Closes on any
            // outside click; the button + popover are siblings inside
            // the rail, both checked so clicking either keeps it open.
            if (typeof railOverflowOpen !== 'undefined' && railOverflowOpen) {
                var roBtn = document.getElementById('bowire-rail-overflow-btn');
                var roPop = document.getElementById('bowire-rail-overflow-popover');
                var roInside = (roBtn && roBtn.contains(e.target))
                    || (roPop && roPop.contains(e.target));
                if (!roInside) {
                    railOverflowOpen = false;
                    changed = true;
                }
            }
            // #250 — split-mode picker. The button is inside the wrap
            // alongside the menu, so testing the wrap covers both and a
            // right-click on the button never closes what it just opened.
            if (typeof splitModeMenuOpen !== 'undefined' && splitModeMenuOpen) {
                var smWrap = document.querySelector('.bowire-split-mode-wrap');
                if (!(smWrap && smWrap.contains(e.target))) {
                    splitModeMenuOpen = false;
                    changed = true;
                }
            }
            // #249 Phase 2 — "add a rail" picker. Same outside-click rule
            // as the overflow popover above; it is a separate popover
            // because it answers a different question (what could be here)
            // and so can never be open at the same time.
            if (typeof railAddOpen !== 'undefined' && railAddOpen) {
                var raBtn = document.getElementById('bowire-rail-add-btn');
                var raPop = document.getElementById('bowire-rail-add-popover');
                var raInside = (raBtn && raBtn.contains(e.target))
                    || (raPop && raPop.contains(e.target));
                if (!raInside) {
                    railAddOpen = false;
                    changed = true;
                }
            }
            // #297 — Topbar right-cluster overflow popover. Closes on
            // any outside click; the ⋮ button + popover are siblings
            // inside bowire-topbar-right, both checked so clicking
            // either keeps it open.
            if (typeof topbarRightOverflowOpen !== 'undefined' && topbarRightOverflowOpen) {
                var troBtn = document.getElementById('bowire-topbar-right-overflow-btn');
                var troPop = document.getElementById('bowire-topbar-right-overflow-popover');
                var troInside = (troBtn && troBtn.contains(e.target))
                    || (troPop && troPop.contains(e.target));
                if (!troInside) {
                    topbarRightOverflowOpen = false;
                    changed = true;
                }
            }
            // #296 — method header "Add to…" popup. Closes on any
            // outside click; menu's own click handler stops propagation
            // so clicks on items don't double-close before the action
            // runs.
            if (methodAddToMenuOpen) {
                var addToBtn = document.getElementById('bowire-header-addto-btn');
                var addToMenu = document.querySelector('.bowire-header-addto-menu');
                var addToInside = (addToBtn && addToBtn.contains(e.target))
                    || (addToMenu && addToMenu.contains(e.target));
                if (!addToInside) {
                    methodAddToMenuOpen = false;
                    changed = true;
                }
            }
            if (changed) render();
        });

        // Load environments + recordings from disk in parallel so the env
        // selector and recordings list both reflect ~/.bowire/* on first
        // render. Both have an in-memory fall-back from localStorage if the
        // disk fetch fails.
        // Load collections from disk too (#30) -- localStorage stays the
        // in-flight cache, the GET below promotes the canonical disk
        // state into it when present.
        collectionsList = loadCollections();
        loadCollectionsFromDisk().then(function () { render(); });

        // #95 - the header library is workspace-scoped and small, so it
        // loads straight from localStorage with no disk round-trip. A
        // workspace switch reloads the page (see switchWorkspace), so
        // once at boot is enough.
        loadHeaderLibrary();

        // #1059 — the method scripts from the workspace's scripts.json.
        if (typeof loadMethodScriptsFromDisk === 'function') {
            loadMethodScriptsFromDisk().then(function () { render(); });
        }

        // Load flows from localStorage. `loadFlows` lives in the Flows
        // package (Kuestenlogik.Bowire.Flows) — embedded hosts that
        // don't reference that package legitimately ship without it,
        // so guard the call and leave `flowsList` undefined (the
        // prologue.js consumers already `typeof flowsList === 'undefined'`
        // around it). Without this guard, boot crashes with
        // `ReferenceError: loadFlows is not defined` before the
        // workbench ever reaches `bowire-app-ready`.
        if (typeof loadFlows === 'function') {
            flowsList = loadFlows();
            // #641 — and then reconcile with the file, the way collections
            // do. Guarded separately: an older Flows package ships loadFlows
            // without the disk half, and boot must not depend on the two
            // arriving together.
            if (typeof loadFlowsFromDisk === 'function') {
                loadFlowsFromDisk().then(function () { render(); });
            }
        }

        // Phase 3-R — kick off the external-extension bootstrap. Each
        // discovered extension's JS bundle + optional stylesheet
        // dynamic-loads in parallel; the framework's
        // `mountWidgetsForMethod` path waits on this implicitly through
        // the registration cache (a registered extension is mountable;
        // an unregistered one renders the placeholder card). We don't
        // block the first render on it — extensions are an enhancement,
        // and the workbench's core surface (sidebar, request form, …)
        // ships work without them.
        if (window.__bowireExtFramework
            && typeof window.__bowireExtFramework.loadExternalExtensions === 'function') {
            try {
                var extLoad = window.__bowireExtFramework.loadExternalExtensions();
                // Bug 2 — re-render after the async extension bundles land
                // so any response pane that rendered while
                // `bowireExtensions.byId` was still empty (race: user
                // invoked a method before maplibre.js finished
                // dynamic-loading) picks up the now-registered viewer on
                // the next pass. Without this, `preferredSplitExtensionForMethod`
                // returned null at first render → fell through to the
                // legacy placeholder branch (no tab strip, no widget),
                // and the response pane stayed in that broken state
                // until some unrelated render() happened to fire later.
                // Also refresh the Settings dialog when it's already
                // open on the Plugins tab so the "Installed UI extensions"
                // section flips from "Suggested" to "Installed" the
                // moment the framework finishes its bootstrap fetch.
                if (extLoad && typeof extLoad.then === 'function') {
                    extLoad.then(function () {
                        try { if (typeof render === 'function') render(); } catch { /* render is defined later in bundle on cold boot */ }
                        try {
                            if (typeof settingsOpen !== 'undefined' && settingsOpen
                                && typeof renderSettingsDialog === 'function') {
                                renderSettingsDialog();
                            }
                        } catch { /* settings IIFE not in scope on cold boot */ }
                    });
                }
            }
            catch (e) { console.warn('[bowire-ext] bootstrap failed', e); }
        }

        // #127 — capability probe for the workspace-folder open
        // action. Embedded hosts get { available: false } back so the
        // save-pill click is gated off (the host is typically a
        // production server). Single fire-and-forget GET; failure
        // leaves canOpenWorkspaceFolder at its boot default of false.
        fetch(config.prefix + '/api/workspace/can-open-folder')
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (data) {
                if (data && data.available) {
                    canOpenWorkspaceFolder = true;
                    render();
                }
            })
            .catch(function () { /* leave false */ });

        // #172 — .bowire/project.json auto-discovery probe. When the
        // standalone tool serves a repository that ships a checked-in
        // project manifest, the host walks UP from its working directory
        // and returns the declared sources / suites / security. We surface
        // a single non-blocking toast naming the project + its source
        // count so the operator knows the repo's own API config was
        // picked up. No manifest → 200 {found:false} → silent no-op
        // (#1054: a 404 logged a failed request on every clean start).
        fetch(config.prefix + '/api/project')
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (data) {
                if (!data || !data.found) return;
                discoveredProject = data;
                var srcCount = Array.isArray(data.sources) ? data.sources.length : 0;
                // r.title / u.title above and this project name are operator data;
                // only the sentence around them is Bowire's.
                var label = data.name ? ('“' + data.name + '”') : t('project.thisRepository');
                if (typeof toast === 'function') {
                    toast(t(srcCount === 1 ? 'project.loaded.one' : 'project.loaded.many',
                        { name: label, count: srcCount }), 'info');
                }
            })
            .catch(function () { /* no manifest / offline host → no-op */ });

        // #154 Phase 1 — in-app help capability probe. Returns true
        // when an IBowireHelpProvider is registered (i.e. the
        // Kuestenlogik.Bowire.Help package is installed). When
        // false, Help affordances render disabled with an install
        // hint — see render-env-auth.js topbar overflow.
        // #1065 — only a host with the Help package is asked; one without
        // it would answer 404, and the console would call that an error.
        if (hasFeature('help')) fetch(config.prefix + '/api/help/available')
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (data) {
                if (data && data.available) {
                    helpAvailable = true;
                    render();
                }
            })
            .catch(function () { /* leave false */ });

        // #125 Phase 2 — vars-autocomplete dropdown installs once
        // at boot; sits on document-level listeners so it covers
        // every dynamically-mounted text input/textarea without
        // per-field wiring.
        try { installVarsAutocomplete(); } catch (e) { console.warn('[vars-ac] install failed', e); }
        // #125 Phase 2 v2 — chip overlay attaches lazily on focus
        // so dynamically-mounted forms get coverage without
        // per-field wiring. Skip eligible fields by setting
        // data-bowire-no-vars-chip="1".
        try { installVarsChips(); } catch (e) { console.warn('[vars-chips] install failed', e); }

        // `loadRecordingsFromDisk` lives in the Recordings package
        // (Kuestenlogik.Bowire.Recordings) — embedded hosts that
        // don't reference it would otherwise crash boot with
        // `ReferenceError: loadRecordingsFromDisk is not defined`.
        // Guard + skip; the rail's UI surface is also rail-gated so
        // the missing list is invisible to the operator.
        // #646 — the workspace inventory reconciles FIRST, and everything
        // workspace-scoped waits for it. wsKey() routes on
        // activeWorkspaceId, so hydrating in parallel would read one
        // workspace's storage under another's id whenever the server's list
        // disagreed with the browser's — which is precisely the case this
        // exists to handle (a second machine, or a second identity in the
        // same browser profile).
        var bootHydrators = [
            (typeof reconcileWorkspaceInventory === 'function'
                ? reconcileWorkspaceInventory()
                : Promise.resolve()
            ).then(function () {
                var scoped = [loadEnvironmentsFromDisk()];
                if (typeof loadRecordingsFromDisk === 'function') {
                    scoped.push(loadRecordingsFromDisk());
                }
                return Promise.allSettled(scoped);
            }),
        ];
        Promise.allSettled(bootHydrators).finally(function () {
            render();

            // #145 Phase 1 — once recordings + envs are hydrated,
            // scan the active workspace for legacy ${name} usage and
            // surface the soft-deprecation toast (sticky; user picks
            // Snooze or Dismiss). Snooze marker is workspace-scoped,
            // so switching workspaces re-checks per-workspace.
            try { showLegacyVarsToastIfNeeded(); }
            catch (e) { console.warn('[vars-deprecation] toast failed', e); }

            // #193 Phase 2 — workspace pin check against the loaded
            // protocol registry. Fires once per boot (workspace
            // switching does a full reload, so the next workspace
            // hits this same path on the fresh page). Async + side-
            // effect free if no pins are declared.
            try {
                if (typeof triggerWorkspacePinCheck === 'function'
                    && typeof activeWorkspaceId !== 'undefined'
                    && activeWorkspaceId) {
                    triggerWorkspacePinCheck(activeWorkspaceId);
                }
            } catch (e) { console.warn('[pin-check] workspace check failed', e); }

            // #196 Phase 2.4 — git-backed FS-watch subscriber.
            // Opens an EventSource against /api/workspace/events for
            // the active workspace's storageRoot (when set + storage
            // mode is 'disk'). On any event surfaces a sticky toast
            // with a "Reload" action. Embedded hosts that didn't wire
            // the runtime get a 501 from the endpoint; the subscriber
            // closes cleanly without nagging.
            try {
                if (typeof startWorkspaceFsWatchSubscriber === 'function'
                    && typeof activeWorkspace === 'function') {
                    var _ws = activeWorkspace();
                    if (_ws && _ws.storageRoot
                        && (typeof getWorkspaceStorageMode === 'function'
                            ? getWorkspaceStorageMode(_ws) : 'disk') === 'disk') {
                        startWorkspaceFsWatchSubscriber(_ws.storageRoot);
                    }
                }
            } catch (e) { console.warn('[fs-watch] subscriber start failed', e); }

            // Reveal the app and fade out the loading overlay. The
            // overlay lives in the static HTML so it's visible from
            // the very first paint — no FOUC. We remove it after a
            // short transition so the spinner doesn't linger.
            afterRender(function () {
                var appEl = document.getElementById('bowire-app');
                if (appEl) appEl.classList.add('bowire-app-ready');
                var loading = document.getElementById('bowire-loading');
                if (loading) {
                    loading.style.opacity = '0';
                    setTimeout(function () { loading.remove(); }, 300);
                }

                // #735 — a `?rail=` that named nothing this build has, or a
                // retired id that got moved, says so here. Silence would
                // read as "this is the rail you were sent to", and it is
                // not. Reported after the first render on purpose: prologue
                // decides the rail long before there is a DOM to toast in.
                try {
                    if (_railDeepLinkNotice) {
                        var _landed = (typeof _railModeById === 'function')
                            ? _railModeById(_railDeepLinkNotice.landed) : null;
                        var _landedLabel = (_landed && _landed.label)
                            || _railDeepLinkNotice.landed;
                        toast(
                            t(_railDeepLinkNotice.kind === 'unknown'
                                ? 'deeplink.rail.unknown'
                                : 'deeplink.rail.moved',
                                { id: _railDeepLinkNotice.requested, rail: _landedLabel }),
                            _railDeepLinkNotice.kind === 'unknown' ? 'warning' : 'info');
                    }
                } catch (e) { console.warn('[bowire] rail deep-link notice failed', e); }

                // #736 — the other half of the documented link:
                // `?rail=help&topic=<id>` opens that topic, not the topic
                // picker. Read only when the link actually landed on Help,
                // so a `topic` parameter that belongs to somebody else's
                // URL is left alone. openHelpRail is the canonical entry
                // point (it loads the topic list first); it exists only
                // when the Help package is installed, and a link naming a
                // rail this build lacks was already reported above.
                try {
                    var _wantedTopic = _railDeepLink && _railDeepLink.topic;
                    if (_wantedTopic && railMode === 'help'
                        && typeof openHelpRail === 'function') {
                        Promise.resolve(openHelpRail(_wantedTopic)).then(function (found) {
                            if (!found) {
                                toast(t('deeplink.topic.unknown', { id: _wantedTopic }), 'warning');
                            }
                        });
                    }
                } catch (e) { console.warn('[bowire] help topic deep-link failed', e); }
            });

            // #136 / #537 — load the catalogue BEFORE the first
            // /api/services call, not in parallel with it.
            //
            // The parallel version merged catalogue URLs into serverUrls
            // and re-rendered, so the Sources rail listed them — but
            // fetchServices() had already fanned out over the list as it
            // was at startup, i.e. without them. Every catalogue row
            // booted into "Disconnected · 0 svcs" until the operator hit
            // Retry on each one by hand, which makes a catalogue actively
            // worse than typing the URL. Sequencing gives exactly one
            // discovery run, over the complete URL list.
            //
            // Failure is non-fatal in both directions: initialCatalogueLoad
            // swallows network errors itself, and the rejection handler
            // below still starts discovery if it ever throws — a
            // half-configured catalogue must not cost the operator their
            // whole workbench. Hosts with no catalogue pay one
            // always-200, non-contacting /api/catalogue/info round trip.
            // #128 - the hub's agent list, for the workspace detail. Not
            // awaited: nothing in discovery depends on it.
            if (typeof fetchHubAgents === 'function') {
                fetchHubAgents().then(function (info) { if (info && info.enabled) render(); });
            }
            if (typeof initialCatalogueLoad === 'function') {
                initialCatalogueLoad().then(fetchServices, fetchServices);
            } else {
                fetchServices();
            }
        });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }
})();
