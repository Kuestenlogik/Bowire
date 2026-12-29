    // ---- Render ----
    function isMobile() {
        return window.innerWidth <= 600;
    }

    // #193 Phase 2 — workspace pin-check banner. Reads the cached
    // workspacePinCheckState set by triggerWorkspacePinCheck() (see
    // prologue.js) and emits a bowire-alert-bar above the body when
    // the active workspace declares pluginPins the host doesn't have
    // loaded. Returns null when there's nothing to show so the caller
    // can append unconditionally.
    function renderWorkspacePinBanner() {
        var st = (typeof workspacePinCheckState !== 'undefined') ? workspacePinCheckState : null;
        if (!st || (st.missing.length === 0 && (!st.wrongVersion || st.wrongVersion.length === 0))) return null;

        var embedded = (typeof uiMode !== 'undefined' && uiMode === 'embedded');

        // Human-friendly summary — list the first 3 ids, then a tail
        // count. Keeps the banner one line on common viewports.
        var ids = st.missing.map(function (m) { return m.id; });
        var summary;
        if (ids.length <= 3) {
            summary = ids.join(', ');  // i18n-exempt: the separator in a list of values
        } else {
            summary = t('main.ws.idsAndMore', {
                ids: ids.slice(0, 3).join(', '),  // i18n-exempt: the separator in a list of values
                count: ids.length - 3
            });
        }
        var text = embedded
            ? t('main.ws.expects', { summary: summary })
            : t('main.ws.needs', { summary: summary });

        var bar = el('div', { className: 'bowire-alert-bar', role: 'status', 'aria-live': 'polite' });
        bar.appendChild(el('span', { className: 'bowire-alert-bar-dot', 'aria-hidden': 'true' }));
        bar.appendChild(el('span', { className: 'bowire-alert-bar-text', textContent: text }));

        // Per-plugin install status as small inline badges so the
        // operator sees progress without opening a modal.
        st.missing.forEach(function (entry) {
            var status = st.perPackage[entry.id];
            if (!status) return;
            var badge = el('span', {
                className: 'bowire-alert-bar-text',
                style: 'flex:0 0 auto; opacity:0.7; font-size:11px;',
                textContent: entry.id + ': ' + status
            });
            bar.appendChild(badge);
        });
        if (st.error) {
            bar.appendChild(el('span', {
                className: 'bowire-alert-bar-text',
                style: 'flex:0 0 auto; opacity:0.7; color:var(--bowire-status-error,#c33);',
                textContent: st.error
            }));
        }

        // Standalone-only actions. Embedded mode is read-only by
        // contract — never offer to mutate the host's plugin set
        // from a workspace file (an embedded Bowire usually runs
        // inside a production server).
        if (!embedded) {
            var installable = st.missing.some(function (m) { return m.packageId; });
            bar.appendChild(el('button', {
                className: 'bowire-alert-bar-action',
                textContent: st.installing ? t('rec.installing') : t('settings.plugins.installConfirm'),
                disabled: !installable || st.installing,
                onClick: function () { installAllWorkspacePins(); }
            }));
            bar.appendChild(el('button', {
                className: 'bowire-alert-bar-action',
                textContent: t('topbar.editPins'),
                disabled: st.installing,
                onClick: function () {
                    // Item 3 lands the pin editor in Settings. Until
                    // then, jump to the Plugins rail so the operator
                    // sees what's loaded vs what's not.
                    try { localStorage.setItem('bowire_rail_mode', 'discover'); } catch { /* ignore */ }
                    railMode = 'discover';
                    if (typeof render === 'function') render();
                }
            }));
        }
        bar.appendChild(el('button', {
            className: 'bowire-alert-bar-close',
            'aria-label': t('common.dismiss'),
            textContent: '×',
            disabled: st.installing,
            onClick: function () { dismissWorkspacePinCheck(); }
        }));
        return bar;
    }

    // Drop-target side panel that pops in while the user drags a
    // method row out of the discover tree. Lists every workspace
    // collection as a drop zone plus a "+ New collection" entry at
    // the bottom; dropping on a zone appends a snapshot of the
    // dragged method onto that collection. Esc / clicking the
    // backdrop cancels the drag.
    function renderMethodDropPanel() {
        function _cancel() {
            methodDragPayload = null;
            render();
        }
        var shell = el('div', {
            className: 'bowire-method-drop-shell',
            onClick: function (e) {
                if (e.target === shell) _cancel();
            }
        });
        var panel = el('aside', {
            className: 'bowire-method-drop-panel',
            'aria-label': t('drop.title')
        });
        panel.appendChild(el('div', { className: 'bowire-method-drop-header' },
            el('div', { className: 'bowire-method-drop-header-text' },
                el('span', { className: 'bowire-method-drop-title', textContent: t('drop.title') }),
                el('span', { className: 'bowire-method-drop-method',
                    textContent: methodDragPayload.service + '.' + methodDragPayload.method })
            ),
            el('button', {
                type: 'button',
                className: 'bowire-method-drop-cancel',
                title: t('drop.cancelEsc'),
                'aria-label': t('common.cancel'),
                innerHTML: svgIcon('close'),
                onClick: _cancel
            })
        ));

        var cols = (typeof collectionsList !== 'undefined' && Array.isArray(collectionsList))
            ? collectionsList : [];

        function _itemFromPayload() {
            var svc = (typeof services !== 'undefined' && Array.isArray(services))
                ? services.find(function (s) { return s.name === methodDragPayload.service; }) : null;
            var m = svc && (svc.methods || []).find(function (x) { return x.name === methodDragPayload.method; });
            var body = '{}';
            if (m && typeof generateDefaultJson === 'function') {
                try { body = generateDefaultJson(m.inputType, 0); } catch { /* keep '{}' */ }
            }
            return {
                service: methodDragPayload.service,
                method: methodDragPayload.method,
                methodType: m ? (m.methodType || 'Unary') : 'Unary',
                protocol: svc ? svc.source : null,
                body: body,
                messages: [body],
                metadata: null,
                serverUrl: svc ? svc.originUrl : null
            };
        }

        function makeZone(opts, onDrop) {
            var z = el('div', {
                className: 'bowire-method-drop-zone' + (opts.kind === 'new' ? ' is-new' : ''),
                onDragover: function (e) {
                    e.preventDefault();
                    e.dataTransfer.dropEffect = 'copy';
                    z.classList.add('is-hover');
                },
                onDragleave: function () { z.classList.remove('is-hover'); },
                onDrop: function (e) {
                    e.preventDefault();
                    z.classList.remove('is-hover');
                    onDrop();
                }
            });
            if (opts.icon) {
                z.appendChild(el('span', {
                    className: 'bowire-method-drop-zone-icon',
                    innerHTML: svgIcon(opts.icon)
                }));
            }
            z.appendChild(el('span', { className: 'bowire-method-drop-zone-label', textContent: opts.label }));
            if (opts.meta) {
                z.appendChild(el('span', { className: 'bowire-method-drop-zone-meta', textContent: opts.meta }));
            }
            return z;
        }

        var list = el('div', { className: 'bowire-method-drop-list' });
        cols.forEach(function (col) {
            var itemCount = col.items ? col.items.length : 0;
            var z = makeZone({
                icon: 'folder',
                label: col.name,
                meta: itemCount + (itemCount === 1 ? ' item' : ' items')
            }, function () {
                if (typeof addToCollection !== 'function') return;
                addToCollection(col.id, _itemFromPayload());
                toast(t('drop.added', { collection: col.name }), 'success');
                methodDragPayload = null;
                render();
            });
            list.appendChild(z);
        });
        if (cols.length === 0) {
            list.appendChild(el('div', {
                className: 'bowire-method-drop-empty',
                textContent: t('drop.noCollections')
            }));
        }
        // Trailing "+ New collection" zone — drop here creates a
        // fresh collection named after the dragged method and adds
        // the snapshot as its first item.
        list.appendChild(makeZone({
            icon: 'plus',
            label: t('drop.newFromMethod'),
            kind: 'new'
        }, function () {
            if (typeof createCollection !== 'function' || typeof addToCollection !== 'function') return;
            var col = createCollection(methodDragPayload.method + ' collection');
            addToCollection(col.id, _itemFromPayload());
            collectionsList = (typeof loadCollections === 'function') ? loadCollections() : collectionsList;
            collectionManagerSelectedId = col.id;
            toast(t('collections.created', { name: col.name }), 'success');
            methodDragPayload = null;
            render();
        }));
        panel.appendChild(list);

        // ESC-to-cancel hint at the bottom — explicit affordance so
        // the modal doesn't read as "drop or stuck".
        panel.appendChild(el('div', { className: 'bowire-method-drop-footer' },
            el('span', { textContent: t('drop.press') }),
            el('span', { className: 'bowire-method-drop-kbd', textContent: 'Esc' }),  // i18n-exempt: a keyboard key
            el('span', { textContent: t('drop.toCancel') })
        ));
        shell.appendChild(panel);

        // ESC key handler. Polls every 200ms for state.methodDragPayload
        // being cleared by a drop or click — at that point the listener
        // self-removes so a fresh drag attaches its own.
        var keyHandler = function (ev) {
            if (ev.key === 'Escape') {
                document.removeEventListener('keydown', keyHandler);
                _cancel();
            }
        };
        document.addEventListener('keydown', keyHandler);
        setTimeout(function _gc() {
            if (!methodDragPayload) {
                document.removeEventListener('keydown', keyHandler);
                return;
            }
            setTimeout(_gc, 200);
        }, 200);

        return shell;
    }

    // MudBlazor-style responsive app drawer. Always rendered into
    // the layout; visibility is driven by the `is-open` class so
    // morphdom can keep the panel node stable across toggles (slide
    // transitions stay smooth, listeners survive). The B/burger
    // brand-mark button toggles appDrawerOpen.
    function renderAppDrawer() {
        var shell = el('div', {
            id: 'bowire-app-drawer',
            className: 'bowire-app-drawer' + (appDrawerOpen ? ' is-open' : ''),
            'aria-hidden': appDrawerOpen ? 'false' : 'true'
        });
        var backdrop = el('div', {
            className: 'bowire-app-drawer-backdrop',
            onClick: function () {
                appDrawerOpen = false;
                render();
            }
        });
        var panel = el('aside', {
            className: 'bowire-app-drawer-panel',
            role: 'navigation',
            'aria-label': t('drawer.mainMenu'),
            tabIndex: -1,
            onKeydown: function (e) {
                if (e.key === 'Escape') {
                    e.preventDefault();
                    appDrawerOpen = false;
                    render();
                }
            }
        });
        function closeDrawer() {
            appDrawerOpen = false;
            render();
        }

        // Header reuses the exact brand-cluster markup from the topbar
        // so the B/burger button + wordmark sit pixel-aligned over
        // their topbar counterparts. CSS pins the header height to
        // the topbar's via --bowire-topbar-height and matches the
        // padding + border, so when the drawer opens it reads as the
        // topbar "growing downwards" rather than a separate surface.
        var header = el('div', { className: 'bowire-app-drawer-header' },
            renderBrandCluster({ withoutId: true })
        );
        panel.appendChild(header);

        var body = el('div', { className: 'bowire-app-drawer-body' });

        // --- Workspace section ---
        // Per-workspace navigation lives in the Workspaces rail; the
        // drawer's role here is identity + switch. Header shows the
        // active workspace as a chip (colour-coded), the rest of the
        // workspaces are listed underneath as direct-switch buttons.
        if (typeof workspaces !== 'undefined' && Array.isArray(workspaces)) {
            var aw = (typeof activeWorkspace === 'function') ? activeWorkspace() : null;
            var wsSection = el('section', { className: 'bowire-app-drawer-section' });
            wsSection.appendChild(el('div', {
                className: 'bowire-app-drawer-section-title',
                textContent: t('drawer.workspace')
            }));
            if (aw) {
                wsSection.appendChild(el('div', { className: 'bowire-app-drawer-ws-active' },
                    el('span', {
                        className: 'bowire-app-drawer-ws-swatch',
                        style: 'background: ' + safeColor(aw.color, 'var(--bowire-accent)')
                    }),
                    el('span', { className: 'bowire-app-drawer-ws-name', textContent: aw.name || 'Untitled' })
                ));
            } else {
                wsSection.appendChild(el('div', {
                    className: 'bowire-app-drawer-ws-empty',
                    textContent: t('drawer.noWorkspace')
                }));
            }
            // Other workspaces — quick-switch shortcuts. Cap at 5 to
            // keep the drawer compact; full management goes through
            // the Workspaces rail (button below).
            var others = workspaces.filter(function (w) {
                return aw ? w.id !== aw.id : true;
            }).slice(0, 5);
            if (others.length > 0) {
                others.forEach(function (w) {
                    wsSection.appendChild(el('button', {
                        type: 'button',
                        className: 'bowire-app-drawer-item bowire-app-drawer-item-ws',
                        onClick: function () {
                            if (typeof switchWorkspace === 'function') switchWorkspace(w.id);
                            closeDrawer();
                        }
                    },
                        el('span', {
                            className: 'bowire-app-drawer-ws-swatch',
                            style: 'background: ' + safeColor(w.color, 'var(--bowire-accent)')
                        }),
                        el('span', { className: 'bowire-app-drawer-item-label', textContent: w.name || 'Untitled' })
                    ));
                });
            }
            wsSection.appendChild(el('button', {
                type: 'button',
                className: 'bowire-app-drawer-item',
                onClick: function () {
                    try { railMode = 'workspaces'; } catch { /* let-shadow */ }
                    try { localStorage.setItem('bowire_rail_mode', 'workspaces'); } catch { /* ignore */ }
                    closeDrawer();
                }
            },
                el('span', { className: 'bowire-app-drawer-item-icon', innerHTML: svgIcon('layers') }),
                el('span', { className: 'bowire-app-drawer-item-label', textContent: t('common.manageWorkspaces') })
            ));
            body.appendChild(wsSection);
        }

        // --- Quick actions section ---
        var actionsSection = el('section', { className: 'bowire-app-drawer-section' });
        actionsSection.appendChild(el('div', {
            className: 'bowire-app-drawer-section-title',
            textContent: t('drawer.quickActions')
        }));
        actionsSection.appendChild(el('button', {
            type: 'button',
            className: 'bowire-app-drawer-item',
            onClick: function () {
                closeDrawer();
                afterRender(function () {
                    var s = document.querySelector('.bowire-topbar-palette input, .bowire-topbar-palette-input');
                    if (s) { try { s.focus(); s.select && s.select(); } catch {} }
                });
            }
        },
            el('span', { className: 'bowire-app-drawer-item-icon', innerHTML: svgIcon('search') }),
            el('span', { className: 'bowire-app-drawer-item-label', textContent: t('drawer.openPalette') }),
            el('span', { className: 'bowire-app-drawer-item-hint', textContent: 'Ctrl + /' })  // i18n-exempt: a keyboard shortcut
        ));
        if (typeof createWorkspace === 'function') {
            actionsSection.appendChild(el('button', {
                type: 'button',
                className: 'bowire-app-drawer-item',
                onClick: function () {
                    closeDrawer();
                    bowirePrompt(t('drawer.workspaceName'), {
                        title: t('drawer.newWorkspaceTitle'),
                        confirmText: t('wsTemplates.dialog.create')
                    }).then(function (name) {
                        if (!name) return;
                        try {
                            var ws = createWorkspace(String(name).trim());
                            // #194 — surface the create as a toast so the
                            // operator gets immediate confirmation + a
                            // 4 s Undo affordance (mirrors VS Code /
                            // Figma / Notion). logAction also joins the
                            // workbench-wide action log so Ctrl/Cmd+Z
                            // works after the toast expires. createWorkspace
                            // returns null when the name was already
                            // taken (it already toasted the reason), so
                            // skip the success toast for a no-op create.
                            if (ws && typeof toast === 'function') {
                                var _wsId = ws.id;
                                var _wsName = ws.name;
                                toast(t('wsTemplates.created', { name: _wsName }), 'info', {
                                    undo: function () {
                                        if (typeof deleteWorkspace === 'function') deleteWorkspace(_wsId);
                                        if (typeof render === 'function') render();
                                    },
                                    logAction: {
                                        kind: 'workspace-create',
                                        rail: 'workspaces',
                                        titleKey: 'actionLog.workspaceCreated',
                                        titleParams: { name: _wsName },
                                        undoSpec: { workspaceId: _wsId },
                                        // Redo restores from the trash bucket that
                                        // undo just dropped the workspace into —
                                        // mirrors the workspace-create resolver
                                        // (prologue.js) so in-session Ctrl+Shift+Z
                                        // works without waiting for a reload.
                                        redo: function () {
                                            if (typeof workspacesTrash === 'undefined' || !Array.isArray(workspacesTrash)) return;
                                            var trashed = workspacesTrash.find(function (x) { return x && x.workspace && x.workspace.id === _wsId; });
                                            if (trashed && typeof restoreWorkspaceFromTrash === 'function') {
                                                restoreWorkspaceFromTrash(trashed);
                                                if (typeof render === 'function') render();
                                            }
                                        }
                                    }
                                });
                            }
                        } catch (e) {
                            if (typeof toast === 'function') toast(t('drawer.failed') + e.message, 'error');
                        }
                    });
                }
            },
                el('span', { className: 'bowire-app-drawer-item-icon', innerHTML: svgIcon('plus') }),
                el('span', { className: 'bowire-app-drawer-item-label', textContent: t('sidebar.ws.new') })
            ));
        }
        if (typeof exportWorkspaceJson === 'function' && (typeof activeWorkspace === 'function') && activeWorkspace()) {
            actionsSection.appendChild(el('button', {
                type: 'button',
                className: 'bowire-app-drawer-item',
                onClick: function () {
                    closeDrawer();
                    try {
                        // One export path, so the cookie jars (#681) ride along here too.
                        var ws = activeWorkspace();
                        if (!downloadWorkspaceExport(ws.id)) throw new Error('');
                    } catch (e) {
                        if (typeof toast === 'function') toast(t('drawer.exportFailed') + e.message, 'error');
                    }
                }
            },
                el('span', { className: 'bowire-app-drawer-item-icon', innerHTML: svgIcon('download') }),
                el('span', { className: 'bowire-app-drawer-item-label', textContent: t('drawer.exportWorkspace') })
            ));
        }
        if (typeof importWorkspaceJson === 'function') {
            actionsSection.appendChild(el('button', {
                type: 'button',
                className: 'bowire-app-drawer-item',
                onClick: function () {
                    closeDrawer();
                    var input = document.createElement('input');
                    input.type = 'file';
                    input.accept = '.json,.bww,application/json';
                    input.onchange = function () {
                        var f = input.files && input.files[0];
                        if (!f) return;
                        var reader = new FileReader();
                        reader.onload = function () {
                            try {
                                var data = JSON.parse(String(reader.result));
                                importWorkspaceJson(data);
                                if (typeof toast === 'function') toast(t('drawer.workspaceImported'), 'success');
                            } catch (e) {
                                if (typeof toast === 'function') toast(t('drawer.importFailed') + e.message, 'error');
                            }
                        };
                        reader.readAsText(f);
                    };
                    input.click();
                }
            },
                el('span', { className: 'bowire-app-drawer-item-icon', innerHTML: svgIcon('upload') }),
                el('span', { className: 'bowire-app-drawer-item-label', textContent: t('drawer.importWorkspace') })
            ));
        }
        body.appendChild(actionsSection);

        // --- App-level footer: theme, settings, help, version ---
        var footerSection = el('section', { className: 'bowire-app-drawer-section bowire-app-drawer-footer' });
        // Theme cycle: auto → light → dark → auto. Shows the current
        // preference as the trailing hint so the operator sees what's
        // active without opening Settings.
        if (typeof themePreference !== 'undefined' && typeof setThemePreference === 'function') {
            var current = themePreference;
            var next = current === 'auto' ? 'light' : current === 'light' ? 'dark' : 'auto';
            var themeIcon = current === 'dark' ? 'moon' : current === 'light' ? 'sun' : 'themeAuto';
            footerSection.appendChild(el('button', {
                type: 'button',
                className: 'bowire-app-drawer-item',
                onClick: function () {
                    setThemePreference(next);
                    render();
                }
            },
                el('span', { className: 'bowire-app-drawer-item-icon', innerHTML: svgIcon(themeIcon) }),
                el('span', { className: 'bowire-app-drawer-item-label', textContent: t('drawer.theme') }),
                el('span', {
                    className: 'bowire-app-drawer-item-hint',
                    textContent: themeLabel(current)
                })
            ));
        }
        if (typeof openSettings === 'function') {
            footerSection.appendChild(el('button', {
                type: 'button',
                className: 'bowire-app-drawer-item',
                onClick: function () {
                    closeDrawer();
                    openSettings();
                }
            },
                el('span', { className: 'bowire-app-drawer-item-icon', innerHTML: svgIcon('settings') }),
                el('span', { className: 'bowire-app-drawer-item-label', textContent: t('sidebar.settings') })
            ));
        }
        footerSection.appendChild(el('button', {
            type: 'button',
            className: 'bowire-app-drawer-item',
            onClick: function () {
                closeDrawer();
                if (typeof openSettings === 'function') openSettings('help');
            }
        },
            el('span', { className: 'bowire-app-drawer-item-icon', innerHTML: svgIcon('help') }),
            el('span', { className: 'bowire-app-drawer-item-label', textContent: t('drawer.help') })
        ));
        // Version footer — small, secondary, no interaction.
        var version = (config && config.version) || '';
        if (version) {
            footerSection.appendChild(el('div', {
                className: 'bowire-app-drawer-version',
                textContent: (config.title || 'Bowire') + ' · ' + version
            }));
        }
        body.appendChild(footerSection);

        panel.appendChild(body);
        shell.appendChild(backdrop);
        shell.appendChild(panel);
        // Focus the panel when it opens so Escape works without the
        // user clicking first. We do this in rAF so the node is in
        // the DOM before we touch focus.
        if (appDrawerOpen) {
            afterRender(function () {
                var p = document.querySelector('.bowire-app-drawer-panel');
                if (p && document.activeElement !== p) {
                    try { p.focus({ preventScroll: true }); } catch { /* older browsers */ }
                }
            });
        }
        return shell;
    }

    // Coalesced render for callers that fire at event rate rather than at
    // user rate — an inbound WebSocket / SSE / MQTT frame, a reconnect
    // attempt, a poll completing. render() is a full detached-tree build
    // plus a morphdom diff of the entire workbench, so calling it once per
    // frame puts the repaint rate under the remote peer's control (#551).
    //
    // Deliberately NOT the default. render() stays synchronous because
    // callers all over the tree render and then read the DOM back; making
    // that asynchronous everywhere would break them in ways a test would
    // not catch. This is the opt-in for the hot paths.
    // #696 — afterRender, not a bare frame, and the reason is the latch.
    // In a hidden tab the frame never comes, so `_renderScheduled` stayed
    // true for ever and EVERY later scheduleRender() returned early — a
    // streaming method left running while the operator was in another
    // browser tab froze, and stayed frozen after they came back. The latch
    // only clears in the callback, so the callback has to run.
    var _renderScheduled = false;
    function scheduleRender() {
        if (_renderScheduled) return;
        _renderScheduled = true;
        afterRender(function () {
            _renderScheduled = false;
            render();
        });
    }

    // #1188 — the rail the last render showed. A rail that keeps something
    // running while it is shown (the control panel's streams and drive) puts
    // a function into window.__bowireRailLeave under its id; it is called once
    // when the operator moves to another rail.
    let renderedRailMode = null;

    function leaveRenderedRail() {
        if (typeof railMode === 'undefined' || railMode === renderedRailMode) return;
        const left = renderedRailMode;
        renderedRailMode = railMode;
        const hooks = typeof window !== 'undefined' ? window.__bowireRailLeave : null;
        const leave = left && hooks ? hooks[left] : null;
        if (typeof leave !== 'function') return;
        try { leave(); } catch (e) { console.error('[bowire] leaving the ' + left + ' rail failed', e); } // i18n-exempt: console diagnostic
    }

    function render() {
        const app = document.getElementById('bowire-app');
        if (!app) return;
        leaveRenderedRail();

        // The shell's own label is written into the HTML by the host, before
        // anyone knows which language this session wants, and morphdom runs
        // with childrenOnly so it never touches the root's attributes. Set it
        // here; the English attribute in the HTML stays as the no-script
        // fallback.
        app.setAttribute('aria-label', t('app.ariaLabel'));
        // #1212 — focus mode: the stage alone. The root keeps its own
        // attributes across morphdom (childrenOnly), so the class goes here.
        var _focused = typeof focusMode !== 'undefined' && focusMode && !popoutMode;
        app.classList.toggle('bowire-focus-mode', _focused);

        // Force-home rule retired. Pinning the operator to Home
        // whenever workspaces.length === 0 trapped rail clicks: any
        // attempt to leave Home re-fired the guard, snapping railMode
        // back to 'home', so every rail icon was visually clickable
        // (hover highlight + transition) but the click had no
        // effect. The user's complaint: 'the buttons are shown as
        // clickable'. Drop the guard; each rail owns its
        // own no-workspace empty state already.

        // #248 Phase 1 — Fall back to Home if the operator just
        // disabled the currently-active rail in Settings. Without
        // this the rail icon disappears but the main pane keeps
        // rendering against the disabled mode (orphan state). Home
        // is always-on so the fallback never loops.
        if (typeof isRailEnabled === 'function'
            && typeof railMode !== 'undefined'
            && railMode !== 'home'
            && !isRailEnabled(railMode)) {
            railMode = 'home';
            try { localStorage.setItem('bowire_rail_mode', 'home'); } catch { /* ignore */ }
        }

        // #123 — lazy tab rehydrate. One-shot guard inside; cheap
        // no-op on every subsequent render once services land. Putting
        // it at the top of render() means tab persistence works even
        // when the discovery completion path doesn't end in a render()
        // call directly.
        rehydrateRequestTabs();
        if (typeof hydrateActionLog === 'function') hydrateActionLog();

        // Apply the persisted user-set sidebar width as an inline CSS var
        // override on #bowire-app. morphdom runs with `childrenOnly: true`
        // so it never touches the root's inline styles — the override sticks
        // across renders without needing to diff it. 0 means "use CSS
        // default" which lets the responsive media queries take over on
        // small viewports.
        if (sidebarWidth > 0 && !isMobile()) {
            app.style.setProperty('--bowire-sidebar-width', sidebarWidth + 'px');
        } else {
            app.style.removeProperty('--bowire-sidebar-width');
        }

        // Build the next DOM tree off-screen, then diff/merge it into the
        // live tree via morphdom. This preserves focus, selection, scroll
        // position, and existing event listeners wherever the old and new
        // trees agree structurally. The old approach of `innerHTML = ''`
        // + rebuild forced a full repaint of the sidebar on every state
        // change, burned scroll state, and dropped input focus.
        //
        // Event-listener safety: most Bowire onClick closures read global
        // `let`-state (e.g. selectedMethod, streamAutoScroll) rather than
        // capturing locals, so the "old" listener at a morphdom-preserved
        // node does the same work as the "new" listener we built. For
        // lists where position matters (service/method lists, history,
        // recordings), morphdom's default position-based matching plus
        // our stable list shape keeps the listener→node mapping aligned.
        const next = document.createElement('div');
        next.id = 'bowire-app';

        // Layout: topbar on row 1, body (sidebar + splitter + main) on row 2.
        // The topbar hosts brand / command palette / env selector / theme
        // toggle — the global-action bar for the whole app. The body
        // keeps the old horizontal layout unchanged otherwise.
        // #98 — acting on somebody else's behalf. First child, so it takes
        // its own row in the flex column and pushes the whole shell down
        // rather than covering the topbar: this is a state of the session,
        // not a notice about the content below it.
        var _actingBanner = (typeof renderImpersonationBanner === 'function')
            ? renderImpersonationBanner() : null;
        if (_actingBanner) next.appendChild(_actingBanner);

        next.appendChild(renderTopbar());

        // Workspace identity cue — opt-in peripheral indicator in the
        // active workspace's chosen colour. Two localStorage keys:
        //   bowire_workspace_identity_enabled  (true/false)
        //   bowire_workspace_identity_variant  (top-strip/rail-tint)
        // The variant decides which surface paints; the rail-tint case
        // is applied in renderActivityRail using the same keys. Hidden
        // in embedded mode regardless (host owns workspace context) and
        // when there's no active workspace.
        var _identityOn = false, _identityVariant = 'top-strip';
        try {
            _identityOn = localStorage.getItem('bowire_workspace_identity_enabled') === 'true';
            _identityVariant = localStorage.getItem('bowire_workspace_identity_variant') || 'top-strip';
        } catch { /* ignore */ }
        var _identityWs = _identityOn && (typeof activeWorkspace === 'function')
            ? activeWorkspace() : null;
        if (_identityOn && _identityVariant === 'top-strip'
            && uiMode !== 'embedded' && _identityWs && _identityWs.color) {
            next.appendChild(el('div', {
                id: 'bowire-workspace-identity-band',
                className: 'bowire-workspace-identity-band',
                style: 'background:' + safeColor(_identityWs.color, 'var(--bowire-accent)'),
                'aria-hidden': 'true',
                title: t('topbar.workspaceTitle', { name: _identityWs.name })
            }));
        }

        // #193 Phase 2 — workspace pin-check banner. Renders between
        // the topbar and the body when the active workspace's
        // pluginPins map declares protocols the host doesn't have
        // loaded. Standalone hosts get "Install missing" + "Edit
        // pins" actions; embedded hosts get a read-only diff so a
        // production host can't be coerced into installing plugins
        // from a checked-in workspace file. Session-dismissable via
        // the close affordance.
        var pinBanner = renderWorkspacePinBanner();
        if (pinBanner) next.appendChild(pinBanner);

        var body = el('div', { id: 'bowire-app-body', className: 'bowire-app-body' });

        // Mobile backdrop when sidebar is open — lives inside the body so
        // it only covers the content area, not the topbar.
        if (isMobile() && !sidebarCollapsed && !_focused) {
            var backdrop = el('div', {
                className: 'bowire-sidebar-backdrop',
                onClick: function () { sidebarCollapsed = true; render(); }
            });
            body.appendChild(backdrop);
        }

        // #133 — activity rail. Sits at the very leftmost edge of the
        // workbench body, before the mode sidebar.
        // #753 — a pop-out is one tab: no rail, no sidebar.
        if (!popoutMode && !_focused) body.appendChild(renderActivityRail());
        // #1212 — in focus mode a floating rail stands in for the strip.
        if (_focused) body.appendChild(renderFocusRail());

        // #137 — sidebar visibility driven by the rail-mode
        // catalogue. Modes that declare sidebar.kind === 'none' skip
        // the sidebar + splitter entirely so the main pane spans
        // edge to edge. Home / Benchmarks / Parallel today; new
        // modes only need to set sidebar: { kind: 'none' } to
        // opt out.
        var modeHasSidebar = !popoutMode && !_focused && currentRailSidebarSpec().kind !== 'none';
        if (!modeHasSidebar && !isMobile() && !_focused) {
            // Rails that opt out of the sidebar (Home / Compose /
            // sometimes Benchmarks) used to start the main pane
            // immediately after the activity rail — so flipping
            // between a sidebar-bearing rail and a no-sidebar rail
            // shifted the main content left/right by the splitter
            // width (10 px). Reads as jumpy when the operator clicks
            // through the rail strip. Reserve the splitter's slot
            // here so main starts at the same x in both layouts.
            // Operator feedback: 'when you click through the
            // rails, it looks restless because the spacing to the
            // top and to the left is not the same. where there is
            // no side panel, the space for the splitter should be
            // added.'
            body.appendChild(el('div', {
                className: 'bowire-sidebar-splitter-placeholder',
                'aria-hidden': 'true'
            }));
        }
        if (modeHasSidebar) {
            // The splitter doubles as the 'show sidebar' affordance when
            // collapsed — same DOM element, same hover behaviour, chevron
            // rotation + click intent flipped via a class. Operator
            // feedback: 'couldn't you simply use the splitter
            // itself?'. No drag-to-resize when collapsed (nothing to
            // resize from a 0-width sidebar); layout.js's mousedown path
            // short-circuits when the body carries .bowire-sidebar-is-
            // collapsed and treats any down → up as a click.
            if (sidebarCollapsed) {
                body.classList.add('bowire-sidebar-is-collapsed');
            } else {
                body.appendChild(renderSidebar());
            }
            if (!isMobile()) {
                // Layout-vs-hit-area decoupling. The visible divider is
                // a 1 px flex anchor; the interactive splitter sits
                // ABOVE it as a position:absolute overlay extending
                // ±5 px so the hit-area stays at 10 px without stealing
                // that space from the main pane. Earlier attempt
                // (`4424eab2`, reverted at `17e8b732`) tried a
                // padding + negative-margin overlap on a single element
                // — but the main pane's stacking context stole the
                // pointer events over the padding area even with
                // z-index: 2 on the splitter. Splitting into anchor +
                // overlay dodges that: the overlay owns its own
                // stacking context above the neighbour.
                var anchor = el('div', {
                    className: 'bowire-sidebar-splitter-anchor'
                        + (sidebarCollapsed ? ' bowire-sidebar-splitter-anchor-collapsed' : ''),
                    'aria-hidden': 'true'
                });
                var splitterCls = 'bowire-sidebar-splitter';
                if (sidebarCollapsed) splitterCls += ' bowire-sidebar-splitter-collapsed';
                var splitter = el('div', {
                    className: splitterCls,
                    id: 'bowire-sidebar-splitter',
                    title: sidebarCollapsed
                        ? t('topbar.showSidebar')
                        : t('topbar.dragSidebar')
                });
                splitter.appendChild(el('button', {
                    type: 'button',
                    className: 'bowire-sidebar-edge-toggle bowire-sidebar-edge-toggle-'
                        + (sidebarCollapsed ? 'collapsed' : 'expanded'),
                    title: sidebarCollapsed ? t('topbar.showSidebar') : t('topbar.hideSidebar'),
                    'aria-label': sidebarCollapsed ? t('topbar.showSidebarAria') : t('topbar.hideSidebarAria'),
                    onClick: function (e) {
                        e.stopPropagation();
                        setSidebarCollapsed(!sidebarCollapsed);
                        render();
                    }
                }, el('span', { innerHTML: svgIcon('chevron') })));
                anchor.appendChild(splitter);
                body.appendChild(anchor);
            }
        }
        // #160 — Workspace-context breadcrumb at the top of the main
        // pane. Returns null when there's nothing actionable (single
        // workspace, embedded mode); the main node renders as before
        // in that case.
        // Top-level workspace breadcrumb retired — Workspaces sub-views
        // render their own _renderWorkspaceBreadcrumb (workspace ▾ /
        // section / item) at the top of their main pane, and other rails
        // show the active workspace via the topbar chip. Two breadcrumbs
        // for the same workspace name read as duplicated chrome.
        var mainNode = renderMain();
        body.appendChild(mainNode);

        // #299 / #324 — Unified right-side drawer. Originally hosted
        // Assistant + Help; with #324 Help moved out into its own
        // rail so the drawer now only carries Assistant + Activity +
        // Tests. The tab-strip code still works for the multi-tab
        // case (Assistant + Activity open at once, &c.).
        var testsUsable = (typeof testsDrawerOpen !== 'undefined') && testsDrawerOpen;
        var activityUsable = (typeof activityDrawerOpen !== 'undefined') && activityDrawerOpen;
        var shelfUsable = (typeof shelfDrawerOpen !== 'undefined') && shelfDrawerOpen;
        if (!_focused && (aiDrawerOpen || testsUsable || activityUsable || shelfUsable)) {
            body.classList.add('bowire-with-ai-drawer');
            body.appendChild(renderUnifiedRightDrawer({
                assistant: aiDrawerOpen,
                tests: testsUsable,
                activity: activityUsable,
                shelf: shelfUsable
            }));
        }

        // #138 — Statusbar at the bottom. Hosts connection pill +
        // env selector + watch button (moved here from the topbar).
        // Sits below the body's main flex row via the wrapper
        // restructure below.

        // #133 Phase 2 — Security drawer retired. Security content
        // now lives in the main pane when the Security rail mode is
        // active (renderMain reads railMode and routes accordingly).
        // The right-side drawer concept is gone.

        // #164 v2 — bowire-app-middle wraps the body row + an optional
        // bottom-attached console panel so the layout reads:
        //   topbar
        //   middle (flex column)
        //     body  (flex row: rail + sidebar + main + right-drawer)
        //     bottom drawer  (when consoleOpen)
        //   statusbar
        // The bottom drawer spans the full middle width (sidebar
        // included). Resizable height via a top-edge splitter.
        var middle = el('div', { className: 'bowire-app-middle' });
        middle.appendChild(body);
        if (!_focused && typeof consoleOpen !== 'undefined' && consoleOpen
            && typeof renderConsoleBottomDrawer === 'function') {
            middle.appendChild(renderConsoleBottomDrawer());
        }
        next.appendChild(middle);

        // #124 v2 — Omnibox modal overlay. When searchSuggestionsOpen
        // is true, the palette built in renderTopbar gets re-parented
        // into a centered modal card with a backdrop. Click on the
        // backdrop closes; Esc is handled in init.js's keydown.
        if (searchSuggestionsOpen && _omniboxPaletteForModal) {
            var backdrop = el('div', {
                id: 'bowire-omnibox-backdrop',
                className: 'bowire-omnibox-backdrop',
                onClick: function (e) {
                    if (e.target === e.currentTarget) {
                        searchSuggestionsOpen = false;
                        searchQuery = '';
                        render();
                    }
                }
            });
            var modal = el('div', { className: 'bowire-omnibox-modal' });
            modal.appendChild(_omniboxPaletteForModal);
            backdrop.appendChild(modal);
            next.appendChild(backdrop);
        }

        // #166 — Keyboard shortcut sheet overlay (Ctrl/Cmd+/). Renders
        // only when shortcutSheetOpen is true; the helper returns null
        // otherwise so the modal isn't even in the DOM unless asked
        // for.
        if (typeof renderShortcutSheet === 'function') {
            var shortcutNode = renderShortcutSheet();
            if (shortcutNode) next.appendChild(shortcutNode);
        }

        // #296 — Global Trash drawer. Modal-style overlay opened
        // from the topbar trash icon; aggregates every soft-deleted
        // bucket in the active workspace into one surface. Lives
        // alongside the other modal overlays here (not inside the
        // unified right drawer) so it can't visually collide with the
        // Activity tab while the operator is rolling back across
        // rails.
        if (typeof globalTrashOpen !== 'undefined' && globalTrashOpen
            && typeof renderGlobalTrashOverlay === 'function') {
            var trashOverlay = renderGlobalTrashOverlay();
            if (trashOverlay) next.appendChild(trashOverlay);
        }

        // #138 — Statusbar at the very bottom of the app. Hosts the
        // connection pill (moved from topbar), env selector + watch
        // button, plus future ambient indicators (hint count, save
        // state, workspace name).
        next.appendChild(renderStatusBar());

        // Drop-target side panel for method → collection drag &
        // drop. Mounted while a drag is live; lists every workspace
        // collection as a drop zone plus a "+ New collection" entry
        // at the bottom. See render-sidebar.js's onDragstart for the
        // entry point.
        if (typeof methodDragPayload !== 'undefined' && methodDragPayload) {
            next.appendChild(renderMethodDropPanel());
        }

        // MudBlazor-style responsive app drawer. Mounted last so its
        // fixed-position panel + backdrop sit on top of every other
        // surface. Hidden via display: none when closed (keeping the
        // element in the tree so morphdom doesn't need to recreate it
        // on every open/close).
        var drawer = renderAppDrawer();
        if (drawer) next.appendChild(drawer);

        if (typeof window.morphdom === 'function') {
            window.morphdom(app, next, {
                childrenOnly: true,
                onBeforeElUpdated: function (fromEl, toEl) {
                    // #250 — the pane divider is owned by initResizer once
                    // mounted: it builds the two edge maximize toggles and
                    // the ARIA chrome after the fact, while the render tree
                    // always describes the bar as an empty div. Morphing it
                    // stripped both straight back out on the very next
                    // render — and because the wired flag is an expando
                    // that survives the morph, initResizer's own guard then
                    // refused to rebuild them. The bar stayed draggable and
                    // lost every affordance that said so.
                    //
                    // Skipping the whole element is safe because the tree
                    // gives it only an id and a class, and the id carries
                    // the method key: switching methods changes the id, so
                    // morphdom replaces the node outright and the fresh one
                    // wires from scratch.
                    if (fromEl.classList && fromEl.classList.contains('bowire-pane-divider')) {
                        return false;
                    }
                    // #810 - a live mount (an MCP App's iframe) belongs to the
                    // code that filled it; morphing it would reload the app.
                    // Its id carries the run, so a new run replaces the node.
                    if (fromEl.classList && fromEl.classList.contains('bowire-live-mount')
                        && fromEl.id && fromEl.id === toEl.id) {
                        return false;
                    }
                    // Fast-path: structurally identical subtree → skip.
                    // Big win for static toolbar/header regions that
                    // haven't changed across renders.
                    //
                    // CAVEAT: isEqualNode compares attributes only, not
                    // properties. Form inputs carry their state on the
                    // .value PROPERTY which isEqualNode can't see — so
                    // a subtree that looks "equal" can still hide a
                    // stale input value (e.g. after applyPreset writes
                    // formValues without changing attrs). Don't apply
                    // the optimization to subtrees that contain form
                    // fields — the value sync needs morphdom's special
                    // INPUT/TEXTAREA/SELECT handlers to run.
                    if (fromEl.isEqualNode && fromEl.isEqualNode(toEl)) {
                        var tag = fromEl.tagName;
                        if (tag !== 'INPUT' && tag !== 'TEXTAREA' && tag !== 'SELECT'
                            && !fromEl.querySelector('input, textarea, select')) {
                            return false;
                        }
                    }
                    // Preserve the live state of the currently focused
                    // input/textarea/select. morphdom has special handlers
                    // for these tags that copy `value` from toEl onto
                    // fromEl — that's the wrong direction when the user is
                    // mid-edit. Copy fromEl → toEl before morphdom syncs,
                    // and restore the selection on the next frame so the
                    // cursor doesn't jump.
                    if (fromEl === document.activeElement) {
                        var tag = fromEl.tagName;
                        if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') {
                            toEl.value = fromEl.value;
                            if (tag !== 'SELECT' && typeof fromEl.selectionStart === 'number') {
                                var s = fromEl.selectionStart;
                                var e = fromEl.selectionEnd;
                                afterRender(function () {
                                    try { fromEl.setSelectionRange(s, e); } catch { /* ignore */ }
                                });
                            }
                        }
                    }
                    return true;
                }
            });
        } else {
            // Morphdom failed to load — fall back to the original
            // nuke-and-rebuild path so the UI is at least functional.
            app.replaceChildren();
            while (next.firstChild) app.appendChild(next.firstChild);
        }

        // #706 — the {{var}} chip overlay is a sibling the render tree
        // does not describe, so the morph just discarded it. The field
        // it belonged to survived; if that field is the one being typed
        // in, put its overlay back now rather than on a focus event that
        // will not come while it stays focused.
        if (window.__bowireVarsChips && document.activeElement) {
            try { window.__bowireVarsChips.attach(document.activeElement); } catch { /* ignore */ }
        }

        // Wire the sidebar-splitter drag handler. Idempotent via
        // data-dragHooked, so repeated render() calls don't stack
        // listeners on the same node.
        attachSidebarSplitterDrag();

        // #164 v3 — activity-rail overflow layout pass. Runs after
        // every render so adding/removing the bottom console drawer,
        // resizing the rail, or toggling the sidebar all re-flow the
        // mode buttons + hide the overflow into the '…' popover. The
        // ResizeObserver hook below catches geometry changes that
        // don't go through render().
        if (typeof _layoutActivityRail === 'function') {
            // #696 — stays on a frame: measures the rail to decide what overflows.
            requestAnimationFrame(_layoutActivityRail);
        }
        if (typeof _attachActivityRailObserver === 'function') {
            _attachActivityRailObserver();
        }

        // #297 — Topbar right-cluster overflow layout pass. Same
        // pattern as the activity rail but horizontal. Re-runs after
        // every render so a workspace name change, env switch, or the
        // sidebar collapsing (which widens the body but doesn't affect
        // the topbar) all re-flow the cluster cleanly. The
        // ResizeObserver below catches viewport resizes that don't
        // bounce through render().
        if (typeof _layoutTopbarRight === 'function') {
            // #696 — stays on a frame: measures the topbar to decide what overflows.
            requestAnimationFrame(_layoutTopbarRight);
        }
        if (typeof _attachTopbarRightObserver === 'function') {
            _attachTopbarRightObserver();
        }

        // #281 — Notify the guided-tour engine so it can re-resolve
        // its current step's target + reposition the cutout + tooltip
        // after the morphdom commit. Scroll / resize events don't
        // fire on a morphdom rerender, so without this the tour's
        // spotlight drifts off the target as soon as something else
        // triggers a render.
        try {
            document.dispatchEvent(new CustomEvent('bowire-rendered'));
        } catch { /* CustomEvent missing — pre-modern browser, no-op */ }
    }

    // #297 — Topbar right-cluster overflow state. _topbarRightOverflowHidden
    // holds the descriptors {id, label, icon, priority, disabled} the
    // layout pass decided don't fit; the next render() consumes it to
    // build the popover rows. Module-scoped so render() can read it.
    var _topbarRightOverflowHidden = [];
    var _topbarRightObserver = null;
    var _topbarRightObservedEl = null;
    // Signature of the most recent layout decision (priority IDs that
    // are currently hidden, joined). _layoutTopbarRight short-circuits
    // its render-side bookkeeping when the new decision matches the
    // old one — keeps the ResizeObserver callback from re-firing a
    // no-op render storm during a smooth drag-resize.
    var _topbarRightLastHiddenSig = null;

    function _attachTopbarRightObserver() {
        if (typeof ResizeObserver === 'undefined') return;
        var rightEl = document.getElementById('bowire-topbar-right');
        if (!rightEl) return;
        if (rightEl === _topbarRightObservedEl) return;
        if (_topbarRightObserver) _topbarRightObserver.disconnect();
        // Watch the WHOLE topbar (not just the right cluster) so
        // changes to the brand cluster or palette spacer that
        // squeeze the right cluster's available width still trigger
        // a relayout. The observer's callback is cheap (re-measures
        // a handful of buttons) so we can be generous with what we
        // listen to.
        var bar = document.getElementById('bowire-topbar') || rightEl;
        _topbarRightObserver = new ResizeObserver(function () {
            if (typeof _layoutTopbarRight === 'function') _layoutTopbarRight();
        });
        _topbarRightObserver.observe(bar);
        _topbarRightObservedEl = rightEl;
    }

    // Layout pass. Walks the right-cluster's tagged buttons in priority
    // order (lowest = collapses first), measures the cluster against
    // its container, hides priority buckets until the cluster fits.
    // Populates _topbarRightOverflowHidden so the NEXT render builds
    // the popover from the same list. The pass itself does NOT call
    // render(), it just mutates display + the hidden-list — so calling
    // it from a ResizeObserver doesn't loop.
    //
    // Hysteresis: when we hide an item we leave it hidden until the
    // cluster has at least HIDE_BACK_MARGIN px of slack — otherwise a
    // drag that crosses an item's exact boundary would unhide it on
    // the resize tick, then immediately re-hide it on the next tick
    // because the just-revealed item makes the cluster overflow again.
    // The visible result of that bounce was the "items pop in and back
    // out" thrash operators reported.
    var _TOPBAR_HIDE_BACK_MARGIN_PX = 8;

    function _layoutTopbarRight() {
        var rightEl = document.getElementById('bowire-topbar-right');
        var bar = document.getElementById('bowire-topbar');
        if (!rightEl || !bar) return;
        var overflowGroup = rightEl.querySelector('.bowire-topbar-right-overflow-group');
        var overflowBtn = document.getElementById('bowire-topbar-right-overflow-btn');
        if (!overflowGroup || !overflowBtn) return;

        // Catalogue every tagged button. data-topbar-priority of "1"
        // is the LAST to collapse (most important non-pinned), "5"
        // collapses FIRST. Always-visible buttons (Search /
        // Workspace / Env) have no priority attribute and are never
        // considered for collapse.
        var taggedNodes = rightEl.querySelectorAll('[data-topbar-priority]');
        var catalogue = [];
        for (var i = 0; i < taggedNodes.length; i++) {
            var n = taggedNodes[i];
            catalogue.push({
                node: n,
                id: n.id,
                priority: parseInt(n.dataset.topbarPriority, 10) || 99,
                label: n.dataset.topbarLabel || n.getAttribute('aria-label') || '',
                icon: n.dataset.topbarIcon || 'dots',
                // Semantic bucket carried into the popover so dividers
                // mirror the rail-strip's group separators.
                group: n.dataset.topbarGroup || null,
                disabled: !!n.disabled
            });
        }

        // Sort once. Highest priority number (= lowest importance)
        // collapses first; within a bucket the right-most sibling in
        // the catalogue collapses first (so e.g. About hides before
        // Help even though both are priority 5).
        var sorted = catalogue.slice().sort(function (a, b) {
            if (a.priority !== b.priority) return b.priority - a.priority;
            return catalogue.indexOf(b) - catalogue.indexOf(a);
        });

        // The overflow ⋮ button only takes width when there's actually
        // something hidden — so the natural-fit probe must run WITHOUT
        // the group's width counting. We measure both "fits with
        // everything visible + no ⋮" first; if that fits we're done.
        for (var k = 0; k < catalogue.length; k++) catalogue[k].node.style.display = '';
        overflowGroup.style.display = 'none';
        // Force a layout sync so the measurements below reflect
        // the reset display values. (Reading offsetWidth flushes
        // pending layout.)
        // eslint-disable-next-line no-unused-vars
        var _flush = rightEl.offsetWidth;

        var natural = _measureTopbarRightFootprint(bar, rightEl);
        if (natural.fits) {
            _commitTopbarRightHidden([], overflowGroup, overflowBtn);
            return;
        }

        // Doesn't fit — show the overflow group (now its width counts)
        // and walk the collapsible buttons low-priority-first, hiding
        // until we fit with a small slack margin. The slack margin
        // gives us hysteresis on the next resize tick: a hidden item
        // won't pop back out the moment the cluster JUST barely fits
        // without it.
        overflowGroup.style.display = '';
        overflowBtn.classList.add('has-overflow');

        var hidden = [];
        for (var s = 0; s < sorted.length; s++) {
            var probe = _measureTopbarRightFootprint(bar, rightEl);
            // Slack margin ONLY applies once we've already hidden at
            // least one item — the first probe runs against the
            // natural width and accepts a tight fit. Subsequent
            // probes require HIDE_BACK_MARGIN px headroom so that
            // restoring the most recently hidden item wouldn't push
            // us back into overflow on the next resize tick.
            var needed = hidden.length > 0 ? _TOPBAR_HIDE_BACK_MARGIN_PX : 0;
            if (probe.actual <= probe.available - needed + 0.5) break;
            sorted[s].node.style.display = 'none';
            hidden.push(sorted[s]);
        }

        // Hidden order matches sort order (lowest priority first);
        // reverse to display the highest-priority hidden item at the
        // TOP of the popover so the operator's eye lands on it first.
        hidden.reverse();
        _commitTopbarRightHidden(hidden.map(function (h) {
            return { id: h.id, label: h.label, icon: h.icon, group: h.group, disabled: h.disabled };
        }), overflowGroup, overflowBtn);
    }

    // Commit helper. Updates module state, the ⋮ button's
    // aria-label/title, and toggles .has-overflow. Short-circuits the
    // book-keeping when the hidden set matches the last layout pass —
    // no need to touch attributes that are already correct, and the
    // signature check is the idempotence guarantee the ResizeObserver
    // loop needs.
    function _commitTopbarRightHidden(hidden, overflowGroup, overflowBtn) {
        var sig = hidden.map(function (h) { return h.id; }).join('|');
        if (sig === _topbarRightLastHiddenSig) {
            // Same decision as last time. Still make sure the
            // overflow group's display is in sync (a render may have
            // reset it) — but skip the attribute writes.
            if (hidden.length === 0) {
                overflowGroup.style.display = 'none';
                overflowBtn.classList.remove('has-overflow');
            } else {
                overflowGroup.style.display = '';
                overflowBtn.classList.add('has-overflow');
            }
            _topbarRightOverflowHidden = hidden;
            return;
        }
        _topbarRightLastHiddenSig = sig;
        _topbarRightOverflowHidden = hidden;
        if (hidden.length === 0) {
            overflowGroup.style.display = 'none';
            overflowBtn.classList.remove('has-overflow');
        } else {
            overflowGroup.style.display = '';
            overflowBtn.classList.add('has-overflow');
        }
        var labels = hidden.map(function (h) { return h.label; });
        var ariaText = labels.length > 0
    ? t('topbar.moreList', { list: labels.join(', ') }) : t('topbar.more');
        overflowBtn.setAttribute('aria-label', ariaText);
        overflowBtn.setAttribute('title', ariaText);
    }

    // Helper: does the right cluster currently fit within its parent
    // bar? Uses the topbar's clientWidth minus the left/center
    // children's footprint as the budget. scrollWidth vs clientWidth
    // on the right cluster itself is unreliable because the cluster
    // has flex-shrink:0 — it just overflows the bar without
    // increasing its own scrollWidth.
    function _measureTopbarRightFootprint(bar, rightEl) {
        var barWidth = bar.clientWidth;
        // Sum the widths of every direct child of the bar EXCEPT
        // the right cluster; that's the budget consumed by the brand
        // cluster + the palette spacer. The remainder is what the
        // right cluster has to fit into.
        var siblingsWidth = 0;
        var children = bar.children;
        for (var i = 0; i < children.length; i++) {
            if (children[i] === rightEl) continue;
            siblingsWidth += children[i].getBoundingClientRect().width;
        }
        var available = barWidth - siblingsWidth;
        var actual = rightEl.getBoundingClientRect().width;
        // Tiny epsilon — sub-pixel rounding around the flex-gap can
        // make a cluster that visually fits report a 0.x px overflow.
        return { fits: actual <= available + 0.5, actual: actual, available: available };
    }

    // ResizeObserver hook for the activity rail. Idempotent — the
    // observer is created once and reused across renders. Re-runs the
    // layout pass whenever the rail's bounding box changes (e.g. the
    // bottom console drawer expanding live during a splitter drag).
    var _activityRailObserver = null;
    var _activityRailObservedEl = null;
    function _attachActivityRailObserver() {
        if (typeof ResizeObserver === 'undefined') return;
        var rail = document.getElementById('bowire-activity-rail');
        if (!rail) return;
        if (rail === _activityRailObservedEl) return;
        if (_activityRailObserver) _activityRailObserver.disconnect();
        _activityRailObserver = new ResizeObserver(function () {
            if (typeof _layoutActivityRail === 'function') _layoutActivityRail();
        });
        _activityRailObserver.observe(rail);
        _activityRailObservedEl = rail;
    }

    function attachSidebarSplitterDrag() {
        var splitter = document.getElementById('bowire-sidebar-splitter');
        var app = document.getElementById('bowire-app');
        // Expando property, not a dataset attribute — morphdom preserves
        // the node and removes attributes the fresh tree lacks, so a
        // data-* marker set after render never survives to guard the
        // next one. This is called unconditionally from render().
        if (!splitter || !app || splitter._bowireDragHooked) return;
        splitter._bowireDragHooked = true;
        // Helper — the collapsed marker lives on #bowire-app-body
        // (the app's inner row container), NOT document.body. Reading
        // it live keeps the handlers in sync with the latest render.
        function _isSidebarCollapsed() {
            var appBody = document.getElementById('bowire-app-body');
            return !!(appBody && appBody.classList.contains('bowire-sidebar-is-collapsed'));
        }
        // Click delegate with built-in double-click detection +
        // post-toggle dead-zone. Same source of truth for single +
        // double click; the browser's dblclick event is morphdom-
        // fragile (the first click can swap the splitter node before
        // dblclick fires). Tracking lastClickTime ourselves is robust.
        //
        // Behaviour:
        //   collapsed + ANY click on bar → expand, then ignore the
        //     trailing click of a dblclick for 500 ms so the user's
        //     double-tap doesn't toggle back to collapsed (which is
        //     the natural reaction if you expect double-click to work
        //     symmetrically with the expanded variant).
        //   expanded  + single click on bar → nothing (would be too
        //     easy to collapse accidentally aiming at the chevron).
        //   expanded  + double click on bar → collapse.
        var _lastClickTs = 0;
        var _toggleDeadUntil = 0;
        splitter.addEventListener('click', function (e) {
            // Click on chevron: its own onClick handles it; don't double-fire.
            if (e.target.closest('.bowire-sidebar-edge-toggle')) {
                _lastClickTs = 0;
                return;
            }
            // Suppress the browser's text-selection default on rapid
            // double-clicks. With this gone, dblclick on the bar no
            // longer triggers the OS / browser quick-action menu.
            e.preventDefault();
            var now = Date.now();
            // Inside the dead-zone (just expanded via the previous
            // click)? Swallow this click. Symmetry: a dblclick on the
            // collapsed bar reads as 'expand' (not 'expand-then-toggle').
            if (now < _toggleDeadUntil) {
                _lastClickTs = 0;
                return;
            }
            var isDouble = (now - _lastClickTs) < 500;
            _lastClickTs = isDouble ? 0 : now;
            if (_isSidebarCollapsed()) {
                if (typeof toggleSidebarCollapsed === 'function') toggleSidebarCollapsed();
                _toggleDeadUntil = now + 500;
            } else if (isDouble) {
                if (typeof toggleSidebarCollapsed === 'function') toggleSidebarCollapsed();
                _toggleDeadUntil = now + 500;
            }
        });
        // Suppress the browser's default dblclick action (text select,
        // word-highlight, OS quick-look) on the bar. The 'click'
        // handler above carries the toggle logic; this just keeps the
        // browser from drawing its own menu on top.
        splitter.addEventListener('dblclick', function (e) {
            if (e.target.closest('.bowire-sidebar-edge-toggle')) return;
            e.preventDefault();
        });
        splitter.addEventListener('mousedown', function (e) {
            // Snapshot the starting posture. When collapsed + the user
            // drags right, reveal the sidebar progressively (pan-open).
            // Operator: 'now the splitter, docked on the left, could
            // also open by pan/drag.' Previous behaviour
            // early-returned on collapsed + let the click delegate do
            // the expand only on click; now any drag past DRAG_THRESHOLD
            // ALSO opens + follows the pointer for width. Pure click
            // (no drag past threshold) still routes to the click
            // delegate for the simple expand.
            var startedCollapsed = _isSidebarCollapsed();

            // Don't preventDefault yet — we don't know if this is a
            // drag or a click on a child (like the chevron-toggle).
            // The browser will dispatch the chevron's click event on
            // mouseup-without-significant-movement; preventDefault
            // here would suppress it. We DO call preventDefault as
            // soon as a real drag is detected (below).
            e.stopPropagation();

            // Drag-vs-click threshold. Kept tiny (2 px) so the
            // chevron-toggle still clicks reliably on a steady
            // mousedown→mouseup, but small enough that the initial
            // "snap" when drag activates is imperceptible. Any
            // intentional drag overshoots 2 px in the first frame.
            var DRAG_THRESHOLD = 2;
            var startClientX = e.clientX;
            var dragStarted = false;

            // Pattern C extension — drag past this threshold (well
            // below SIDEBAR_WIDTH_MIN) triggers a collapse on mouse-
            // up. While dragging in the danger zone the sidebar gets
            // a translucent overlay as a "release to hide" preview.
            var COLLAPSE_THRESHOLD = 120; // px relative to the app
            var inCollapseZone = false;
            // Lock in the click offset relative to the splitter's left
            // edge at mousedown — that's how far inside the splitter
            // the user grabbed. Subtracting it from clientX during
            // move keeps the splitter's left edge aligned with the
            // grabbed-point so the splitter follows the cursor cleanly
            // instead of jumping ahead by the offset.
            var splitterRect = splitter.getBoundingClientRect();
            var grabOffsetX = e.clientX - splitterRect.left;

            function _enterDragMode() {
                if (dragStarted) return;
                dragStarted = true;
                document.body.style.cursor = 'ew-resize';
                document.body.style.userSelect = 'none';
                app.classList.add('is-resizing');
                // Reveal the sidebar the moment we cross the drag
                // threshold from a collapsed start. render() swaps the
                // splitter DOM node — but our mousemove / mouseup
                // listeners are attached to `document`, so they keep
                // firing + we re-query #bowire-sidebar inside onMove.
                // The grabOffsetX stays valid: the splitter's left edge
                // moves with the freshly-mounted sidebar but our width
                // math is app-relative, not splitter-relative.
                if (startedCollapsed
                    && typeof setSidebarCollapsed === 'function'
                    && typeof render === 'function') {
                    setSidebarCollapsed(false);
                    render();
                }
                // No re-baseline of grabOffsetX. With THRESHOLD=2 the
                // implied 2 px "snap" is small enough to be invisible,
                // and keeping the original grabOffsetX means the
                // cursor stays at the same relative position INSIDE
                // the splitter for the entire drag (no offset drift).
            }

            function onMove(ev) {
                // Threshold gate — small wiggles below DRAG_THRESHOLD
                // don't enter drag mode, so a quick click on the
                // chevron stays a click.
                if (!dragStarted) {
                    if (Math.abs(ev.clientX - startClientX) < DRAG_THRESHOLD) return;
                    _enterDragMode();
                }
                // Compute sidebar width relative to the app container's
                // left edge. The activity rail (48 px fixed) sits BEFORE
                // the sidebar, so its width has to be subtracted from
                // the cursor's app-relative X to get the sidebar's right
                // edge — without it the sidebar lands 48 px too wide
                // and the splitter visibly jumps right of the cursor on
                // the first move. getBoundingClientRect on the rail
                // catches future width changes; .width is 0 when the
                // rail isn't in the DOM (collapsed / embedded mode).
                var rect = app.getBoundingClientRect();
                var rail = document.getElementById('bowire-activity-rail');
                var railWidth = rail ? rail.getBoundingClientRect().width : 0;
                var raw = Math.round(ev.clientX - rect.left - railWidth - grabOffsetX);
                inCollapseZone = raw < COLLAPSE_THRESHOLD;
                // Re-query the sidebar per move — a pan-open drag that
                // fired render() inside _enterDragMode swaps the DOM
                // node so the mousedown-time capture would be stale.
                var sidebarEl = document.querySelector('#bowire-sidebar');
                if (sidebarEl) sidebarEl.classList.toggle('bowire-sidebar-collapse-preview', inCollapseZone);

                var w = raw;
                if (w < SIDEBAR_WIDTH_MIN) w = SIDEBAR_WIDTH_MIN;
                if (w > SIDEBAR_WIDTH_MAX) w = SIDEBAR_WIDTH_MAX;
                // Also cap at 70% of the viewport to prevent the user
                // from pushing the main pane to zero on small screens.
                var cap = Math.round(window.innerWidth * 0.7);
                if (w > cap) w = cap;
                sidebarWidth = w;
                app.style.setProperty('--bowire-sidebar-width', w + 'px');
            }
            function onUp() {
                document.removeEventListener('mousemove', onMove);
                document.removeEventListener('mouseup', onUp);
                // No drag means no resize happened — nothing to clean
                // up or persist. The browser will still dispatch the
                // chevron's click event for the toggle action.
                if (!dragStarted) return;
                document.body.style.cursor = '';
                document.body.style.userSelect = '';
                app.classList.remove('is-resizing');
                // Re-query per-event — the mousedown-time capture is
                // stale if the pan-open path called render(). See the
                // matching re-query in onMove for the same reason.
                var sidebarEl = document.querySelector('#bowire-sidebar');
                if (sidebarEl) sidebarEl.classList.remove('bowire-sidebar-collapse-preview');
                try { localStorage.setItem(SIDEBAR_WIDTH_KEY, String(sidebarWidth)); } catch { /* ignore */ }
                // Pattern C — if the user released the drag inside
                // the collapse zone, finish the gesture by hiding the
                // sidebar entirely. The width they had still persists
                // for the next show. Suppress the auto-collapse when
                // the drag STARTED collapsed (pan-open gesture): any
                // drag from a collapsed splitter reads as 'intent to
                // open', even if the release position lands inside
                // the collapse zone. Without this guard a short
                // pan-open would flash the sidebar in + straight out.
                if (inCollapseZone && !startedCollapsed) {
                    setSidebarCollapsed(true);
                    render();
                }
            }
            document.addEventListener('mousemove', onMove);
            document.addEventListener('mouseup', onUp);
        });

        // The native dblclick → toggleSidebarCollapsed handler that
        // used to sit here has been retired. It duplicated the toggle
        // that the click delegate above already performs via its own
        // isDouble tracking, and the two cancelled each other out
        // once the Option-Y anchor+overlay refactor stabilised the
        // splitter node (before that, morphdom's swap-out of the
        // splitter mid-double-click killed the native event before
        // it could fire, hiding the duplication). Operator: 'tested:
        // for closing, because I no longer get into the docked mode'.
        // Only the pop-up-suppression dblclick handler at
        // ~1283 remains — that one just preventDefaults the browser's
        // default word-select behaviour.
    }

    // ---- Unified right-side drawer (#299) ----
    // Hosts Assistant + Help in a single right-edge slot. When both
    // panels are open a tab strip appears in the header; when only
    // one is open the chrome is identical to the legacy single
    // drawer. Close per-tab via the X on each tab; close drawer-wide
    // is implicit (closing the last tab dismisses the chrome).
    //
    // Active tab is sticky (localStorage via rightDrawerActiveTab in
    // prologue) so reopening lands the operator on the panel they
    // used last.
    // #164 — pass/fail accessory for the Tests drawer tab. Counts
    // results of the last assertion run for the active method. Returns
    // null when there's nothing to show (no method, no assertions).
    function _testsTabAccessory() {
        if (!selectedMethod || !selectedService) return null;
        if (typeof getTestsFor !== 'function') return null;
        var tests;
        try { tests = getTestsFor(selectedService.name, selectedMethod.name); }
        catch { return null; }
        if (!Array.isArray(tests) || tests.length === 0) return null;
        var results = (typeof lastAssertionResults === 'object' && lastAssertionResults) || {};
        var pass = 0, fail = 0, untested = 0;
        for (var i = 0; i < tests.length; i++) {
            var r = results[tests[i].id];
            if (r === undefined) untested++;
            else if (r.pass) pass++;
            else fail++;
        }
        var label, cls, title;
        if (fail > 0) {
            label = pass + '/' + tests.length;
            cls = 'bowire-tests-tab-accessory bowire-tests-tab-accessory-fail';
            title = t('tests.tabMixed',
                { fail: fail, pass: pass, untested: untested });
        } else if (untested === tests.length) {
            label = String(tests.length);
            cls = 'bowire-tests-tab-accessory';
            // #688 - one message, two shapes.
            title = t(tests.length === 1 ? 'tests.tabNoneRunOne'
                : 'tests.tabNoneRunMany', { count: tests.length });
        } else {
            label = pass + '/' + tests.length;
            cls = 'bowire-tests-tab-accessory bowire-tests-tab-accessory-pass';
            title = t('tests.tabPassing', { pass: pass, untested: untested });
        }
        return el('span', { className: cls, title: title, textContent: label });
    }

    // #168 — Activity drawer body. Chronological list of every
    // recorded action (newest at top), each row with a one-line
    // description, a relative timestamp, and an Undo button while the
    // entry is still reversible. Expired entries (post-reload, closure
    // is gone) render greyed-out so the timeline still tells the
    // operator what happened, just without the undo affordance.
    function _renderActivityDrawerBody() {
        var wrap = el('div', { className: 'bowire-activity-drawer-body' });
        var header = el('div', { className: 'bowire-activity-drawer-header' });
        var redoableCount = (typeof actionLogRedoStack !== 'undefined'
            && Array.isArray(actionLogRedoStack)) ? actionLogRedoStack.length : 0;
        // #194 — multi-select bulk-undo. activitySelected lives in
        // prologue.js so other surfaces (e.g. command palette) could
        // pivot off it later. When at least one row is checked, the
        // header gains an 'Undo N selected' button that walks the
        // selected ids in newest-first log order.
        var selCount = (typeof activitySelected !== 'undefined'
            && activitySelected && typeof activitySelected.size === 'number')
            ? activitySelected.size : 0;
        header.appendChild(el('button', {
            type: 'button',
            className: 'bowire-activity-action',
            disabled: (typeof availableActionCount === 'function' && availableActionCount() === 0) ? 'disabled' : null,
            title: t('activity.undoTitle'),
            textContent: t('common.undo'),
            onClick: function () {
                if (typeof undoLastAction === 'function') {
                    var u = undoLastAction();
                    if (u && typeof toast === 'function') toast(t('actionLog.undone', { title: actionTitle(u) }), 'info');
                    render();
                }
            }
        }));
        header.appendChild(el('button', {
            type: 'button',
            className: 'bowire-activity-action',
            disabled: redoableCount === 0 ? 'disabled' : null,
            title: t('activity.redoTitle'),
            textContent: t('activity.redo'),
            onClick: function () {
                if (typeof redoLastAction === 'function') {
                    var r = redoLastAction();
                    if (r && typeof toast === 'function') toast(t('actionLog.redone', { title: actionTitle(r) }), 'info');
                    render();
                }
            }
        }));
        if (selCount > 0) {
            header.appendChild(el('button', {
                type: 'button',
                className: 'bowire-activity-action bowire-activity-action-primary',
                title: t('activity.undoSelectedTitle', { count: selCount }),
                textContent: t('activity.undoSelected', { count: selCount }),
                onClick: function () {
                    if (typeof undoActionsByIds !== 'function') return;
                    var rolled = undoActionsByIds(Array.from(activitySelected));
                    activitySelected.clear();
                    if (rolled.length > 0 && typeof toast === 'function') {
                        // #688 - one message, two shapes.
                    toast(t(rolled.length === 1 ? 'activity.undoneCount.one' : 'activity.undoneCount.many',
                        { count: rolled.length }), 'info');
                    }
                    render();
                }
            }));
            header.appendChild(el('button', {
                type: 'button',
                className: 'bowire-activity-action',
                title: t('activity.clearSelection'),
                textContent: t('activity.clearSelection'),
                onClick: function () {
                    activitySelected.clear();
                    render();
                }
            }));
        }
        header.appendChild(el('span', { style: 'flex:1' }));
        header.appendChild(el('button', {
            type: 'button',
            className: 'bowire-activity-action bowire-activity-action-danger',
            disabled: (typeof actionLog !== 'undefined' && actionLog.length === 0) ? 'disabled' : null,
            title: t('activity.clearTitle'),
            textContent: t('rb.history.clear'),
            onClick: function () {
                if (typeof clearActionLog === 'function') clearActionLog();
                render();
            }
        }));
        wrap.appendChild(header);

        var list = el('div', { className: 'bowire-activity-list' });
        if (typeof actionLog === 'undefined' || actionLog.length === 0) {
            list.appendChild(el('p', {
                className: 'bowire-drawer-empty',
                textContent: t('activity.empty')
            }));
        } else {
            actionLog.forEach(function (entry) {
                var isSelectable = entry.status === 'available' && typeof entry.undoFn === 'function';
                var isChecked = isSelectable && activitySelected && activitySelected.has(entry.id);
                var row = el('div', {
                    className: 'bowire-activity-row bowire-activity-row-' + entry.status
                        + (isChecked ? ' bowire-activity-row-selected' : '')
                });
                // #194 — per-row checkbox for multi-select. Only
                // selectable entries (status==='available' + has
                // undoFn) get a real checkbox; expired / undone
                // entries render a reserved-width spacer so the
                // rail / title columns stay aligned.
                if (isSelectable) {
                    row.appendChild(el('input', {
                        type: 'checkbox',
                        className: 'bowire-activity-row-check',
                        checked: isChecked ? 'checked' : null,
                        'aria-label': t('activity.selectForBulk'),
                        onChange: function (e) {
                            if (e.target.checked) activitySelected.add(entry.id);
                            else activitySelected.delete(entry.id);
                            render();
                        }
                    }));
                } else {
                    row.appendChild(el('span', { className: 'bowire-activity-row-check-spacer' }));
                }
                var meta = el('div', { className: 'bowire-activity-meta' });
                meta.appendChild(el('div', {
                    className: 'bowire-activity-title',
                    // #689 — resolved here, so a language switch re-renders the row in
                    // the new language instead of leaving it as it was written.
                    textContent: actionTitle(entry)
                }));
                meta.appendChild(el('div', {
                    className: 'bowire-activity-time',
                    textContent: _formatRelativeTime(entry.ts) + ' · ' + entry.kind
                        + (entry.rail ? ' · ' + entry.rail : '')
                        + (entry.status === 'undone' ? ' · ' + t('activity.undone')
                            : (entry.status === 'expired' ? ' · ' + t('activity.expired') : ''))
                }));
                row.appendChild(meta);
                if (isSelectable) {
                    row.appendChild(el('button', {
                        type: 'button',
                        className: 'bowire-activity-row-undo',
                        title: t('activity.undoOne'),
                        textContent: t('common.undo'),
                        onClick: function () {
                            try {
                                entry.undoFn();
                                entry.status = 'undone';
                                if (entry.redoFn) actionLogRedoStack.unshift(entry);
                                activitySelected.delete(entry.id);
                                _persistActionLog();
                                if (typeof toast === 'function') toast(t('actionLog.undone', { title: actionTitle(entry) }), 'info');
                                render();
                            } catch (e) {
                                console.warn('[actionLog] undo failed', entry.kind, e);
                                if (typeof toast === 'function') toast(t('activity.undoFailed', { title: actionTitle(entry) }), 'error');
                            }
                        }
                    }));
                }
                list.appendChild(row);
            });
        }
        wrap.appendChild(list);
        return wrap;
    }

    function _formatRelativeTime(ts) {
        if (!ts) return t('common.justNow');
        var diff = Date.now() - ts;
        if (diff < 0 || diff < 30 * 1000) return t('common.justNow');
        if (diff < 60 * 1000) return Math.floor(diff / 1000) + 's ago';
        if (diff < 60 * 60 * 1000) return Math.floor(diff / 60000) + 'm ago';
        if (diff < 24 * 60 * 60 * 1000) return Math.floor(diff / 3600000) + 'h ago';
        return Math.floor(diff / 86400000) + 'd ago';
    }

    // #296 — Global Trash drawer. Modal-style overlay aggregating
    // every soft-deleted bucket in the active workspace: recordings
    // trash, collections trash, recently-closed request tabs, and
    // (placeholder until #194) workspaces. The per-rail trash
    // sections in the sidebar stay untouched — this is an additional
    // entry, not a replacement.
    //
    // TTL display per item is "Deleted N days/hours ago — will be
    // purged in (30-N) days" so the operator sees both how recent
    // the delete was and how much window remains. Aggregate
    // actions (Empty trash / Restore all) sit at the footer and
    // confirm before mutating.
    function renderGlobalTrashOverlay() {
        if (!globalTrashOpen) return null;

        var rec = (typeof recordingsTrash !== 'undefined' && Array.isArray(recordingsTrash))
            ? recordingsTrash : [];
        var col = (typeof collectionsTrash !== 'undefined' && Array.isArray(collectionsTrash))
            ? collectionsTrash : [];
        var tabs = (typeof tabsTrash !== 'undefined' && Array.isArray(tabsTrash))
            ? tabsTrash : [];
        // #194 — workspaces are now a real bucket here.
        var wsTrashLocal = (typeof workspacesTrash !== 'undefined' && Array.isArray(workspacesTrash))
            ? workspacesTrash : [];
        var totalCount = rec.length + col.length + tabs.length + wsTrashLocal.length;

        var backdrop = el('div', {
            id: 'bowire-trash-backdrop',
            className: 'bowire-trash-backdrop',
            onClick: function (e) {
                if (e.target === e.currentTarget) {
                    globalTrashOpen = false;
                    render();
                }
            }
        });
        var modal = el('div', {
            className: 'bowire-trash-modal',
            onClick: function (e) { e.stopPropagation(); }
        });

        // Header
        var header = el('div', { className: 'bowire-trash-modal-header' });
        header.appendChild(el('div', { className: 'bowire-trash-modal-title-row' },
            el('span', {
                className: 'bowire-trash-modal-title-icon',
                innerHTML: svgIcon('trash'),
                style: 'width:16px;height:16px;display:flex'
            }),
            el('span', {
                className: 'bowire-trash-modal-title',
                textContent: t(totalCount === 1 ? 'trash.heading.one' : 'trash.heading.many',
                    { count: totalCount })
            })
        ));
        header.appendChild(el('button', {
            type: 'button',
            className: 'bowire-trash-modal-close',
            title: t('settings.closeEsc'),
            'aria-label': t('trash.closeAria'),
            innerHTML: svgIcon('close'),
            onClick: function () {
                globalTrashOpen = false;
                render();
            }
        }));
        modal.appendChild(header);

        var body = el('div', { className: 'bowire-trash-modal-body' });

        // Refactor: the four buckets are now a unified, searchable
        // + filter-chipped list. Per-kind config (label, name
        // accessor, restore + delete-forever handlers) lives in this
        // map; the unified renderer fans each row's actions out via
        // its `_kind` discriminator. Kept inline to keep the four
        // closures sharing the same `rec` / `col` / `tabs` / `ws`
        // bindings captured above.
        var ws = (typeof workspacesTrash !== 'undefined' && Array.isArray(workspacesTrash))
            ? workspacesTrash : [];
        var kindConfig = {
            recordings: {
                label: t('sidebar.recordings.title'),
                badge: 'recording',
                entries: rec,
                nameOf: function (e) { return e && e.name ? e.name : '(unnamed recording)'; },
                onRestore: function (entry) {
                    if (!entry || !entry.entry) return;
                    if (typeof recordingsList !== 'undefined' && Array.isArray(recordingsList)) {
                        recordingsList.splice(Math.min(entry.originalIdx || recordingsList.length,
                            recordingsList.length), 0, entry.entry);
                        if (typeof persistRecordings === 'function') persistRecordings();
                    }
                    var idx = rec.indexOf(entry);
                    if (idx >= 0) rec.splice(idx, 1);
                    if (typeof persistRecordingsTrash === 'function') persistRecordingsTrash();
                },
                onDeleteForever: function (entry) {
                    var idx = rec.indexOf(entry);
                    if (idx >= 0) rec.splice(idx, 1);
                    if (typeof persistRecordingsTrash === 'function') persistRecordingsTrash();
                }
            },
            collections: {
                label: t('sidebar.collections.title'),
                badge: 'collection',
                entries: col,
                nameOf: function (e) { return e && e.name ? e.name : '(unnamed collection)'; },
                onRestore: function (entry) {
                    if (!entry || !entry.entry) return;
                    if (typeof collectionsList !== 'undefined' && Array.isArray(collectionsList)) {
                        collectionsList.splice(Math.min(entry.originalIdx || collectionsList.length,
                            collectionsList.length), 0, entry.entry);
                        if (typeof persistCollections === 'function') persistCollections();
                    }
                    var idx = col.indexOf(entry);
                    if (idx >= 0) col.splice(idx, 1);
                    if (typeof persistCollectionsTrash === 'function') persistCollectionsTrash();
                },
                onDeleteForever: function (entry) {
                    var idx = col.indexOf(entry);
                    if (idx >= 0) col.splice(idx, 1);
                    if (typeof persistCollectionsTrash === 'function') persistCollectionsTrash();
                }
            },
            tabs: {
                label: t('trash.tabs'),
                badge: 'tab',
                entries: tabs,
                nameOf: function (e) {
                    if (!e) return t('activity.unknownTab');
                    if (e.methodKey && e.serviceKey) return e.serviceKey + ' · ' + e.methodKey;
                    if (e.methodKey) return e.methodKey;
                    if (e.serviceKey) return e.serviceKey;
                    return t('activity.unnamedTab');
                },
                onRestore: function (entry) {
                    if (typeof restoreClosedTab === 'function') {
                        var ok = restoreClosedTab(entry);
                        if (ok) {
                            var idx = tabs.indexOf(entry);
                            if (idx >= 0) tabs.splice(idx, 1);
                            if (typeof persistTabsTrash === 'function') persistTabsTrash();
                        }
                    }
                },
                onDeleteForever: function (entry) {
                    var idx = tabs.indexOf(entry);
                    if (idx >= 0) tabs.splice(idx, 1);
                    if (typeof persistTabsTrash === 'function') persistTabsTrash();
                }
            },
            workspaces: {
                label: t('sidebar.ws.title'),
                badge: t('trash.kindWorkspace'),
                entries: ws,
                nameOf: function (e) {
                    if (!e || !e.workspace) return t('activity.unnamedWorkspace');
                    return e.workspace.name || '(unnamed workspace)';
                },
                onRestore: function (entry) {
                    if (typeof restoreWorkspaceFromTrash === 'function') {
                        restoreWorkspaceFromTrash(entry);
                    }
                },
                onDeleteForever: function (entry) {
                    if (typeof purgeWorkspaceFromTrash === 'function') {
                        purgeWorkspaceFromTrash(entry);
                    }
                }
            }
        };

        // Build the flat, kind-tagged entry list. Each entry gets a
        // synthetic `_kind` discriminator so the row renderer can
        // dispatch into the right kindConfig entry.
        var flat = [];
        ['recordings', 'collections', 'tabs', 'workspaces'].forEach(function (k) {
            kindConfig[k].entries.forEach(function (entry) {
                if (entry) flat.push({ _kind: k, _trash: entry });
            });
        });

        // Visible subset after applying chip filters + search.
        // Sorted newest-first by deletedAt so the most-recently
        // trashed item is always at the top of the list.
        var query = (globalTrashFilterState.query || '').trim().toLowerCase();
        var visible = flat.filter(function (row) {
            if (!globalTrashFilterState.kinds[row._kind]) return false;
            if (!query) return true;
            var name = kindConfig[row._kind].nameOf(row._trash.entry);
            return (name || '').toLowerCase().indexOf(query) >= 0;
        }).sort(function (a, b) {
            return (b._trash.deletedAt || 0) - (a._trash.deletedAt || 0);
        });

        if (totalCount > 0) {
            body.appendChild(_renderTrashUnifiedList({
                kindConfig: kindConfig,
                flat: flat,
                visible: visible
            }));
        } else {
            // Empty trash everywhere — skip the search box + filter
            // chips (nothing to search or toggle) and just show the
            // empty-state hint.
            body.appendChild(el('div', {
                className: 'bowire-trash-unified-empty',
                textContent: t('trash.empty')
            }));
        }

        modal.appendChild(body);

        // Footer with aggregate actions. Operates on the FILTERED
        // view: when chips exclude a kind or the search box narrows
        // the list, the button label flips to "Empty filtered (N)" /
        // "Restore filtered (N)" so the operator can see the scope
        // before clicking. With no filter applied the labels stay
        // "Empty trash" / "Restore all" — matching the original
        // language for the no-filter common case.
        var footer = el('div', { className: 'bowire-trash-modal-footer' });
        var visibleCount = visible.length;
        var filterActive = visibleCount !== totalCount;
        var emptyDisabled = visibleCount === 0;
        var restoreDisabled = visibleCount === 0;
        var emptyLabel = filterActive
            ? t('trash.emptyFilteredCount', { count: visibleCount })
            : t('sidebar.trash.empty');
        var restoreLabel = filterActive
            ? t('trash.restoreFilteredCount', { count: visibleCount })
            : t('trash.restoreAll');
        var emptyTitle;
        if (emptyDisabled) {
            emptyTitle = filterActive ? t('trash.noMatchFilter') : t('trash.alreadyEmpty');
        } else {
            emptyTitle = filterActive
                ? t(visibleCount === 1 ? 'trash.purgeVisibleOne'
                    : 'trash.purgeVisibleMany', { count: visibleCount })
                : t('trash.purgeEveryTitle');
        }
        var restoreTitle;
        if (restoreDisabled) {
            restoreTitle = filterActive ? t('trash.noMatchFilter') : t('trash.isEmpty');
        } else {
            restoreTitle = filterActive
                ? t(visibleCount === 1 ? 'trash.restoreVisibleOne'
                    : 'trash.restoreVisibleMany', { count: visibleCount })
                : t('trash.restoreEveryTitle');
        }
        footer.appendChild(el('button', {
            type: 'button',
            className: 'bowire-trash-modal-action bowire-trash-modal-action-danger',
            disabled: emptyDisabled ? 'disabled' : null,
            title: emptyTitle,
            textContent: emptyLabel,
            onClick: function () {
                if (emptyDisabled) return;
                if (typeof bowireConfirm !== 'function') return;
                var prompt = filterActive
                    ? t(visibleCount === 1 ? 'trash.purgeVisibleAskOne'
                            : 'trash.purgeVisibleAskMany',
                            { count: visibleCount })
                    : t('trash.purgeAllAsk', { count: visibleCount });
                bowireConfirm(
                    prompt,
                    function () {
                        // Walk the visible set newest-first so splice
                        // indices stay stable. Workspaces use the
                        // purge helper to clean their per-workspace
                        // localStorage namespace; the other buckets
                        // just splice + persist.
                        visible.forEach(function (row) {
                            try { kindConfig[row._kind].onDeleteForever(row._trash); }
                            catch (e) { console.warn('[trash] empty-filtered failed', row._kind, e); }
                        });
                        if (typeof persistWorkspacesTrash === 'function'
                            && globalTrashFilterState.kinds.workspaces) {
                            persistWorkspacesTrash();
                        }
                        render();
                    },
                    {
                        title: filterActive ? t('trash.emptyFiltered') : t('sidebar.trash.empty'),
                        confirmText: t('sidebar.deleteCount', { count: visibleCount }),
                        danger: true
                    }
                );
            }
        }));
        footer.appendChild(el('button', {
            type: 'button',
            className: 'bowire-trash-modal-action',
            disabled: restoreDisabled ? 'disabled' : null,
            title: restoreTitle,
            textContent: restoreLabel,
            onClick: function () {
                if (restoreDisabled) return;
                if (typeof bowireConfirm !== 'function') return;
                var prompt = filterActive
                    ? t(visibleCount === 1 ? 'trash.restoreVisibleAskOne'
                            : 'trash.restoreVisibleAskMany',
                            { count: visibleCount })
                    : t('trash.restoreAllAsk', { count: visibleCount });
                bowireConfirm(
                    prompt,
                    function () {
                        visible.forEach(function (row) {
                            try { kindConfig[row._kind].onRestore(row._trash); }
                            catch (e) { console.warn('[trash] restore-filtered failed', row._kind, e); }
                        });
                        render();
                    },
                    {
                        title: filterActive ? t('trash.restoreFiltered') : t('trash.restoreAll'),
                        confirmText: t('trash.restoreCount', { count: visibleCount })
                    }
                );
            }
        }));
        footer.appendChild(el('span', { style: 'flex:1' }));
        footer.appendChild(el('button', {
            type: 'button',
            className: 'bowire-trash-modal-action',
            textContent: t('common.cancel'),
            onClick: function () {
                globalTrashOpen = false;
                render();
            }
        }));
        modal.appendChild(footer);

        backdrop.appendChild(modal);
        return backdrop;
    }

    // Unified searchable + filter-chipped list inside the global
    // trash overlay. Replaces the previous per-bucket sections after
    // operator feedback: "the groups for the trash items should
    // rather be solved via search and predefined filter chips".
    // Header: search input (debounced 100ms) + filter-chip row, one
    // chip per kind with its count. Body: filtered, sorted (newest
    // deletedAt first) list of rows. Each row carries a small
    // type badge before the name + a Restore / Delete-forever pair,
    // dispatched into the right kindConfig entry via row._kind.
    function _renderTrashUnifiedList(opts) {
        var kindConfig = opts.kindConfig;
        var flat = opts.flat;
        var visible = opts.visible;

        var section = el('div', { className: 'bowire-trash-unified' });

        // ---- Search box ----
        var searchWrap = el('div', { className: 'bowire-trash-search' });
        searchWrap.appendChild(el('span', {
            className: 'bowire-trash-search-icon',
            innerHTML: (typeof svgIcon === 'function' ? svgIcon('search') : ''),
            'aria-hidden': 'true'
        }));
        var searchInput = el('input', {
            type: 'text',
            className: 'bowire-trash-search-input',
            placeholder: t('trash.search'),
            value: globalTrashFilterState.query || '',
            'aria-label': t('trash.searchAria'),
            onInput: function (e) {
                var v = e.target.value || '';
                // Debounce the re-render so typing doesn't churn
                // the modal on every keystroke. Module-scope timer
                // so successive renders share the cancel handle.
                if (_globalTrashSearchTimer) {
                    clearTimeout(_globalTrashSearchTimer);
                    _globalTrashSearchTimer = null;
                }
                _globalTrashSearchTimer = setTimeout(function () {
                    globalTrashFilterState.query = v;
                    persistGlobalTrashFilterState();
                    render();
                }, 100);
            }
        });
        searchWrap.appendChild(searchInput);
        if (globalTrashFilterState.query) {
            searchWrap.appendChild(el('button', {
                type: 'button',
                className: 'bowire-trash-search-clear',
                title: t('trash.clearSearch'),
                'aria-label': t('trash.clearSearch'),
                textContent: '×',
                onClick: function () {
                    globalTrashFilterState.query = '';
                    persistGlobalTrashFilterState();
                    render();
                }
            }));
        }
        section.appendChild(searchWrap);

        // ---- Filter chips ----
        var chipsRow = el('div', { className: 'bowire-trash-filter-chips' });
        chipsRow.appendChild(el('span', {
            className: 'bowire-trash-filter-chips-label',
            textContent: t('trash.filter')
        }));
        ['recordings', 'collections', 'tabs', 'workspaces'].forEach(function (kind) {
            var cfg = kindConfig[kind];
            var count = cfg.entries.length;
            var on = !!globalTrashFilterState.kinds[kind];
            var disabled = count === 0;
            var label = cfg.label + ' (' + count + ')';
            var title;
            if (disabled) title = t('trash.chip.none', { label: cfg.label });
            else if (on) title = t('trash.chip.hide', { label: cfg.label });
            else title = t('trash.chip.show', { label: cfg.label });
            chipsRow.appendChild(el('button', {
                type: 'button',
                className: 'bowire-trash-chip',
                'data-state': on ? 'on' : 'off',
                'data-kind': kind,
                'aria-pressed': on ? 'true' : 'false',
                disabled: disabled ? 'disabled' : null,
                title: title,
                textContent: label,
                onClick: function () {
                    if (disabled) return;
                    globalTrashFilterState.kinds[kind] = !on;
                    persistGlobalTrashFilterState();
                    render();
                }
            }));
        });
        section.appendChild(chipsRow);

        // ---- Unified list ----
        var list = el('div', { className: 'bowire-trash-unified-list' });
        if (visible.length === 0) {
            // Either everything is filtered out, or the search query
            // didn't match. Either way: give the operator a hint they
            // can fix it.
            var hint;
            if (flat.length === 0) {
                hint = t('trash.empty');
            } else if (globalTrashFilterState.query) {
                hint = t('trash.noMatchQuery',
                    { query: globalTrashFilterState.query });
            } else {
                hint = t('trash.noMatchFilterHint');
            }
            list.appendChild(el('div', {
                className: 'bowire-trash-unified-empty',
                textContent: hint
            }));
        } else {
            visible.forEach(function (row) {
                var cfg = kindConfig[row._kind];
                var trashed = row._trash;
                var name = cfg.nameOf(trashed.entry);
                var ageMs = Date.now() - (trashed.deletedAt || Date.now());
                var ageDays = Math.floor(ageMs / (24 * 60 * 60 * 1000));
                var ageLabel;
                if (ageMs < 60 * 60 * 1000) ageLabel = t('trash.ageUnderHour');
                else if (ageMs < 24 * 60 * 60 * 1000) {
                    ageLabel = t('trash.ageHours', { hours: Math.floor(ageMs / 3600000) });
                } else {
                    // #688 - one message, two shapes.
                    ageLabel = t(ageDays === 1 ? 'trash.ageDayOne' : 'trash.ageDayMany',
                        { count: ageDays });
                }
                var purgeIn = Math.max(0, 30 - ageDays);
                // #688 - one message, two shapes.
                var ttlNote = t(purgeIn === 1 ? 'trash.ttlNoteOne' : 'trash.ttlNoteMany',
                    { age: ageLabel, count: purgeIn });

                var rowEl = el('div', {
                    className: 'bowire-trash-bucket-row bowire-trash-unified-row',
                    'data-kind': row._kind
                });
                var meta = el('div', { className: 'bowire-trash-bucket-row-meta' });
                var nameRow = el('div', { className: 'bowire-trash-unified-row-name-row' });
                nameRow.appendChild(el('span', {
                    className: 'bowire-trash-unified-badge',
                    'data-kind': row._kind,
                    textContent: cfg.badge
                }));
                nameRow.appendChild(el('span', {
                    className: 'bowire-trash-bucket-row-name',
                    textContent: name
                }));
                meta.appendChild(nameRow);
                meta.appendChild(el('div', {
                    className: 'bowire-trash-bucket-row-ttl',
                    textContent: ttlNote
                }));
                rowEl.appendChild(meta);

                rowEl.appendChild(el('button', {
                    type: 'button',
                    className: 'bowire-trash-bucket-row-action',
                    title: t('sidebar.trash.restore'),
                    textContent: t('sidebar.trash.restore'),
                    onClick: function () {
                        try { cfg.onRestore(trashed); }
                        catch (e) { console.warn('[trash] restore failed', row._kind, e); }
                        render();
                    }
                }));
                rowEl.appendChild(el('button', {
                    type: 'button',
                    className: 'bowire-trash-bucket-row-action bowire-trash-bucket-row-action-danger',
                    title: t('trash.deleteForever'),
                    textContent: t('trash.deleteForever'),
                    onClick: function () {
                        if (typeof bowireConfirm !== 'function') return;
                        bowireConfirm(
                            t('trash.purgeConfirm', { name: name }),
                            function () {
                                try { cfg.onDeleteForever(trashed); }
                                catch (e) { console.warn('[trash] delete-forever failed', row._kind, e); }
                                render();
                            },
                            { title: t('trash.deleteForever'), confirmText: t('common.delete'), danger: true }
                        );
                    }
                }));

                list.appendChild(rowEl);
            });
        }
        section.appendChild(list);
        return section;
    }

    // #1243 — the right drawer's width bounds. The low end is the
    // stylesheet's min-width; the high end leaves the main pane room.
    var RIGHT_DRAWER_WIDTH_MIN = 280;
    var RIGHT_DRAWER_MAIN_MIN = 320;

    /**
     * #1243 — a width for the right drawer, held inside its bounds for a
     * window viewportWidth px wide: at least 280 px, at
     * most 70 % of the window and never so wide that the main pane has less
     * than 320 px.
     */
    function clampRightDrawerWidth(px, viewportWidth) {
        var max = Math.max(RIGHT_DRAWER_WIDTH_MIN,
            Math.min(Math.floor(viewportWidth * 0.7), viewportWidth - RIGHT_DRAWER_MAIN_MIN));
        return Math.round(Math.min(max, Math.max(RIGHT_DRAWER_WIDTH_MIN, px)));
    }

    /**
     * #1243 — the right drawer gets the left side panel's affordance: a
     * splitter on its inner edge that changes its width, kept like the
     * side panel's. Dragging left widens it; the arrow keys move it by 16 px;
     * a double click goes back to the default width.
     */
    function withRightDrawerSplitter(drawer) {
        if (!drawer) return drawer;
        if (rightDrawerWidth > 0) {
            drawer.style.width = clampRightDrawerWidth(rightDrawerWidth, window.innerWidth) + 'px';
        }
        function apply(next) {
            rightDrawerWidth = clampRightDrawerWidth(next, window.innerWidth);
            drawer.style.width = rightDrawerWidth + 'px';
        }
        var splitter = el('div', {
            className: 'bowire-right-drawer-splitter',
            role: 'separator',
            tabindex: '0',
            'aria-orientation': 'vertical',
            'aria-label': t('drawer.resize'),
            title: t('drawer.resizeTitle')
        });
        splitter.addEventListener('mousedown', function (e) {
            if (e.button !== 0) return;
            e.preventDefault();
            var startX = e.clientX;
            var startWidth = drawer.getBoundingClientRect().width;
            function onMove(ev) { apply(startWidth + (startX - ev.clientX)); }
            function onUp() {
                document.removeEventListener('mousemove', onMove);
                document.removeEventListener('mouseup', onUp);
                document.body.classList.remove('bowire-resizing-horizontal');
                persistRightDrawerWidth();
            }
            document.body.classList.add('bowire-resizing-horizontal');
            document.addEventListener('mousemove', onMove);
            document.addEventListener('mouseup', onUp);
        });
        splitter.addEventListener('keydown', function (e) {
            var step = e.key === 'ArrowLeft' ? 16 : e.key === 'ArrowRight' ? -16 : 0;
            if (!step) return;
            e.preventDefault();
            apply(drawer.getBoundingClientRect().width + step);
            persistRightDrawerWidth();
        });
        splitter.addEventListener('dblclick', function (e) {
            e.preventDefault();
            rightDrawerWidth = 0;
            drawer.style.width = '';
            persistRightDrawerWidth();
        });
        drawer.insertBefore(splitter, drawer.firstChild);
        return drawer;
    }

    // #1239 — the pending status call the drawer waits for, or null.
    var assistantStatusWait = null;

    /**
     * #1239 — the Assistant tab's status dot, from what the AI package
     * knows: 'loading' until its first status call settled, then
     * 'connected', 'idle' (no model) or 'missing' (no package).
     *
     * @param {object|null} ai window.__bowireAi, or null when the package's
     *        script is not on the page.
     * @returns {{state: string, title: string}}
     */
    function assistantStatusIndicator(ai) {
        if (!ai || typeof ai.getStatus !== 'function') {
            return { state: 'missing', title: t('ai.statusNotInstalled') };
        }
        var known = typeof ai.isStatusKnown === 'function' ? ai.isStatusKnown() : true;
        if (!known) return { state: 'loading', title: t('ai.statusLoading') };
        var st = ai.getStatus();
        if (st && st.hasClient) {
            return {
                state: 'connected',
                title: t('ai.statusConnected', {
                    provider: st.providerId || t('settings.versionUnknown'),
                    model: st.model || t('settings.ai.defaultModel')
                })
            };
        }
        if (st === null || st === undefined) return { state: 'missing', title: t('ai.statusNotInstalled') };
        return { state: 'idle', title: t('ai.statusNoModel') };
    }

    function renderUnifiedRightDrawer(open) {
        return withRightDrawerSplitter(renderUnifiedRightDrawerContent(open));
    }

    function renderUnifiedRightDrawerContent(open) {
        var tabs = [];
        if (open.assistant) {
            // Build the Assistant status dot once, reuse it as the
            // tab's status accessory. Same three states as the
            // legacy single-drawer header.
            var aiApi = (typeof window.__bowireAi === 'object' && window.__bowireAi)
                ? window.__bowireAi
                : null;
            var indicator = assistantStatusIndicator(aiApi);
            var statusClass = 'bowire-ai-status-dot bowire-ai-status-dot-' + indicator.state;
            var statusTitle = indicator.title;
            // #1239 — the status is not known yet: ask, and draw the drawer
            // again once the answer is in. One wait at a time, so the renders
            // in between do not each queue another.
            if (indicator.state === 'loading' && !assistantStatusWait
                    && typeof aiApi.refreshStatus === 'function') {
                assistantStatusWait = Promise.resolve(aiApi.refreshStatus())
                    .catch(function () { /* the status call records its own failure */ })
                    .then(function () { assistantStatusWait = null; render(); });
            }
            tabs.push({
                id: 'assistant',
                label: t('settings.assistant.title'),
                accessory: el('span', {
                    className: statusClass,
                    title: statusTitle,
                    'aria-label': statusTitle
                }),
                closeTitle: t('topbar.closeAssistant'),
                onClose: function () {
                    aiDrawerOpen = false;
                    try { localStorage.setItem('bowire_ai_drawer_open', '0'); } catch { /* ignore */ }
                    render();
                },
                renderContent: function () {
                    return window.__bowireAi
                        ? window.__bowireAi.renderPanel()
                        : el('p', {
                            className: 'bowire-drawer-empty',
                            textContent: t('drawer.aiNotLoaded')
                        });
                }
            });
        }
        // #324 — Help retired from the right-side drawer. It now lives
        // in its own rail (BowireHelpRailContribution + the dispatch
        // arms in render-sidebar.js / render-main.js) so the drawer
        // keeps its standard 360 px chrome and doesn't compete with
        // Assistant / Activity / Tests for horizontal real estate.

        // #164 v2 — Console moved out of the right-drawer tabs into a
        // bottom-attached panel (renderConsoleBottomDrawer) so it
        // behaves like an IDE terminal panel (full-width, resizable
        // height) rather than competing with Assistant / Help for
        // right-side real estate. Tests stays as a right-drawer tab.

        // #168 — Activity tab. Mounts when the operator opens it via
        // the Statusbar Activity pill. Accessory shows the available
        // (still reversible) action count; close decrements
        // activityDrawerOpen so the drawer falls back to a sibling
        // tab on next render.
        if (open.activity) {
            var availCnt = (typeof availableActionCount === 'function')
                ? availableActionCount() : 0;
            tabs.push({
                id: 'activity',
                label: t('drawer.activity'),
                accessory: availCnt > 0 ? el('span', {
                    className: 'bowire-help-topic-count',
                    // #688 - one message, two shapes.
                    title: t(availCnt === 1 ? 'help.reversibleOne'
                        : 'help.reversibleMany', { count: availCnt }),
                    textContent: String(availCnt)
                }) : null,
                closeTitle: t('topbar.closeActivity'),
                onClose: function () {
                    activityDrawerOpen = false;
                    try { localStorage.setItem('bowire_activity_drawer_open', '0'); }
                    catch { /* ignore */ }
                    render();
                },
                renderContent: function () {
                    return _renderActivityDrawerBody();
                }
            });
        }
        // #164 — Tests tab. Accessory shows pass/fail of the last
        // assertion run for the active method; '?' when assertions
        // exist but haven't been run yet. No accessory when there are
        // no assertions configured.
        if (open.shelf) {
            // #251 — the count is the whole accessory: the shelf's only
            // interesting state is how much is on it.
            var shelfCnt = (typeof shelfItems !== 'undefined') ? shelfItems.length : 0;
            tabs.push({
                id: 'shelf',
                label: t('drawer.shelf'),
                accessory: shelfCnt > 0 ? el('span', {
                    className: 'bowire-help-topic-count',
                    textContent: String(shelfCnt)
                }) : null,
                closeTitle: t('topbar.closeShelf'),
                onClose: function () {
                    shelfDrawerOpen = false;
                    try { localStorage.setItem('bowire_shelf_drawer_open', '0'); } catch { /* ignore */ }
                    render();
                },
                renderContent: function () {
                    return renderShelfPanel();
                }
            });
        }
        if (open.tests) {
            var testsAcc = _testsTabAccessory();
            tabs.push({
                id: 'tests',
                label: t('drawer.tests'),
                accessory: testsAcc,
                closeTitle: t('topbar.closeTests'),
                onClose: function () {
                    testsDrawerOpen = false;
                    try { localStorage.setItem('bowire_tests_drawer_open', '0'); } catch { /* ignore */ }
                    render();
                },
                renderContent: function () {
                    if (!selectedMethod || !selectedService) {
                        return el('div', { className: 'bowire-tests-empty bowire-main-pad' },
                            el('p', {
                                className: 'bowire-drawer-empty',
                                textContent: t('drawer.testsEmpty')
                            })
                        );
                    }
                    return typeof renderTestsTab === 'function'
                        ? renderTestsTab()
                        : el('p', { textContent: t('drawer.testsNotLoaded') });
                }
            });
        }

        // Resolve active tab. If the sticky pick isn't currently open
        // (e.g. user closed Assistant while Help was the active tab),
        // fall back to the first open tab.
        var activeId = rightDrawerActiveTab;
        if (!tabs.find(function (tab) { return tab.id === activeId; })) {
            activeId = tabs[0] ? tabs[0].id : null;
        }
        var activeTab = tabs.find(function (tab) { return tab.id === activeId; });

        // #324 — Help retired from the drawer; the drawer falls back to
        // its standard 360 px chrome for the remaining tabs (Assistant,
        // Activity, Tests). The widening hack is gone.

        // Single-tab path: delegate the whole shape to the renderDrawer
        // primitive (#115). A single open tab is visually identical to
        // a standalone drawer (title + accessory + close + content), so
        // there's no reason to hand-roll the chrome here. The multi-tab
        // path below stays inline because the header is a tab strip,
        // not a single title row — renderDrawer doesn't model that.
        if (tabs.length <= 1) {
            if (!activeTab) {
                return el('div', {
                    id: 'bowire-right-drawer',
                    className: 'bowire-drawer bowire-right-drawer',
                    role: 'complementary',
                    'aria-label': t('drawer.aria')
                });
            }
            return renderDrawer({
                id: 'bowire-right-drawer',
                className: 'bowire-right-drawer',
                title: activeTab.label,
                titleAccessory: activeTab.accessory,
                closeTitle: activeTab.closeTitle,
                closeAriaLabel: activeTab.closeTitle || ('Close ' + activeTab.label),
                ariaLabel: activeTab.label,
                onClose: activeTab.onClose,
                content: activeTab.renderContent
            });
        }

        var drawer = el('div', {
            id: 'bowire-right-drawer',
            className: 'bowire-drawer bowire-right-drawer bowire-right-drawer-tabbed',
            role: 'complementary',
            'aria-label': activeTab ? activeTab.label : t('drawer.aria')
        });

        // Tab strip header — VS Code / JetBrains style. Each tab
        // is a button with its accessory next to the label, and a
        // single drawer-level X on the right closes JUST the active
        // tab so the others stay accessible.
        var tabStrip = el('div', {
            className: 'bowire-right-drawer-tabs',
            role: 'tablist'
        });
        tabs.forEach(function (tab) {
            var isActive = tab.id === activeId;
            // Stable id per tab — morphdom keyed-matches the button
            // to its previous node, otherwise the OLD click listener
            // stays attached to the now-wrong tab when the tab list
            // gets re-rendered with a different active tab (the
            // listener was a closure over the previous render's `tab`).
            var tabBtn = el('button', {
                id: 'bowire-right-drawer-tab-' + tab.id,
                type: 'button',
                className: 'bowire-right-drawer-tab'
                    + (isActive ? ' is-active' : ''),
                role: 'tab',
                'aria-selected': isActive ? 'true' : 'false',
                onClick: function () {
                    rightDrawerActiveTab = tab.id;
                    try { localStorage.setItem('bowire_right_drawer_active_tab', tab.id); }
                    catch { /* ignore */ }
                    render();
                }
            });
            tabBtn.appendChild(el('span', {
                className: 'bowire-right-drawer-tab-label',
                textContent: tab.label
            }));
            if (tab.accessory) tabBtn.appendChild(tab.accessory);
            tabStrip.appendChild(tabBtn);
        });
        // Single drawer-level close on the right — Per-tab Xs caused
        // operators to misclick and dismiss the panel they meant to
        // switch to. VS Code uses the same single-close convention on
        // its right-side tool strip.
        tabStrip.appendChild(el('span', { style: 'flex:1' }));
        if (activeTab) {
            tabStrip.appendChild(el('button', {
                id: 'bowire-right-drawer-close',
                type: 'button',
                className: 'bowire-drawer-close bowire-right-drawer-close',
                title: activeTab.closeTitle || 'Close',
                'aria-label': activeTab.closeTitle || ('Close ' + activeTab.label),
                innerHTML: svgIcon('close'),
                onClick: function () {
                    if (typeof activeTab.onClose === 'function') activeTab.onClose();
                }
            }));
        }
        drawer.appendChild(tabStrip);

        var contentWrap = el('div', { className: 'bowire-drawer-content' });
        if (activeTab) {
            try {
                var content = activeTab.renderContent();
                if (content) contentWrap.appendChild(content);
            } catch (e) {
                console.warn('[right-drawer] content render failed', e);
                contentWrap.appendChild(el('p', {
                    className: 'bowire-drawer-empty',
                    textContent: t('drawer.renderFailed2')
                }));
            }
        }
        drawer.appendChild(contentWrap);
        return drawer;
    }

    // ---- Connection pill (#93) ----
    // Topbar at-a-glance for "where am I connected and is everything
    // healthy?". Aggregates the per-URL connectionStatuses + service
    // counts + discoveryErrors into a single dot + summary text;
    // expands on hover/click into a per-URL list with statuses, service
    // counts, and any error message + retry affordance.
    //
    // Hidden in embedded mode (the host owns the URL, no value in
    // adding chrome around a knob the user can't turn). Otherwise
    // renders as a quiet pill until something needs attention — same
    // visual contract as the env-selector to its right.
    function renderConnectionPill() {
        if (uiMode === 'embedded') {
            // Embedded normally gets no pill — there is no source selector
            // behind it, and chrome around a knob you cannot turn is noise.
            // A degraded in-process probe is the exception, because it has
            // nowhere else to live: the host files its attempts under the
            // literal key '(embedded)', which is never a member of
            // serverUrls, so every other degraded marker in the workbench
            // (Sources rail, Sources detail badge, per-URL status rows) is
            // keyed to something this mode does not have. Without this the
            // fault would show on the Discover landing card and vanish the
            // moment the operator clicked a method — visible for one click,
            // which is the invisibility #544 exists to remove.
            var embeddedDegraded = (typeof urlDiscoveryDegraded === 'function')
                && urlDiscoveryDegraded('(embedded)');  // i18n-exempt: an internal source label, not shown as prose
            if (!embeddedDegraded) return null;

            // Deliberately not a button. The disclosure this would open lives
            // on the Discover landing card, which is exactly the surface that
            // is not on screen once a method is selected — a click that
            // expands something invisible is worse than no click. So the chip
            // carries the diagnosis itself, in its tooltip.
            var partials = [];
            var embAttempts = (typeof discoveryAttempts !== 'undefined')
                ? discoveryAttempts['(embedded)'] : null;
            if (Array.isArray(embAttempts)) {
                for (var pi = 0; pi < embAttempts.length; pi++) {
                    var at = embAttempts[pi];
                    if (at && at.outcome === 'partial' && at.message) {
                        partials.push((at.plugin || at.pluginId || '?') + ': ' + at.message);  // i18n-exempt: the plugin id and the message it reported
                    }
                }
            }

            return el('span', {
                className: 'bowire-conn-pill is-degraded',
                title: partials.length
                    ? t('main.src.partialList', { list: partials.join('\n') })
                    : t('main.src.partial')
            }, [
                el('span', { className: 'bowire-conn-dot is-degraded' }),
                el('span', { textContent: t('status.discoveryIncomplete') })
            ]);
        }

        // ---- Aggregate state ----
        // Order matters: error wins over connecting wins over connected.
        // 'firstRun' is a soft state for "no URLs at all yet" — encourages
        // the user to click and open the source-selector.
        var urls = (typeof serverUrls !== 'undefined' && Array.isArray(serverUrls)) ? serverUrls : [];
        var urlsPresent = urls.filter(function (u) { return !!u; });
        var aggregate;
        var summary;
        if (urlsPresent.length === 0) {
            aggregate = 'first-run';
            summary = t('main.src.pickUrlShort');
        } else {
            var counts = { connected: 0, connecting: 0, error: 0, disconnected: 0 };
            // A URL whose HTTP call succeeded but whose probe came back
            // incomplete (#544). Derived, not a connectionStatuses value:
            // the connection itself is fine, and widening that bag would
            // touch every one of its ~20 readers for a state none of them
            // mean. Guarded per symbol — api.js is a different fragment.
            var degradedCount = 0;
            for (var ci = 0; ci < urlsPresent.length; ci++) {
                var st = (connectionStatuses && connectionStatuses[urlsPresent[ci]]) || 'disconnected';
                counts[st] = (counts[st] || 0) + 1;
                if (typeof urlDiscoveryDegraded === 'function'
                    && urlDiscoveryDegraded(urlsPresent[ci])) degradedCount++;
            }
            // "degraded", never "partial": `partial` is already this
            // pill's word for "some of my URLs connected, some did not"
            // (see the aggregate below, and .bowire-conn-pill-partial),
            // and reusing it at a different granularity makes the pill
            // ambiguous.
            var degradedSuffix = degradedCount > 0 ? ' · ' + degradedCount + ' degraded' : '';
            if (counts.error > 0) {
                aggregate = 'error';
                summary = counts.error + ' / ' + urlsPresent.length + ' failed';
            } else if (counts.connecting > 0) {
                aggregate = 'connecting';
                summary = t('status.connectingCount',
                    { count: counts.connecting, total: urlsPresent.length });
            } else if (counts.connected === urlsPresent.length) {
                aggregate = 'connected';
                summary = (urlsPresent.length === 1
                    ? truncateMiddle(urlsPresent[0], 28)
                    : t('main.src.allConnected', { count: urlsPresent.length })) + degradedSuffix;
            } else {
                aggregate = 'partial';
                summary = counts.connected + ' / ' + urlsPresent.length + ' connected' + degradedSuffix;
            }
        }

        // ---- Pill button (the hover anchor + click trigger) ----
        // #92 — click opens the full URL/Schema management view in
        // the main pane (sidebarView='sources'). Hover still shows
        // the per-URL detail popover via CSS.
        var pill = el('div', {
            className: 'bowire-conn-pill bowire-conn-pill-' + aggregate + ' bowire-conn-pill-clickable',
            title: t('status.manageUrls'),
            onClick: function () {
                // #152 — pill now routes to the Sources rail mode;
                // legacy sidebarView='sources' shim retired.
                railMode = 'sources';
                try { localStorage.setItem('bowire_rail_mode', 'sources'); } catch { /* ignore */ }
                render();
            }
        });
        // Title carries the at-a-glance summary so the operator can
        // get the state via hover even when the visible chrome is
        // just the lamp. Long URLs in the inline text didn't help
        // anyway — they were truncated and didn't fit the name.
        pill.setAttribute('title', summary);
        // Plug glyph rather than a bare 4-px coloured dot — readable
        // at a glance, sits on the same 14-px icon baseline as the
        // env-selector globe + the status-bar entries beside it.
        var dot = el('span', { className: 'bowire-conn-pill-dot', innerHTML: svgIcon('plug') });
        pill.appendChild(dot);

        // ---- Hover popover ----
        // CSS :hover handles the show/hide so we don't need a state var
        // for popover-open. Positioned absolutely below the pill.
        var popover = el('div', { className: 'bowire-conn-popover', role: 'tooltip' });

        if (aggregate === 'first-run') {
            popover.appendChild(el('div', { className: 'bowire-conn-popover-empty',
                textContent: t('status.noUrls') }));
        } else {
            var header = el('div', { className: 'bowire-conn-popover-header' },
                el('span', { textContent: t('status.connections') }),
                // #688 - one message, two shapes.
                el('span', {
                    className: 'bowire-conn-popover-count',
                    textContent: t(urlsPresent.length === 1 ? 'conn.urlOne'
                        : 'conn.urlMany', { count: urlsPresent.length })
                })
            );
            popover.appendChild(header);

            var list = el('div', { className: 'bowire-conn-popover-list' });
            for (var li = 0; li < urlsPresent.length; li++) {
                (function (url) {
                    var status = (connectionStatuses && connectionStatuses[url]) || 'disconnected';
                    var err = (discoveryErrors && discoveryErrors[url]) || null;

                    // Per-URL service count. We walk the discovered
                    // services list and tally — both how many services
                    // came from this URL and the total method count, so
                    // the user sees the *real* surface they get from it.
                    var svcCount = 0;
                    var methodCount = 0;
                    if (typeof services !== 'undefined' && Array.isArray(services)) {
                        for (var si = 0; si < services.length; si++) {
                            // Only count services that actually carry
                            // methods — OpenAPI discovery sometimes emits
                            // a host-only "service" with no operations
                            // which would inflate the per-URL tally past
                            // what the tree shows.
                            if (services[si].originUrl === url
                                && Array.isArray(services[si].methods)
                                && services[si].methods.length > 0) {
                                svcCount++;
                                methodCount += services[si].methods.length;
                            }
                        }
                    }

                    var row = el('div', { className: 'bowire-conn-popover-row bowire-conn-row-' + status });

                    // Show the alias instead of the URL when one is
                    // assigned — keeps the popover scannable when the
                    // user has six staging clones with near-identical
                    // hostnames. Full URL still in the tooltip.
                    var aliased = (typeof serverUrlAliases !== 'undefined' && serverUrlAliases[url])
                        ? serverUrlAliases[url]
                        : '';
                    var topRow = el('div', { className: 'bowire-conn-popover-row-top' },
                        el('span', { className: 'bowire-conn-popover-row-dot' }),
                        el('span', {
                            className: 'bowire-conn-popover-row-url',
                            textContent: aliased || truncateMiddle(url, 36),
                            title: url
                        }),
                        el('span', {
                            className: 'bowire-conn-popover-row-status',
                            textContent: status === 'connected'
                                       ? ((typeof urlDiscoveryDegraded === 'function'
                                           && urlDiscoveryDegraded(url)) ? 'degraded' : 'OK')
                                       : status === 'connecting' ? '…'
                                       : status === 'error' ? 'failed'
                                       : 'idle'
                        })
                    );
                    row.appendChild(topRow);
                    if (aliased) {
                        row.appendChild(el('div', {
                            className: 'bowire-conn-popover-row-url-secondary',
                            textContent: truncateMiddle(url, 48),
                            title: url
                        }));
                    }

                    if (status === 'connected' && svcCount > 0) {
                        row.appendChild(el('div', { className: 'bowire-conn-popover-row-meta',
                            textContent: svcCount + ' service' + (svcCount === 1 ? '' : 's') + ' · ' + methodCount + ' method' + (methodCount === 1 ? '' : 's') }));
                    }
                    if (err) {
                        row.appendChild(el('div', { className: 'bowire-conn-popover-row-err',
                            textContent: err }));
                    }
                    // #534 — a capped preview of the per-plugin attempts.
                    // No disclosure control here on purpose: this popover
                    // is shown purely via CSS :hover (see the comment on
                    // the pill), so a click-toggle inside it is
                    // unreliable. The pill's own onClick already routes to
                    // the Sources rail, which shows the full table.
                    // Filtered to the outcomes that say something is wrong.
                    // Before #544 attempts only ever existed on a FAILED
                    // probe, so `length > 0` was an adequate guard; now
                    // that a successful probe carries them too, an unfiltered
                    // list would print "REST — 3 services" under every
                    // healthy URL and turn a quiet hover card into noise.
                    var noteworthy = [];
                    if (typeof discoveryAttempts !== 'undefined'
                        && Array.isArray(discoveryAttempts[url])) {
                        noteworthy = discoveryAttempts[url].filter(function (x) {
                            var o = (x && x.outcome) || '';
                            return o === 'error' || o === 'timeout' || o === 'partial';
                        });
                    }
                    if (noteworthy.length > 0) {
                        var attempts = noteworthy.slice().sort(function (a, b) {
                            // Same order as landing.js's _diagOutcomeRank —
                            // the popover and the disclosure must not
                            // disagree about which row matters most.
                            var rank = function (x) {
                                var o = (x && x.outcome) || '';
                                return o === 'error' ? 0 : o === 'timeout' ? 1
                                     : o === 'partial' ? 2 : o === 'empty' ? 3 : 4;
                            };
                            return rank(a) - rank(b);
                        });
                        var shown = Math.min(2, attempts.length);
                        for (var ai = 0; ai < shown; ai++) {
                            var at = attempts[ai];
                            row.appendChild(el('div', {
                                className: 'bowire-conn-popover-row-attempt',
                                textContent: ((at && at.plugin) || 'plugin') + ' — '
                                    + truncateMiddle(String((at && at.message) || at.outcome || ''), 52)
                            }));
                        }
                        if (attempts.length > shown) {
                            row.appendChild(el('div', {
                                className: 'bowire-conn-popover-row-attempt',
                                textContent: t('conn.moreAttempts',
                                    { count: attempts.length - shown })
                            }));
                        }
                    }
                    list.appendChild(row);
                })(urlsPresent[li]);
            }
            popover.appendChild(list);
        }
        pill.appendChild(popover);
        return pill;
    }

    // truncateMiddle — collapse long URLs like
    //   "https://petstore3.swagger.io/api/v3/openapi.json"
    // into
    //   "https://petstor…3/openapi.json"
    // so the pill + popover rows have a predictable width without
    // dropping the discriminating tail (which is what tells two URLs
    // on the same host apart).
    function truncateMiddle(s, max) {
        if (!s || s.length <= max) return s || '';
        var keepStart = Math.ceil((max - 1) * 0.5);
        var keepEnd = Math.floor((max - 1) * 0.5);
        return s.slice(0, keepStart) + '…' + s.slice(-keepEnd);
    }

    // Schema Watch toggle button — extracted in #138 so both
    // topbar (legacy) and statusbar mount it from the same
    // helper.
    // ---- Active-subscriptions statusbar pill ----
    // Renders a small "● 3 subs" chip when there is at least one
    // active subscription in the registry. Click → opens the
    // subscriptions dropdown. The pill listens to subscription
    // changes so the count flips live without touching the rest of
    // the statusbar (the registry's notify fires once per state
    // transition + once per second from the idle ticker).
    var _subscriptionsPillListenerInstalled = false;
    function renderSubscriptionsPill() {
        var pill = el('span', {
            id: 'bowire-subscriptions-pill-host',
            className: 'bowire-subscriptions-pill-host'
        });
        rebuildSubscriptionsPillInto(pill);
        if (!_subscriptionsPillListenerInstalled) {
            _subscriptionsPillListenerInstalled = true;
            onSubscriptionsChanged(function () {
                var host = document.getElementById('bowire-subscriptions-pill-host');
                if (host) rebuildSubscriptionsPillInto(host);
                // Drop the dropdown when no subs remain — otherwise
                // the operator stares at an empty popover for the
                // next stream they open.
                var subs = getActiveSubscriptions();
                if (subs.length === 0) {
                    var dd = document.getElementById('bowire-subscriptions-dropdown');
                    if (dd) dd.remove();
                } else {
                    var dd2 = document.getElementById('bowire-subscriptions-dropdown');
                    if (dd2) rebuildSubscriptionsDropdownInto(dd2);
                }
            });
        }
        return pill;
    }
    function rebuildSubscriptionsPillInto(host) {
        host.innerHTML = '';
        var subs = getActiveSubscriptions();
        if (subs.length === 0) return;
        // Aggregate: any error → red dot; any receiving → green dot;
        // otherwise idle / subscribed → amber/grey.
        var anyError = false;
        var anyReceiving = false;
        var anyIdle = false;
        for (var i = 0; i < subs.length; i++) {
            var st = subscriptionState(subs[i]);
            if (st === 'error') anyError = true;
            else if (st === 'receiving' || st === 'subscribed') anyReceiving = true;
            else if (st === 'idle') anyIdle = true;
        }
        var aggState = anyError ? 'error' : (anyReceiving ? 'receiving' : (anyIdle ? 'idle' : 'closed'));
        var pill = el('button', {
            type: 'button',
            className: 'bowire-subscriptions-pill bowire-subscriptions-pill-' + aggState,
            id: 'bowire-subscriptions-pill',
            // #688 - one message, two shapes.
            title: t(subs.length === 1 ? 'subs.pillOne' : 'subs.pillMany',
                { count: subs.length }),
            onClick: function (e) {
                e.stopPropagation();
                toggleSubscriptionsDropdown();
            }
        });
        pill.appendChild(el('span', {
            className: 'bowire-subscriptions-pill-dot bowire-subscriptions-pill-dot-' + aggState
        }));
        pill.appendChild(el('span', {
            className: 'bowire-subscriptions-pill-count',
            textContent: subs.length + ' subscription' + (subs.length === 1 ? '' : 's')
        }));
        host.appendChild(pill);
    }
    function toggleSubscriptionsDropdown() {
        var existing = document.getElementById('bowire-subscriptions-dropdown');
        if (existing) { existing.remove(); return; }
        var anchor = document.getElementById('bowire-subscriptions-pill');
        if (!anchor) return;
        var dd = el('div', {
            id: 'bowire-subscriptions-dropdown',
            className: 'bowire-subscriptions-dropdown'
        });
        rebuildSubscriptionsDropdownInto(dd);
        document.body.appendChild(dd);
        // Position the dropdown above the pill (statusbar lives at
        // the bottom). Anchored to the pill's bounding rect so the
        // popover follows when the statusbar reflows.
        var rect = anchor.getBoundingClientRect();
        dd.style.left = rect.left + 'px';
        dd.style.bottom = (window.innerHeight - rect.top + 6) + 'px';
        // Dismiss on outside click.
        var outside = function (e) {
            if (dd.contains(e.target) || anchor.contains(e.target)) return;
            dd.remove();
            document.removeEventListener('mousedown', outside, true);
        };
        setTimeout(function () {
            document.addEventListener('mousedown', outside, true);
        }, 0);
    }
    function rebuildSubscriptionsDropdownInto(dd) {
        dd.innerHTML = '';
        var subs = getActiveSubscriptions();
        // Sort by start time ascending so older subs surface first —
        // matches the operator's mental model of "this one's been
        // running the longest".
        subs.sort(function (a, b) { return a.startedAt - b.startedAt; });

        var header = el('div', { className: 'bowire-subscriptions-dropdown-header' },
            el('span', { textContent: t('status.subscriptions') }),
            el('span', {
                className: 'bowire-subscriptions-dropdown-count',
                textContent: '(' + subs.length + ')'
            })
        );
        dd.appendChild(header);

        if (subs.length === 0) {
            dd.appendChild(el('div', {
                className: 'bowire-subscriptions-dropdown-empty',
                textContent: t('status.noSubscriptions')
            }));
            return;
        }

        var list = el('div', { className: 'bowire-subscriptions-dropdown-list' });
        for (var i = 0; i < subs.length; i++) {
            (function (sub) {
                var st = subscriptionState(sub);
                var ageSec = Math.max(0, Math.round((Date.now() - sub.startedAt) / 1000));
                var ageText;
                if (st === 'idle') ageText = 'IDLE';
                else if (ageSec < 60) ageText = ageSec + 's';
                else if (ageSec < 3600) ageText = Math.floor(ageSec / 60) + 'm';
                else ageText = Math.floor(ageSec / 3600) + 'h';

                var row = el('div', {
                    className: 'bowire-subscriptions-row bowire-subscriptions-row-' + st,
                    title: sub.service + '.' + sub.method
                        + (sub.channelError
    ? ('\n' + t('main.errorPrefix', { error: sub.channelError })) : ''),
                    onClick: function () {
                        // Switch to the row's method via openTab so
                        // the operator can inspect its frames in the
                        // main pane.
                        if (typeof openTabByServiceMethod === 'function') {
                            openTabByServiceMethod(sub.service, sub.method);
                        } else {
                            switchToServiceMethod(sub.service, sub.method);
                        }
                        var d = document.getElementById('bowire-subscriptions-dropdown');
                        if (d) d.remove();
                    },
                    oncontextmenu: function (e) {
                        e.preventDefault();
                        openSubscriptionRowContextMenu(e, sub);
                    }
                });
                row.appendChild(el('span', {
                    className: 'bowire-subscriptions-row-dot bowire-subscriptions-row-dot-' + st
                }));
                var label = el('span', { className: 'bowire-subscriptions-row-label' });
                label.appendChild(el('span', {
                    className: 'bowire-subscriptions-row-service',
                    textContent: truncateMiddle(sub.service, 30)
                }));
                label.appendChild(el('span', {
                    className: 'bowire-subscriptions-row-sep',
                    textContent: ' · '
                }));
                label.appendChild(el('span', {
                    className: 'bowire-subscriptions-row-method',
                    textContent: sub.method
                }));
                row.appendChild(label);
                row.appendChild(el('span', {
                    className: 'bowire-subscriptions-row-meta',
                    textContent: sub.receivedCount + ' msg' + (sub.receivedCount === 1 ? '' : 's')
                        + ' · ' + ageText
                }));
                var stopBtn = el('button', {
                    type: 'button',
                    className: 'bowire-subscriptions-row-stop',
                    title: t('status.stopSubscriptionTitle'),
                    onClick: function (e) {
                        e.stopPropagation();
                        stopSubscriptionFor(sub.service, sub.method);
                    }
                }, el('span', { innerHTML: svgIcon('stop'), style: 'width:11px;height:11px;display:flex' }));
                row.appendChild(stopBtn);
                list.appendChild(row);
            })(subs[i]);
        }
        dd.appendChild(list);

        var footer = el('div', { className: 'bowire-subscriptions-dropdown-footer' });
        footer.appendChild(el('button', {
            type: 'button',
            className: 'bowire-subscriptions-dropdown-stop-all',
            textContent: t('settings.tools.stopAll'),
            onClick: function () {
                var all = getActiveSubscriptions();
                for (var i = 0; i < all.length; i++) {
                    stopSubscriptionFor(all[i].service, all[i].method);
                }
            }
        }));
        dd.appendChild(footer);
    }
    function openSubscriptionRowContextMenu(e, sub) {
        // Strip any existing context menu first.
        var prev = document.querySelector('.bowire-subscriptions-row-context-menu');
        if (prev) prev.remove();
        var menu = el('div', { className: 'bowire-subscriptions-row-context-menu' });
        menu.appendChild(el('button', {
            type: 'button',
            className: 'bowire-subscriptions-row-context-item',
            textContent: t('status.stopSubscription'),
            onClick: function () {
                stopSubscriptionFor(sub.service, sub.method);
                menu.remove();
            }
        }));
        menu.appendChild(el('button', {
            type: 'button',
            className: 'bowire-subscriptions-row-context-item',
            textContent: t('status.switchToMethod'),
            onClick: function () {
                if (typeof openTabByServiceMethod === 'function') {
                    openTabByServiceMethod(sub.service, sub.method);
                } else {
                    switchToServiceMethod(sub.service, sub.method);
                }
                var d = document.getElementById('bowire-subscriptions-dropdown');
                if (d) d.remove();
                menu.remove();
            }
        }));
        menu.appendChild(el('button', {
            type: 'button',
            className: 'bowire-subscriptions-row-context-item',
            textContent: t('status.copyMethodPath'),
            onClick: function () {
                try {
                    navigator.clipboard.writeText(sub.service + '/' + sub.method);
                    if (typeof toast === 'function') toast(t('status.copied', {
                    what: sub.service + '/' + sub.method
                }), 'success');
                } catch { /* clipboard unavailable */ }
                menu.remove();
            }
        }));
        document.body.appendChild(menu);
        menu.style.left = e.clientX + 'px';
        menu.style.top = e.clientY + 'px';
        var dismiss = function () { menu.remove(); document.removeEventListener('mousedown', dismiss, true); };
        setTimeout(function () { document.addEventListener('mousedown', dismiss, true); }, 0);
    }
    // Fallback switcher used when openTabByServiceMethod isn't in
    // scope. Walks the discovered services + invokes openTab — works
    // for both Discover-rail and freeform contexts.
    function switchToServiceMethod(svcName, methodName) {
        if (typeof services === 'undefined' || !Array.isArray(services)) return;
        for (var i = 0; i < services.length; i++) {
            if (services[i].name !== svcName) continue;
            var methods = services[i].methods || [];
            for (var j = 0; j < methods.length; j++) {
                if (methods[j].name === methodName) {
                    if (typeof openTab === 'function') openTab(services[i], methods[j]);
                    return;
                }
            }
        }
    }

    function renderWatchButton() {
        // #48 — the interval comes from Settings → General. It used to
        // be hardcoded here at 15s while the settings control wrote a
        // localStorage key nothing read, so the documented knob did
        // nothing. Read it at click time, not render time, so changing
        // the setting and restarting the watch takes effect without a
        // reload.
        var seconds = schemaWatchSeconds();
        return el('button', {
            id: 'bowire-schema-watch-btn',
            className: 'bowire-theme-toggle-btn' + (isSchemaWatchActive() ? ' is-watching' : ''),
            title: isSchemaWatchActive()
                ? t('topbar.schemaWatchOn', { seconds: seconds })
                : t('topbar.schemaWatchOff', { seconds: seconds }),
            'aria-label': isSchemaWatchActive() ? t('topbar.stopSchemaWatch') : t('topbar.startSchemaWatch'),
            onClick: function () {
                if (isSchemaWatchActive()) { stopSchemaWatch(); }
                else { startSchemaWatch(); }
                render();
            }
        }, el('span', {
            innerHTML: svgIcon('replay'),
            style: 'width:16px;height:16px;display:flex'
        }));
    }

    // ---- Statusbar (#138) ----
    // Thin strip pinned to the bottom of the workbench. IDE-style
    // ambient telemetry — connection state, active env, watch button,
    // and (when their issues ship) hint counts, save indicators,
    // workspace name. Hosts items moved out of the topbar so the
    // topbar reads as navigation + identity, not "everything".
    // Module-level so initResizer (helpers.js) can call it after it
    // (re)binds window.__bowirePaneView on each render — keeps the
    // segmented switcher's active highlight in sync with the live maxed
    // state whether it changed via the switcher, a chevron, or a drag.
    function syncPaneViewSwitcher() {
        var mode = (window.__bowirePaneView && typeof window.__bowirePaneView.getMode === 'function')
            ? window.__bowirePaneView.getMode() : 'split';
        var btns = document.querySelectorAll('.bowire-pane-view-switcher .bowire-pane-view-btn');
        for (var i = 0; i < btns.length; i++) {
            if (btns[i].getAttribute('data-view') === mode) btns[i].classList.add('is-active');
            else btns[i].classList.remove('is-active');
        }
    }

    function renderStatusBar() {
        if (uiMode === 'embedded') return el('div', { id: 'bowire-statusbar', style: 'display:none' });
        var bar = el('div', { id: 'bowire-statusbar', className: 'bowire-statusbar' });

        // Left cluster — #127 save-state pill. Idle = no chrome (the
        // operator doesn't need to be told 'nothing happened just
        // now'). Saved = brief green-tinted check + 'Saved
        // <target>' for ~2 s. Failed = amber-tinted warning + the
        // failed-target label, sticks for ~4 s.
        // #127 — save-pill is clickable in standalone mode: opens the
        // workspace's user-folder in the host OS's file manager so the
        // operator can poke around with their usual tooling. The click
        // is gated on canOpenWorkspaceFolder (probed at boot from
        // /api/workspace/can-open-folder), which is false in embedded
        // hosts. Hover-affordance only materialises when the click
        // would actually do something.
        function _onSavePillClick() {
            if (!canOpenWorkspaceFolder) return;
            var ws = typeof activeWorkspace === 'function' ? activeWorkspace() : null;
            var qs = (ws && ws.id) ? ('?workspaceId=' + encodeURIComponent(ws.id)) : '';
            fetch(config.prefix + '/api/workspace/open-folder' + qs, { method: 'POST' })
                .then(function (r) {
                    if (!r.ok && typeof toast === 'function') {
                        toast(t('status.folderFailed'), 'error');
                    }
                })
                .catch(function () {
                    if (typeof toast === 'function') {
                        toast(t('status.folderNetwork'), 'error');
                    }
                });
        }
        var _savePillClickable = canOpenWorkspaceFolder;
        var _savePillTitleSuffix = _savePillClickable
            ? '\n' + t('main.ws.openFolder')
            : '';

        var left = el('div', { className: 'bowire-statusbar-left' });
        if (saveState && saveState.kind === 'saved') {
            var ws = typeof activeWorkspace === 'function' ? activeWorkspace() : null;
            left.appendChild(el('span', {
                className: 'bowire-save-pill bowire-save-pill-saved'
                    + (_savePillClickable ? ' bowire-save-pill-clickable' : ''),
                title: (ws ? t('main.ws.savedTo', { name: ws.name })
    : t('main.ws.savedToLocal')) + _savePillTitleSuffix,
                onClick: _savePillClickable ? _onSavePillClick : null,
            },
                el('span', { className: 'bowire-save-pill-dot' }),
                el('span', { textContent: ws ? t('main.ws.savedTo', { name: ws.name })
    : t('main.ws.savedTarget', { target: saveState.target }) })
            ));
        } else if (saveState && saveState.kind === 'failed') {
            left.appendChild(el('span', {
                className: 'bowire-save-pill bowire-save-pill-failed'
                    + (_savePillClickable ? ' bowire-save-pill-clickable' : ''),
                title: t('status.saveFailedTitle') + _savePillTitleSuffix,
                onClick: _savePillClickable ? _onSavePillClick : null,
            },
                el('span', { className: 'bowire-save-pill-dot' }),
                el('span', { textContent: t('status.saveFailed', { target: saveState.target }) })
            ));
        }
        // Active-subscriptions pill — leftmost on the statusbar so
        // running streams stay in peripheral view even when the
        // operator's focus is on the response pane. Mounts a single
        // <span id> we can surgically refresh via the registry
        // listener (no full statusbar re-render per second).
        left.appendChild(renderSubscriptionsPill());
        bar.appendChild(left);

        var centre = el('div', { className: 'bowire-statusbar-centre' });
        bar.appendChild(centre);

        // Right cluster — system status (connection state + watch
        // toggle). Connection anchors to the rightmost edge per
        // maintainer call; env selector moved back to the topbar
        // so the editor-context switch lives next to navigation.
        // Pills are bucketed into .bowire-statusbar-group containers
        // so the divider-between-groups CSS rule paints subtle
        // separators between logical clusters, matching the topbar's
        // grouping pattern. Operator feedback: 'the status bar
        // should also have visual/spatial separators like in the
        // top bar.'
        var right = el('div', { className: 'bowire-statusbar-right' });
        // Console toggle — promoted to the statusbar so the activity
        // log is reachable from any rail (Discover / Home / Recordings
        // / …) instead of only from the response-pane / benchmark
        // toolbars where renderConsoleToggleButton mounts it. Click
        // toggles consoleOpen + (re-)renders the floating panel
        // directly; the panel writes into document.body, not the
        // render tree, so no full render() is needed.
        var consoleBtn = el('button', {
            id: 'bowire-statusbar-console-btn',
            className: 'bowire-theme-toggle-btn' + (consoleOpen ? ' active' : ''),
            title: consoleOpen
                ? t('topbar.hideConsole')
                : t('topbar.showConsole', { count: consoleLog.length }),
            'aria-label': t('status.toggleConsole'),
            onClick: function () {
                // #164 v2 — Console toggles a bottom-attached drawer
                // (renderConsoleBottomDrawer); render() picks it up
                // and mounts/unmounts via bowire-app-middle.
                consoleOpen = !consoleOpen;
                render();
            }
        },
            el('span', {
                innerHTML: svgIcon('clock'),
                style: 'width:14px;height:14px;display:flex'
            }),
            consoleLog.length > 0
                ? el('span', { className: 'bowire-statusbar-console-count', textContent: String(consoleLog.length) })
                : null
        );
        // #168 — Activity pill. Always visible (matches the Console
        // + Tests pills next to it) so operators can find the action
        // log without first creating an entry — toast deletes / creates
        // are now the primary surfacing affordance and the per-rail
        // trail strip is gone, leaving this pill + Ctrl+Shift+A as the
        // only persistent entry points. Count badge shows the number
        // of still-reversible actions; tooltip flips with the drawer
        // state so the operator can tell whether a click opens or
        // closes it.
        // #251 — Shelf toggle. Sits with the other drawer buttons because
        // it is one: a surface you open alongside your work, not a layout
        // control. The count rides on the title rather than a badge — the
        // drawer tab already carries the badge, and two of them would be
        // the same number twice.
        var shelfCount = (typeof shelfItems !== 'undefined') ? shelfItems.length : 0;
        var shelfBtn = el('button', {
            id: 'bowire-statusbar-shelf-btn',
            className: 'bowire-theme-toggle-btn' + (shelfDrawerOpen ? ' active' : ''),
            title: shelfDrawerOpen
                ? t('topbar.hideShelf')
                : (shelfCount > 0
                    ? t('topbar.showShelfCount', { count: String(shelfCount) })
                    : t('topbar.showShelf')),
            'aria-label': t('status.toggleShelf'),
            onClick: function () {
                shelfDrawerOpen = !shelfDrawerOpen;
                try { localStorage.setItem('bowire_shelf_drawer_open', shelfDrawerOpen ? '1' : '0'); }
                catch { /* ignore */ }
                if (shelfDrawerOpen) {
                    rightDrawerActiveTab = 'shelf';
                    try { localStorage.setItem('bowire_right_drawer_active_tab', 'shelf'); }
                    catch { /* ignore */ }
                }
                render();
            }
        }, el('span', {
            innerHTML: svgIcon('shelf'),
            style: 'width:14px;height:14px;display:flex'
        }));

        var availCount = (typeof availableActionCount === 'function')
            ? availableActionCount() : 0;
        var activityBtn = el('button', {
            id: 'bowire-statusbar-activity-btn',
            className: 'bowire-theme-toggle-btn' + (activityDrawerOpen ? ' active' : ''),
            title: activityDrawerOpen
                ? t('topbar.hideActivity')
                : (availCount > 0
                    // #688 - one message, two shapes.
                        ? t(availCount === 1 ? 'topbar.activityOne' : 'topbar.activityMany',
    { count: availCount })
                    : t('topbar.showActivity')),
            'aria-label': t('status.toggleActivity'),
            onClick: function () {
                activityDrawerOpen = !activityDrawerOpen;
                try { localStorage.setItem('bowire_activity_drawer_open',
                    activityDrawerOpen ? '1' : '0'); }
                catch { /* ignore */ }
                if (activityDrawerOpen) {
                    rightDrawerActiveTab = 'activity';
                    try { localStorage.setItem('bowire_right_drawer_active_tab', 'activity'); }
                    catch { /* ignore */ }
                }
                render();
            }
        },
            el('span', { innerHTML: svgIcon('history'),
                style: 'width:14px;height:14px;display:flex' }),
            availCount > 0
                ? el('span', { className: 'bowire-statusbar-console-count',
                    textContent: String(availCount) })
                : null
        );
        // #164 — Tests drawer toggle. Peer of the Console button —
        // shows / hides the Tests tab in the unified right drawer.
        // Accessory dot inherits pass/fail color from the active
        // method's last run when present.
        var testsBtn = el('button', {
            id: 'bowire-statusbar-tests-btn',
            className: 'bowire-theme-toggle-btn' + (testsDrawerOpen ? ' active' : ''),
            title: testsDrawerOpen
                ? t('topbar.hideTests')
                : t('topbar.showTests'),
            'aria-label': t('status.toggleTests'),
            onClick: function () {
                testsDrawerOpen = !testsDrawerOpen;
                try { localStorage.setItem('bowire_tests_drawer_open', testsDrawerOpen ? '1' : '0'); }
                catch { /* ignore */ }
                if (testsDrawerOpen) {
                    rightDrawerActiveTab = 'tests';
                    try { localStorage.setItem('bowire_right_drawer_active_tab', 'tests'); }
                    catch { /* ignore */ }
                }
                render();
            }
        },
            el('span', {
                innerHTML: svgIcon('beaker'),
                style: 'width:14px;height:14px;display:flex'
            })
        );
        // #135 split-toggle. Cycles horizontal ↔ vertical. Icon
        // shows the CURRENT layout (state-pattern, matches how
        // browser-engine toggles work) — click flips. Reflowing the
        // content + persisting happens in the onClick.
        // #250 — three states, not two: the click cycles
        // vertical → horizontal → auto, and a right-click picks one
        // directly for the operator who knows which they want. The mode
        // belongs to the ACTIVE TAB, so the icon follows tab switches.
        var activeSplit = (typeof currentSplitMode === 'function')
            ? currentSplitMode() : splitMode;
        var splitBtn = el('button', {
            id: 'bowire-split-toggle-btn',
            className: 'bowire-theme-toggle-btn',
            title: activeSplit === 'auto'
                ? t('topbar.splitAuto')
                : activeSplit === 'vertical'
                    ? t('topbar.splitVertical')
                    : t('topbar.splitHorizontal'),
            'aria-label': t('status.toggleSplit'),
            onClick: function () {
                // Re-read at click time. The button carries a stable id, so
                // morphdom preserves the node and with it THIS listener —
                // a captured activeSplit would freeze at whatever the mode
                // was on first render and the cycle would stick.
                setCurrentSplitMode(nextSplitMode(currentSplitMode()));
                render();
            },
            onContextMenu: function (ev) {
                ev.preventDefault();
                splitModeMenuOpen = !splitModeMenuOpen;
                render();
            }
        }, el('span', {
            innerHTML: svgIcon(activeSplit === 'auto'
                ? 'splitAuto'
                : activeSplit === 'vertical' ? 'splitVertical' : 'splitHorizontal'),
            style: 'width:14px;height:14px;display:flex'
        }));
        // Segmented view-switcher (B) — Request-full / Split / Response-
        // full. The explicit, discoverable counterpart to the splitter's
        // edge chevrons + drag (A); both drive the same maxed state via
        // window.__bowirePaneView (registered by initResizer per render).
        var PANE_VIEW_ICONS = {
            leading: '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.3"><rect x="1.5" y="3" width="9" height="10" rx="1" fill="currentColor" fill-opacity="0.22"/><rect x="12" y="3" width="2.5" height="10" rx="1"/></svg>',
            split: '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.3"><rect x="1.5" y="3" width="5.5" height="10" rx="1"/><rect x="9" y="3" width="5.5" height="10" rx="1"/></svg>',
            trailing: '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.3"><rect x="1.5" y="3" width="2.5" height="10" rx="1"/><rect x="5.5" y="3" width="9" height="10" rx="1" fill="currentColor" fill-opacity="0.22"/></svg>'
        };
        function paneViewBtn(view, label) {
            return el('button', {
                className: 'bowire-pane-view-btn',
                'data-view': view,
                title: label,
                'aria-label': label,
                onClick: function () {
                    if (window.__bowirePaneView && typeof window.__bowirePaneView.setMode === 'function') {
                        window.__bowirePaneView.setMode(view);
                    }
                }
            }, el('span', { innerHTML: PANE_VIEW_ICONS[view], style: 'width:14px;height:14px;display:flex' }));
        }
        var paneViewSwitcher = el('div', {
            className: 'bowire-pane-view-switcher',
            role: 'group',
            'aria-label': t('status.paneLayout')
        },
            paneViewBtn('leading', t('main.pane.requestOnly')),
            paneViewBtn('split', t('main.pane.split')),
            paneViewBtn('trailing', t('main.pane.responseOnly'))
        );
        // Seed the active highlight from the live layout state (falls back
        // to 'split' before initResizer's rAF registers the hook; that
        // rAF then calls syncPaneViewSwitcher() to correct it).
        (function () {
            var mode = (window.__bowirePaneView && window.__bowirePaneView.getMode)
                ? window.__bowirePaneView.getMode() : 'split';
            var b = paneViewSwitcher.querySelector('.bowire-pane-view-btn[data-view="' + mode + '"]');
            if (b) b.classList.add('is-active');
        })();
        // Group 1 — drawer/log toggles (Console, Activity, Tests). All
        // three open a panel or drawer, sharing the same 'show me what
        // happened' semantic. The Subscriptions pill sits on the LEFT
        // cluster (only when there's at least one active sub) — see
        // the build below; it's a leading pill that flags "you have
        // live streams running" before the operator scans the right-
        // hand chrome.
        right.appendChild(el('div', { className: 'bowire-statusbar-group' },
            consoleBtn, shelfBtn, activityBtn, testsBtn));
        // Group 2 — layout. The view-switcher (Request / Split /
        // Response) sits next to the orientation toggle; both are pane-
        // layout controls, isolated so they don't read as drawer buttons.
        // #250 — the right-click picker. Wrapped with the button so the
        // popover can anchor to it, and so the outside-click handler has
        // one container to test against.
        var splitWrap = el('div', { className: 'bowire-split-mode-wrap' }, splitBtn);
        if (splitModeMenuOpen) {
            var splitMenu = el('div', {
                id: 'bowire-split-mode-menu',
                className: 'bowire-split-mode-menu',
                role: 'menu'
            });
            [
                { mode: 'vertical', icon: 'splitVertical', label: t('topbar.splitPickVertical') },
                { mode: 'horizontal', icon: 'splitHorizontal', label: t('topbar.splitPickHorizontal') },
                { mode: 'auto', icon: 'splitAuto', label: t('topbar.splitPickAuto') }
            ].forEach(function (opt) {
                splitMenu.appendChild(el('button', {
                    type: 'button',
                    className: 'bowire-split-mode-menu-item' + (activeSplit === opt.mode ? ' active' : ''),
                    onClick: function () {
                        splitModeMenuOpen = false;
                        setCurrentSplitMode(opt.mode);
                        render();
                    }
                },
                    el('span', {
                        className: 'bowire-split-mode-menu-icon',
                        innerHTML: svgIcon(opt.icon)
                    }),
                    el('span', { textContent: opt.label })
                ));
            });
            splitWrap.appendChild(splitMenu);
        }
        right.appendChild(el('div', { className: 'bowire-statusbar-group' },
            paneViewSwitcher, splitWrap));
        // Group 3 — system (watch + connection). Watch + connection
        // pill describe the live link to the server, distinct from the
        // local-state drawers and layout switches to their left.
        var systemGroup = el('div', { className: 'bowire-statusbar-group' });
        if (typeof renderWatchButton === 'function') {
            var wb = renderWatchButton();
            if (wb) systemGroup.appendChild(wb);
        }
        // #185 — schema-change pill sits between the watch toggle and
        // the connection pill: it reports what the watch found, so it
        // reads as part of the same system cluster. Hidden while the
        // workspace's 7-day change log is empty.
        if (typeof renderSchemaChangePill === 'function') {
            var scp = renderSchemaChangePill();
            if (scp) systemGroup.appendChild(scp);
        }
        systemGroup.appendChild(renderConnectionPill());
        right.appendChild(systemGroup);
        bar.appendChild(right);

        return bar;
    }

    // ---- Topbar (brand + command palette + env + theme) ----
    //
    // Three-column grid: [brand | search palette | right controls]. On
    // narrow viewports the grid collapses to two rows (brand + controls
    // on row 1, search on row 2) — handled entirely in CSS.
    //
    // The search input here is the ONLY search in the app now. The old
    // sidebar search, sidebar header, sidebar env selector, and sidebar
    // footer theme toggle all moved into this topbar so the sidebar can
    // focus on service navigation.
    // Brand cluster (B-button + wordmark) used by both the topbar and
    // the app-drawer header — the drawer reuses the exact same markup
    // so when the drawer is open it lines up pixel-for-pixel over the
    // topbar's own brand and the "menu opened" affordance feels like
    // a single moving piece. `withoutId` skips the global id so the
    // drawer copy doesn't collide with the topbar copy in the DOM.
    function renderBrandCluster(opts) {
        opts = opts || {};
        var effectiveTheme = getEffectiveTheme();
        var logoSrc = effectiveTheme === 'dark'
            ? (config.logoIconMono || config.logoIcon)
            : config.logoIcon;
        var logoLayer = logoSrc
            ? el('img', { className: 'bowire-logo-icon', src: logoSrc, alt: '' })
            : el('div', { className: 'bowire-logo-icon', textContent: (config.title || 'B').charAt(0) });
        var burgerLayer = el('span', { className: 'bowire-logo-burger', 'aria-hidden': 'true' },
            el('span', { className: 'bowire-logo-burger-bar' }),
            el('span', { className: 'bowire-logo-burger-bar' }),
            el('span', { className: 'bowire-logo-burger-bar' })
        );
        var isOpen = (typeof appDrawerOpen !== 'undefined' && appDrawerOpen);
        var logoBtn = el('button', {
            type: 'button',
            className: 'bowire-logo-btn' + (isOpen ? ' is-open' : ''),
            title: isOpen ? t('topbar.closeMenu') : t('topbar.openMenu'),
            'aria-label': isOpen ? t('topbar.closeMenu') : t('topbar.openMenu'),
            'aria-expanded': isOpen ? 'true' : 'false',
            onClick: function () {
                if (typeof appDrawerOpen !== 'undefined') {
                    try { appDrawerOpen = !appDrawerOpen; } catch { /* let-shadow */ }
                }
                if (typeof render === 'function') render();
            }
        }, logoLayer, burgerLayer);
        var logoCol = el('div', { className: 'bowire-topbar-brand-logo-col' }, logoBtn);
        var brandAttrs = { className: 'bowire-topbar-brand' };
        if (!opts.withoutId) brandAttrs.id = 'bowire-topbar-brand';
        return el('div', brandAttrs,
            logoCol,
            el('div', { className: 'bowire-topbar-brand-text' },
                el('div', { className: 'bowire-logo-text', textContent: config.title }),
                config.description
                    ? el('div', { className: 'bowire-subtitle', textContent: config.description })
                    : null
            )
        );
    }

    function renderTopbar() {
        var bar = el('div', { id: 'bowire-topbar', className: 'bowire-topbar' });
        bar.appendChild(renderBrandCluster());

        // --- Command palette (center column) ---
        // #124 v2 — build paletteWrap unconditionally for stash on a
        // module-level slot so the modal-overlay mount in
        // render()'s body assembly can append it without rebuilding.
        var paletteWrap = el('div', { id: 'bowire-topbar-palette', className: 'bowire-topbar-palette' });
        _omniboxPaletteForModal = paletteWrap;

        var searchInputEl = el('input', {
            id: 'bowire-command-palette-input',
            className: 'bowire-command-palette-input',
            type: 'text',
            // Search-palette + autocomplete are meta-UI; opt out of
            // both the autocomplete-on-{{ trigger and the chip
            // overlay so the field stays a plain search box.
            'data-bowire-no-vars-chip': '1',
            'data-bowire-no-vars-ac': '1',
            placeholder: t('topbar.searchPlaceholder'),
            value: searchQuery,
            autocomplete: 'off',
            spellcheck: 'false',
            onFocus: function () {
                // Always pop the dropdown on focus so users see either
                // their live search results OR — when the field is
                // empty — the recently-used methods. Recents act as
                // "quick re-jump" entries; without this we'd silently
                // hide them and the user would have to start typing
                // before realising the palette can do that at all.
                searchSuggestionsOpen = true;
                render();
            },
            onInput: function (e) {
                searchQuery = e.target.value;
                searchSuggestionIndex = 0;
                // Keep the dropdown open even when the field is empty —
                // empty-query falls back to the recents list below.
                searchSuggestionsOpen = true;
                render();
                // Re-focus input after render and restore caret position
                var input = document.getElementById('bowire-command-palette-input');
                if (input) {
                    input.focus();
                    input.selectionStart = input.selectionEnd = input.value.length;
                }
            },
            onKeyDown: function (e) {
                if (searchSuggestionsOpen && searchSuggestionCache.length > 0) {
                    if (e.key === 'ArrowDown') {
                        e.preventDefault();
                        searchSuggestionIndex = (searchSuggestionIndex + 1) % searchSuggestionCache.length;
                        render();
                        // Keep focus in the input so the user can keep
                        // typing while navigating suggestions.
                        var inp = document.getElementById('bowire-command-palette-input');
                        if (inp) inp.focus();
                        return;
                    }
                    if (e.key === 'ArrowUp') {
                        e.preventDefault();
                        searchSuggestionIndex = (searchSuggestionIndex - 1 + searchSuggestionCache.length) % searchSuggestionCache.length;
                        render();
                        var inp2 = document.getElementById('bowire-command-palette-input');
                        if (inp2) inp2.focus();
                        return;
                    }
                    if (e.key === 'Enter') {
                        e.preventDefault();
                        var chosen = searchSuggestionCache[searchSuggestionIndex];
                        if (chosen && typeof chosen.onSelect === 'function') {
                            chosen.onSelect();
                            // Action sets searchSuggestionsOpen = false +
                            // clears searchQuery; the modal won't visibly
                            // close until the next render. Force one so
                            // the palette dismisses immediately after a
                            // pick.
                            render();
                        }
                        return;
                    }
                    if (e.key === 'Tab') {
                        // Close dropdown but don't steal focus
                        searchSuggestionsOpen = false;
                        render();
                        return;
                    }
                }
                if (e.key === 'Escape') {
                    e.preventDefault();
                    if (searchSuggestionsOpen) {
                        searchSuggestionsOpen = false;
                        render();
                    } else if (searchQuery) {
                        searchQuery = '';
                        render();
                    }
                    return;
                }
            }
        });

        var paletteRow = el('div', { className: 'bowire-command-palette-row' },
            el('span', { className: 'bowire-command-palette-icon', innerHTML: svgIcon('search') }),
            searchInputEl,
            el('span', {
                className: 'bowire-command-palette-hint',
                title: t('topbar.focusSearch'),
                textContent: '/'
            })
        );
        paletteWrap.appendChild(paletteRow);

        if (searchSuggestionsOpen) {
            // Empty query → recently-used methods (MRU re-jumps).
            // Non-empty query → live fuzzy match against everything.
            var suggestions = searchQuery.length > 0
                ? buildSearchSuggestions(searchQuery)
                : buildRecentMethodSuggestions();
            searchSuggestionCache = suggestions;
            if (searchSuggestionIndex >= suggestions.length) searchSuggestionIndex = 0;

            if (suggestions.length > 0) {
                var dropdown = el('div', {
                    id: 'bowire-command-palette-dropdown',
                    className: 'bowire-command-palette-dropdown',
                    // stopPropagation so the global outside-click handler
                    // doesn't swallow clicks on the dropdown items
                    onMouseDown: function (e) { e.stopPropagation(); }
                });

                var currentGroup = null;
                for (var si = 0; si < suggestions.length; si++) {
                    (function (s, idx) {
                        if (s.group !== currentGroup) {
                            currentGroup = s.group;
                            dropdown.appendChild(el('div', {
                                className: 'bowire-command-palette-group-header',
                                textContent: s.group
                            }));
                        }
                        var item = el('div', {
                            className: 'bowire-command-palette-item'
                                + (idx === searchSuggestionIndex ? ' selected' : ''),
                            dataset: { idx: String(idx) },
                            onMouseEnter: function () {
                                if (searchSuggestionIndex !== idx) {
                                    searchSuggestionIndex = idx;
                                    // Only update the selection class in place
                                    // to avoid a full render while hovering.
                                    var all = document.querySelectorAll('.bowire-command-palette-item');
                                    for (var i = 0; i < all.length; i++) {
                                        all[i].classList.toggle('selected', all[i].dataset.idx === String(idx));
                                    }
                                }
                            },
                            onClick: function (e) {
                                e.stopPropagation();
                                if (typeof s.onSelect === 'function') {
                                    s.onSelect();
                                    // Same reasoning as the Enter
                                    // handler: action mutates the
                                    // open-flag, render() is needed
                                    // to dismiss the modal.
                                    render();
                                }
                            }
                        });
                        if (s.icon) {
                            item.appendChild(el('span', {
                                className: 'bowire-command-palette-item-icon',
                                innerHTML: s.icon
                            }));
                        }
                        if (s.badge) {
                            item.appendChild(el('span', {
                                className: 'bowire-command-palette-item-badge',
                                dataset: { type: s.badgeType || '' },
                                textContent: s.badge
                            }));
                        }
                        item.appendChild(el('span', {
                            className: 'bowire-command-palette-item-label',
                            textContent: s.label
                        }));
                        if (s.sublabel) {
                            item.appendChild(el('span', {
                                className: 'bowire-command-palette-item-sublabel',
                                textContent: s.sublabel
                            }));
                        }
                        dropdown.appendChild(item);
                    })(suggestions[si], si);
                }
                paletteWrap.appendChild(dropdown);
            } else {
                // Two distinct empty states: no query → "you haven't
                // touched a method yet, type to search"; with query →
                // "I tried to match it and found nothing".
                var emptyText = searchQuery.length > 0
                    ? t('palette.noMatchesFor', { query: searchQuery })
                    : t('palette.noRecentMethods');
                var emptyDropdown = el('div', {
                    id: 'bowire-command-palette-dropdown',
                    className: 'bowire-command-palette-dropdown empty'
                },
                    el('div', { className: 'bowire-command-palette-empty',
                        textContent: emptyText })
                );
                paletteWrap.appendChild(emptyDropdown);
            }
        } else {
            searchSuggestionCache = [];
        }

        // #124 v2 — compact magnifier button. Built here so it can
        // be reused on the right cluster below. Click or
        // Cmd/Ctrl+K opens the modal overlay.
        var omniboxTriggerBtn = el('button', {
            id: 'bowire-omnibox-trigger',
            type: 'button',
            className: 'bowire-theme-toggle-btn bowire-omnibox-trigger-btn',
            title: t('topbar.searchTitle'),
            'aria-label': t('drawer.openPalette'),
            onClick: function () {
                searchSuggestionsOpen = true;
                searchSuggestionIndex = 0;
                render();
                afterRender(function () {
                    var input = document.getElementById('bowire-command-palette-input');
                    if (input) { input.focus(); input.select(); }
                });
            }
        }, el('span', {
            innerHTML: svgIcon('search'),
            style: 'width:16px;height:16px;display:flex'
        }));
        // Centre column stays empty — magnifier moves to the right
        // cluster where it groups naturally with Assistant + ⋮.
        bar.appendChild(el('div', { className: 'bowire-topbar-palette-spacer' }));
        // The actual paletteWrap (with input + suggestions) renders
        // INSIDE the modal overlay — see renderOmniboxModal below.
        // We still build it here to capture all the existing
        // suggestion + keyboard logic in one place.

        // Schema Watch toggle moved to the statusbar in #138 along
        // with the connection pill + env selector. Local definition
        // dropped from the topbar.

        // About button — pops the standalone About dialog (version,
        // open-source notices, Küstenlogik credit). 'info' glyph (i in
        // a circle) so it reads as 'what is this thing' and stays
        // distinct from the 'help' glyph (? in a circle) on the help
        // button right next to it. Both icons live in the topbar
        // directly now — overflow menu retired.
        var aboutBtn = el('button', {
            id: 'bowire-about-btn',
            className: 'bowire-theme-toggle-btn bowire-about-btn',
            title: t('settings.about.aria'),
            'aria-label': t('settings.about.aria'),
            // #297 — priority tag for the responsive horizontal overflow
            // pass. Lower priority = collapses first. data-topbar-label
            // feeds the ⋮ menu rows + the aria-label "More: …" summary.
            // data-topbar-icon names the svgIcon entry the popover
            // re-renders into its row.
            'data-topbar-priority': '5',
            'data-topbar-label': t('settings.about.title'),
            'data-topbar-icon': 'info',
            'data-topbar-group': 'info',
            onClick: openAbout
        }, el('span', {
            innerHTML: svgIcon('info'),
            // 14×14 matches the rest of the topbar's icon size — the
            // legacy 16×16 made the info / help pair read as visually
            // heavier than the neighbouring chips + buttons. Operator
            // feedback: 'the info/about symbol does not fit into the
            // top bar in size'.
            style: 'width:14px;height:14px;display:flex'
        }));

        // #153 UI phase — Tools menu. Single-item popover today
        // ("Reverse proxy…") so an operator who needs the launcher
        // doesn't have to dig into Settings for it. Sits in the
        // drawers group ahead of help / about so the cluster stays
        // ordered "action affordances → info affordances".
        var toolsMenuOpen = !!window._bowireToolsMenuOpen;
        var toolsBtn = el('button', {
            id: 'bowire-tools-btn',
            className: 'bowire-theme-toggle-btn' + (toolsMenuOpen ? ' active' : ''),
            title: t('settings.tools.title'),
            'aria-label': t('settings.tools.title'),
            'aria-haspopup': 'menu',
            'aria-expanded': toolsMenuOpen ? 'true' : 'false',
            'data-topbar-priority': '4',
            'data-topbar-label': t('settings.tools.title'),
            'data-topbar-icon': 'plug',
            'data-topbar-group': 'info',
            onClick: function (e) {
                e.stopPropagation();
                window._bowireToolsMenuOpen = !window._bowireToolsMenuOpen;
                render();
            }
        }, el('span', {
            innerHTML: svgIcon('plug'),
            style: 'width:14px;height:14px;display:flex'
        }));
        var toolsMenu = toolsMenuOpen
            ? el('div', {
                className: 'bowire-tools-menu',
                role: 'menu',
                style: 'position:absolute;top:42px;right:10px;background:var(--bowire-bg-elevated);border:1px solid var(--bowire-border-subtle);border-radius:6px;box-shadow:0 8px 24px rgba(0,0,0,0.2);min-width:220px;padding:4px;z-index:100',
                onClick: function (e) { e.stopPropagation(); }
            },
                el('button', {
                    type: 'button',
                    role: 'menuitem',
                    style: 'display:flex;align-items:center;gap:8px;width:100%;text-align:left;padding:8px 10px;background:none;border:none;color:var(--bowire-text);cursor:pointer;border-radius:4px;font-size:13px',
                    onMouseEnter: function (ev) { ev.currentTarget.style.background = 'var(--bowire-bg-hover, rgba(255,255,255,0.04))'; },
                    onMouseLeave: function (ev) { ev.currentTarget.style.background = 'none'; },
                    onClick: function () {
                        window._bowireToolsMenuOpen = false;
                        if (typeof window.bowireOpenReverseProxyModal === 'function') {
                            window.bowireOpenReverseProxyModal();
                        }
                        render();
                    }
                },
                    el('span', { innerHTML: svgIcon('connect'), style: 'width:14px;height:14px;display:flex' }),
                    el('span', { textContent: t('topbar.reverseProxy') })
                )
            )
            : null;

        // Help button — switches to the Help rail (#324). Greyed out
        // with an install hint when the Kuestenlogik.Bowire.Help
        // package isn't installed (capability probe at boot returned
        // available:false); click in that branch falls back to
        // opening bowire.io/docs externally.
        var helpActive = helpAvailable && railMode === 'help';
        var helpBtn = el('button', {
            id: 'bowire-help-btn',
            className: 'bowire-theme-toggle-btn'
                + (helpActive ? ' active' : '')
                + (helpAvailable ? '' : ' bowire-theme-toggle-btn-disabled'),
            title: helpAvailable
                ? (helpActive ? t('topbar.leaveHelp') : t('topbar.helpTitle'))
                : t('topbar.helpNotInstalled'),
            'aria-label': t('topbar.help'),
            // #297 — overflow priority tag (see aboutBtn).
            'data-topbar-priority': '5',
            'data-topbar-label': t('topbar.help'),
            'data-topbar-icon': 'help',
            'data-topbar-group': 'info',
            onClick: function () {
                if (helpAvailable) {
                    // #324 — toggle into / out of the Help rail. F1
                    // still acts as 'force open' (openHelpRail
                    // re-pins the contextual topic regardless of
                    // current state).
                    if (helpActive && typeof helpCloseDrawer === 'function') {
                        helpCloseDrawer();
                    } else if (typeof openHelpRail === 'function') {
                        openHelpRail();
                    } else if (typeof helpOpenDrawer === 'function') {
                        helpOpenDrawer();
                    }
                } else {
                    window.open('https://bowire.io/docs', '_blank', 'noopener');  // i18n-exempt: a URL
                }
            }
        }, el('span', {
            innerHTML: svgIcon('help'),
            style: 'width:14px;height:14px;display:flex'
        }));

        // Settings button — wrapped so the plugin-update badge (when
        // opted-in + the cached snapshot reports pending updates) can
        // position itself relative to the gear without needing a
        // dedicated topbar slot of its own.
        var settingsBtn = el('button', {
            id: 'bowire-settings-btn',
            className: 'bowire-theme-toggle-btn',
            title: t('sidebar.settings'),
            'aria-label': t('sidebar.settings'),
            onClick: openSettings
        }, el('span', {
            innerHTML: svgIcon('settings'),
            style: 'width:16px;height:16px;display:flex'
        }));
        var updateBadge = typeof renderPluginUpdateBadge === 'function'
            ? renderPluginUpdateBadge() : null;
        if (updateBadge) {
            settingsBtn = el('div', {
                className: 'bowire-settings-btn-wrapper',
            }, settingsBtn, updateBadge);
        }

        // AI drawer toggle (#90) — promoted from the response-pane tab
        // strip to a topbar control so the assistant is reachable from
        // anywhere in the workbench, not just when looking at a method
        // response. Badge carries the live hint count from the hint
        // engine, same number the old tab badge showed.
        //
        // #310 — module gate. When Settings → Modules has the AI module
        // turned off (or the package isn't installed), the button stays
        // out of the topbar entirely + the hint count short-circuits to
        // zero so we don't spin the hint engine for a hidden surface.
        var aiModuleOn = (typeof isModuleEnabled === 'function')
            ? isModuleEnabled('ai')
            : !!window.__bowireAi;
        var aiHintCount = 0;
        try {
            aiHintCount = (aiModuleOn && window.__bowireAi)
                ? window.__bowireAi.hintCount() : 0;
        } catch { /* ignore */ }
        var aiToggleBtn = el('button', {
            id: 'bowire-ai-drawer-toggle',
            // Reuse the .bowire-theme-toggle-btn baseline so the AI
            // button matches the env / watch / theme / about / settings
            // chrome (34px height, bordered pill, transparent bg, hover).
            // The .bowire-ai-drawer-toggle modifier adds the active-state
            // highlight + anchors the hint-count badge. Originally used
            // a made-up .bowire-topbar-icon-btn that had no rules — the
            // button collapsed to a thin sliver without an icon.
            className: 'bowire-theme-toggle-btn bowire-ai-drawer-toggle' + (aiDrawerOpen ? ' active' : ''),
            title: aiDrawerOpen ? t('topbar.closeAssistant') : t('topbar.openAssistant'),
            'aria-label': t('topbar.toggleAssistant'),
            // #297 — overflow priority tag.
            'data-topbar-priority': '3',
            'data-topbar-label': t('settings.assistant.title'),
            'data-topbar-icon': 'bot',
            'data-topbar-group': 'ai',
            onClick: function () {
                aiDrawerOpen = !aiDrawerOpen;
                try { localStorage.setItem('bowire_ai_drawer_open', aiDrawerOpen ? '1' : '0'); } catch { /* ignore */ }
                // #299 — opening the panel should also make it the
                // active tab in the unified right drawer.
                if (aiDrawerOpen) {
                    rightDrawerActiveTab = 'assistant';
                    try { localStorage.setItem('bowire_right_drawer_active_tab', 'assistant'); } catch { /* ignore */ }
                }
                render();
            }
        },
            el('span', {
                innerHTML: svgIcon('bot'),
                style: 'width:16px;height:16px;display:flex',
            }),
            aiHintCount > 0
                ? el('span', { className: 'bowire-ai-drawer-badge', textContent: String(aiHintCount) })
                : null
        );
        // #310 — module-off → suppress the button. The Settings → Modules
        // panel stays the place to bring it back. We close the drawer
        // too so a switch-off-while-open doesn't leave the drawer pane
        // visible without a way to close it.
        if (!aiModuleOn) {
            aiToggleBtn = null;
            if (aiDrawerOpen) {
                aiDrawerOpen = false;
                try { localStorage.setItem('bowire_ai_drawer_open', '0'); } catch { /* ignore */ }
            }
        }

        // Security drawer toggle (#111). Sits next to the AI drawer
        // toggle. Shield icon signals "scanner / analysis tools" —
        // distinct from the assistant's bot icon. Drawer hosts the
        // Threat-Model surface that used to live inside the AI drawer.
        var securityToggleBtn = el('button', {
            id: 'bowire-security-drawer-toggle',
            className: 'bowire-theme-toggle-btn bowire-security-drawer-toggle' + (securityDrawerOpen ? ' active' : ''),
            title: securityDrawerOpen ? t('topbar.closeSecurity') : t('topbar.openSecurity'),
            'aria-label': t('topbar.toggleSecurity'),
            onClick: function () {
                securityDrawerOpen = !securityDrawerOpen;
                try { localStorage.setItem('bowire_security_drawer_open', securityDrawerOpen ? '1' : '0'); } catch { /* ignore */ }
                render();
            }
        },
            el('span', {
                innerHTML: svgIcon('shield'),
                style: 'width:16px;height:16px;display:flex',
            })
        );

        // #292 — Theme / Help / About promoted out of the ⋮ overflow
        // into direct topbar buttons. Theme is a three-state cycle
        // (auto → dark → light → auto), rendered by the existing
        // renderThemeToggle helper that picks the right icon for the
        // current state.
        var themeBtn = (typeof renderThemeToggle === 'function') ? renderThemeToggle() : null;

        // #296 — Topbar history group: Undo + Redo + Trash. Visible,
        // discoverable equivalents of the existing Ctrl/Cmd+Z + Shift+Z
        // shortcuts plus the aggregated Trash drawer that surfaces
        // every soft-deleted bucket in the active workspace. The
        // buttons reuse the existing undoLastAction / redoLastAction
        // helpers from prologue.js so there's no parallel state
        // machine.
        var _undoLabel = (typeof nextUndoLabel === 'function') ? nextUndoLabel() : null;
        var _redoLabel = (typeof nextRedoLabel === 'function') ? nextRedoLabel() : null;
        var _undoDisabled = !_undoLabel;
        var _redoDisabled = !_redoLabel;
        var undoBtn = el('button', {
            id: 'bowire-topbar-undo-btn',
            type: 'button',
            className: 'bowire-theme-toggle-btn bowire-topbar-history-btn'
                + (_undoDisabled ? ' bowire-theme-toggle-btn-disabled' : ''),
            disabled: _undoDisabled ? 'disabled' : null,
            'aria-disabled': _undoDisabled ? 'true' : 'false',
            title: _undoDisabled
                ? t('topbar.nothingToUndo')
                : ('Undo: ' + _undoLabel + ' (Ctrl/Cmd+Z)'),
            'aria-label': _undoDisabled ? t('topbar.undoAriaNothing') : ('Undo: ' + _undoLabel),
            // #297 — overflow priority tag. Undo + Redo are the last
            // collapsible buttons because they're the most discoverable
            // editor-context affordances; Trash is rarer.
            'data-topbar-priority': '1',
            'data-topbar-label': t('common.undo'),
            'data-topbar-icon': 'undo',
            'data-topbar-group': 'history',
            onClick: function () {
                if (_undoDisabled) return;
                if (typeof undoLastAction === 'function') {
                    var u = undoLastAction();
                    if (u && typeof toast === 'function') toast(t('actionLog.undone', { title: actionTitle(u) }), 'info');
                    render();
                }
            }
        }, el('span', {
            innerHTML: svgIcon('undo'),
            style: 'width:16px;height:16px;display:flex'
        }));
        var redoBtn = el('button', {
            id: 'bowire-topbar-redo-btn',
            type: 'button',
            className: 'bowire-theme-toggle-btn bowire-topbar-history-btn'
                + (_redoDisabled ? ' bowire-theme-toggle-btn-disabled' : ''),
            disabled: _redoDisabled ? 'disabled' : null,
            'aria-disabled': _redoDisabled ? 'true' : 'false',
            title: _redoDisabled
                ? t('topbar.nothingToRedo')
                : ('Redo: ' + _redoLabel + ' (Ctrl/Cmd+Shift+Z)'),
            'aria-label': _redoDisabled ? t('topbar.redoAriaNothing') : ('Redo: ' + _redoLabel),
            // #297 — overflow priority tag.
            'data-topbar-priority': '1',
            'data-topbar-label': t('activity.redo'),
            'data-topbar-icon': 'redo',
            'data-topbar-group': 'history',
            onClick: function () {
                if (_redoDisabled) return;
                if (typeof redoLastAction === 'function') {
                    var r = redoLastAction();
                    if (r && typeof toast === 'function') toast(t('actionLog.redone', { title: actionTitle(r) }), 'info');
                    render();
                }
            }
        }, el('span', {
            innerHTML: svgIcon('redo'),
            style: 'width:16px;height:16px;display:flex'
        }));
        // Aggregate trash count across every bucket in the active
        // workspace. Workspaces section is a placeholder until #194
        // soft-delete lands; it always contributes 0 today.
        var _trashRec = (typeof recordingsTrash !== 'undefined' && Array.isArray(recordingsTrash)) ? recordingsTrash.length : 0;
        var _trashCol = (typeof collectionsTrash !== 'undefined' && Array.isArray(collectionsTrash)) ? collectionsTrash.length : 0;
        var _trashTabs = (typeof tabsTrash !== 'undefined' && Array.isArray(tabsTrash)) ? tabsTrash.length : 0;
        var _trashTotal = _trashRec + _trashCol + _trashTabs;
        var trashBtn = el('button', {
            id: 'bowire-topbar-trash-btn',
            type: 'button',
            className: 'bowire-theme-toggle-btn bowire-topbar-history-btn'
                + (globalTrashOpen ? ' active' : ''),
            title: globalTrashOpen
                ? t('topbar.closeTrash')
                // #688 - one message, two shapes.
                : t(_trashTotal === 1 ? 'topbar.trashOne' : 'topbar.trashMany',
                    { count: _trashTotal }),
            'aria-label': t('topbar.toggleTrash'),
            // #297 — overflow priority tag. Trash collapses before
            // Undo/Redo (rarer affordance, less muscle-memory cost).
            'data-topbar-priority': '2',
            'data-topbar-label': t('topbar.trash'),
            'data-topbar-group': 'history',
            'data-topbar-icon': 'trash',
            onClick: function () {
                globalTrashOpen = !globalTrashOpen;
                render();
            }
        },
            el('span', {
                innerHTML: svgIcon('trash'),
                style: 'width:16px;height:16px;display:flex'
            }),
            _trashTotal > 0
                ? el('span', {
                    className: 'bowire-topbar-trash-badge',
                    textContent: String(_trashTotal)
                })
                : null
        );

        // #116 Workspaces Phase 1 — workspace switcher chip.
        // Click opens a small menu with every workspace + a
        // 'New workspace…' action.
        var ws = activeWorkspace();
        // Chip is always a dropdown trigger — even with zero workspaces
        // the operator clicks the chip and sees a menu. The menu carries
        // the "+ New workspace…" action so the empty state is one click
        // (chip) → one click (item) instead of a direct dialog. Keeps
        // the affordance discoverable + uniform across the two states.
        var wsChip = el('button', {
            id: 'bowire-workspace-chip',
            type: 'button',
            className: 'bowire-workspace-chip' + (workspaceMenuOpen ? ' active' : ''),
            title: ws ? t('main.ws.titled', { name: ws.name })
    : t('topbar.noWorkspaceCreate'),
            'aria-label': ws ? t('topbar.switchWorkspace') : t('sidebar.ws.new'),
            onClick: function (e) {
                e.stopPropagation();
                // Close any other topbar dropdown before toggling
                // ours. The env dropdown is mounted imperatively
                // (envBtnWrapper.appendChild(menu) + a setTimeout
                // outside-click handler) instead of via the render-
                // state path the workspace menu uses, so a click
                // here doesn't bubble into its outside-handler — we
                // have to remove the menu node ourselves. Without
                // this the env dropdown stayed open in the
                // background when the user clicked the workspace
                // chip and vice versa.
                var openEnvMenu = document.querySelector('.bowire-env-dropdown-menu');
                if (openEnvMenu) openEnvMenu.remove();
                workspaceMenuOpen = !workspaceMenuOpen;
                render();
            }
        },
            (function () {
                // Same Lucide 'layers' glyph as the dropdown rows — the
                // top "leaf" picks up the active workspace's chosen
                // colour, the lower two layers inherit currentColor.
                // When there's no active workspace, the top layer falls
                // back to tertiary so the chip reads as "empty / pick".
                var chipColor = ws ? safeColor(ws.color, 'var(--bowire-accent)') : 'var(--bowire-text-tertiary)';
                var chipGlyph = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" width="14" height="14">'
                    + '<polygon points="12 2 2 7 12 12 22 7 12 2" fill="' + chipColor + '" stroke="' + chipColor + '"/>'
                    + '<polyline points="2 17 12 22 22 17"/>'
                    + '<polyline points="2 12 12 17 22 12"/>'
                    + '</svg>';
                return el('span', { className: 'bowire-workspace-chip-dot', innerHTML: chipGlyph });
            })(),
            el('span', {
                className: 'bowire-workspace-chip-name',
                textContent: ws ? ws.name : 'No workspace'
            }),
            el('span', { className: 'bowire-workspace-chip-caret', innerHTML: svgIcon('chevronDown') })
        );

        // #297 — Responsive horizontal overflow. ⋮ button is always
        // rendered; CSS hides it unless _layoutTopbarRight() flags the
        // cluster as overflowing (adds .has-overflow). The popover
        // below is rendered only when both the open-flag is set AND
        // the layout pass actually hid something. Catalogue order
        // mirrors the rail-overflow pattern (#164 v3) so the popover
        // can be rebuilt deterministically from data-topbar-priority
        // attributes after every render.
        var hiddenItems = (_topbarRightOverflowHidden || []).slice();
        var topbarRightOverflowBtn = el('button', {
            type: 'button',
            id: 'bowire-topbar-right-overflow-btn',
            className: 'bowire-theme-toggle-btn bowire-topbar-right-overflow-btn'
                + (topbarRightOverflowOpen ? ' active' : ''),
            title: hiddenItems.length > 0
                ? t('topbar.moreList', {
                    list: hiddenItems.map(function (h) { return h.label; }).join(', ')
                })
                : t('topbar.more'),
            'aria-label': hiddenItems.length > 0
                ? t('topbar.moreList', {
                    list: hiddenItems.map(function (h) { return h.label; }).join(', ')
                })
                : t('topbar.more'),
            'aria-haspopup': 'menu',
            'aria-expanded': topbarRightOverflowOpen ? 'true' : 'false',
            onClick: function (e) {
                e.stopPropagation();
                topbarRightOverflowOpen = !topbarRightOverflowOpen;
                render();
            }
        }, el('span', {
            innerHTML: svgIcon('dots'),
            style: 'width:16px;height:16px;display:flex'
        }));

        // Popover with the hidden items. Re-fires each hidden button's
        // click handler via id lookup so the menu rows behave EXACTLY
        // like the inline buttons would (disabled state, drawer toggle,
        // theme cycle…). No parallel onClick logic to drift.
        var topbarRightOverflowPopover = null;
        if (topbarRightOverflowOpen && hiddenItems.length > 0) {
            topbarRightOverflowPopover = el('div', {
                id: 'bowire-topbar-right-overflow-popover',
                className: 'bowire-topbar-right-overflow-popover',
                role: 'menu',
                onClick: function (e) { e.stopPropagation(); }
            });
            // Mirror the rail-strip's group dividers inside the topbar
            // overflow popover so semantic groups (history, ai,
            // appearance, info) stay visible when items hide.
            var _topbarPopoverLastGroup = null;
            hiddenItems.forEach(function (h) {
                if (_topbarPopoverLastGroup !== null && h.group !== _topbarPopoverLastGroup) {
                    topbarRightOverflowPopover.appendChild(el('div', {
                        className: 'bowire-topbar-right-overflow-divider',
                        role: 'separator'
                    }));
                }
                _topbarPopoverLastGroup = h.group;
                topbarRightOverflowPopover.appendChild(el('button', {
                    type: 'button',
                    role: 'menuitem',
                    className: 'bowire-topbar-right-overflow-item',
                    disabled: h.disabled ? 'disabled' : null,
                    onClick: function (e) {
                        e.stopPropagation();
                        topbarRightOverflowOpen = false;
                        // Resolve the source button at click time —
                        // morphdom may have replaced the original node
                        // between popover open and click (Memory:
                        // morphdom-stale-handler-pitfall). Click the
                        // live element so its onClick handler runs in
                        // whatever closure the latest render gave it.
                        var live = document.getElementById(h.id);
                        if (live && !live.disabled) live.click();
                        else render();
                    }
                },
                    el('span', {
                        className: 'bowire-topbar-right-overflow-item-icon',
                        innerHTML: svgIcon(h.icon || 'dots')
                    }),
                    el('span', {
                        className: 'bowire-topbar-right-overflow-item-label',
                        textContent: h.label
                    })
                ));
            });
        }

        var right = el('div', { id: 'bowire-topbar-right', className: 'bowire-topbar-right' },
            // Search trigger leads the right cluster (operator
            // feedback: 'the search tool should come even before the
            // workspace selection'). Click or Cmd/Ctrl+K opens the
            // omnibox modal. Hosted as a bare button — its own group
            // with no neighbours — so it reads as the primary
            // discovery affordance ahead of the editor-context group.
            el('div', { className: 'bowire-topbar-group bowire-topbar-search' },
                omniboxTriggerBtn
            ),
            // #116 workspace + #138 env selector form the editor-
            // context group — both describe 'what state am I
            // editing right now'.
            el('div', { className: 'bowire-topbar-group bowire-topbar-context' },
                wsChip,
                workspaceMenuOpen ? el('div', {
                    className: 'bowire-workspace-menu',
                    onClick: function (e) { e.stopPropagation(); }
                },
                    el('div', { className: 'bowire-workspace-menu-section' },
                        // Cross-cutting workspace sort applies in the
                        // dropdown too (same workspacesSortBy state as
                        // the sidebar + overview). No search filter
                        // here — the dropdown is a quick-pick surface,
                        // not a full search UI.
                        (typeof getSortedWorkspaces === 'function'
                            ? getSortedWorkspaces()
                            : workspaces).map(function (w) {
                            var isActive = w.id === activeWorkspaceId;
                            // Per-row leading glyph: the Workspaces rail icon
                            // (Lucide 'layers') with the top "leaf" filled in
                            // the workspace's chosen colour and the lower two
                            // layers inheriting currentColor. Reads as "this
                            // is a workspace, identified by its colour" — more
                            // contextual than a plain coloured dot, and the
                            // top-layer-only colouring keeps the layered
                            // metaphor recognisable instead of flooding the
                            // whole glyph with the accent.
                            var wsColor = safeColor(w.color, 'var(--bowire-accent)');
                            var glyph = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" width="14" height="14">'
                                + '<polygon points="12 2 2 7 12 12 22 7 12 2" fill="' + wsColor + '" stroke="' + wsColor + '"/>'
                                + '<polyline points="2 17 12 22 22 17"/>'
                                + '<polyline points="2 12 12 17 22 12"/>'
                                + '</svg>';
                            // #276 — Topbar dropdown trimmed to quick-
                            // access (Postman / VS Code convention):
                            // the rows only carry the active-state ✓
                            // marker now. Rename / Edit / Delete moved
                            // to the Workspaces rail sidebar so the
                            // topbar dropdown reads as a fast pick
                            // surface instead of a management
                            // panel.
                            // Per-row tools: active-state ✓ marker +
                            // hover-revealed Rename / Save-as-template /
                            // Delete. User feedback after #276: the
                            // dropdown is the quick-access surface AND
                            // a practical reach for management when
                            // the sidebar is collapsed — full parity
                            // with sidebar + overview was the right
                            // call, not the trim. Action handlers
                            // delegate to _workspaceRowActionDefs if
                            // present so the three surfaces (sidebar /
                            // overview / dropdown) share one source of
                            // truth.
                            // Def shape from _workspaceRowActionDefs:
                            // { key, icon, label, title, onClick }. The
                            // dropdown surfaces a CURATED quick-access
                            // subset (not every action) — Settings +
                            // Rename + Delete. Save-as-template +
                            // Duplicate are rarer operations that live
                            // on the sidebar + overview, where there's
                            // room to carry the full set without
                            // crowding the quick-pick surface.
                            var defs = (typeof _workspaceRowActionDefs === 'function')
                                ? _workspaceRowActionDefs(w) : null;
                            var settingsDef = defs && defs.find(function (d) { return d.key === 'settings'; });
                            var renameDef = defs && defs.find(function (d) { return d.key === 'rename'; });
                            var deleteDef = defs && defs.find(function (d) { return d.key === 'delete'; });
                            function _toolBtn(def, danger) {
                                if (!def) return null;
                                var classes = 'bowire-workspace-menu-item-tool'
                                    + (danger ? ' bowire-workspace-menu-item-tool-danger' : '');
                                return el('button', {
                                    type: 'button',
                                    className: classes,
                                    title: def.title || def.label,
                                    'aria-label': def.label,
                                    innerHTML: (typeof svgIcon === 'function') ? svgIcon(def.icon) : def.icon,
                                    onClick: function (e) {
                                        e.stopPropagation();
                                        workspaceMenuOpen = false;
                                        if (typeof def.onClick === 'function') def.onClick();
                                    }
                                });
                            }
                            return el('div', {
                                className: 'bowire-workspace-menu-item' + (isActive ? ' active' : ''),
                                onClick: function () {
                                    if (!isActive) switchWorkspace(w.id);
                                    workspaceMenuOpen = false;
                                    render();
                                }
                            },
                                el('span', { className: 'bowire-workspace-menu-item-glyph', innerHTML: glyph }),
                                el('span', { className: 'bowire-workspace-menu-item-name', textContent: w.name }),
                                el('div', { className: 'bowire-workspace-menu-item-tools' },
                                    // Layout matches the sidebar
                                    // (master surface for the row
                                    // shape): hover tools first
                                    // (Settings / Rename / Delete),
                                    // then the active-indicator at
                                    // the END. Active = filled
                                    // accent-color checkmark, always
                                    // visible. Inactive = hover-
                                    // revealed click-to-activate
                                    // button, tool-color. Both share
                                    // the same rightmost slot
                                    // (fixed-width 18×18).
                                    _toolBtn(settingsDef, false),
                                    _toolBtn(renameDef, false),
                                    _toolBtn(deleteDef, true),
                                    isActive
                                        ? el('span', {
                                            className: 'bowire-workspace-menu-item-check is-active',
                                            innerHTML: (typeof svgIcon === 'function') ? svgIcon('check') : '✓',
                                            'aria-hidden': 'false',
                                            title: t('topbar.activeWorkspace')
                                        })
                                        : el('button', {
                                            type: 'button',
                                            className: 'bowire-workspace-menu-item-check bowire-workspace-menu-item-activate',
                                            innerHTML: (typeof svgIcon === 'function') ? svgIcon('check') : '✓',
                                            title: t('sidebar.ws.switchTo'),
                                            'aria-label': t('sidebar.ws.switchTo'),
                                            onClick: function (e) {
                                                e.stopPropagation();
                                                switchWorkspace(w.id);
                                                workspaceMenuOpen = false;
                                                render();
                                            }
                                        })
                                )
                            );
                        })
                    ),
                    workspaces.length > 0 ? el('div', { className: 'bowire-workspace-menu-divider' }) : null,
                    el('div', {
                        className: 'bowire-workspace-menu-item bowire-workspace-menu-item-action',
                        onClick: function () {
                            workspaceMenuOpen = false;
                            render();
                            openCreateWorkspaceDialog();
                        }
                    },
                        el('span', { className: 'bowire-workspace-menu-item-icon', textContent: '+' }),
                        el('span', { textContent: t('sidebar.ws.new') })
                    ),
                    // Secondary entry — leads to the full Workspaces
                    // overview. The dropdown carries the quick-access
                    // actions (switch / + new), the overview is the
                    // place to do the heavier management (rename /
                    // duplicate / save-as-template / delete in a list
                    // surface). Both no-workspace + has-workspaces
                    // states get this entry so the welcome state can
                    // funnel through it too (the empty overview
                    // itself guides toward the first create).
                    el('div', {
                        className: 'bowire-workspace-menu-item bowire-workspace-menu-item-action',
                        onClick: function () {
                            workspaceMenuOpen = false;
                            railMode = 'workspaces';
                            try { localStorage.setItem('bowire_rail_mode', 'workspaces'); } catch { /* ignore */ }
                            workspaceTreeSelection = { kind: 'workspaces-overview' };
                            render();
                        }
                    },
                        el('span', { className: 'bowire-workspace-menu-item-icon',
                            innerHTML: (typeof svgIcon === 'function') ? svgIcon('list') : '☰' }),
                        el('span', { textContent: t('common.manageWorkspaces') })
                    )
                    // Bottom "Rename current…" / "Edit current…" / "Delete
                    // current" items retired — per-row pencil / gear / trash
                    // cover every workspace including the active one, so a
                    // duplicate bottom block would just be noise.
                ) : null,
                renderEnvSelector(),
            ),
            // #296 — history group: Undo / Redo / Trash. Sits between
            // the editor-context group (workspace + env) and the
            // drawers group so the affordances read as "global
            // history affordances" — clearly tied to the action log
            // foundation (#168) and the cross-rail trash buckets
            // rather than the editor's current state.
            el('div', { className: 'bowire-topbar-group bowire-topbar-history' },
                undoBtn,
                redoBtn,
                trashBtn
            ),
            // Drawer + utility group. Security toggle retired in
            // #133 Phase 2 (Security is a rail mode now, not a
            // drawer). Assistant stays as a drawer because it's
            // cross-cutting. Theme / Help / About promoted out of
            // the old ⋮ overflow (#292) — Settings stays at the
            // activity-rail bottom per VS Code / JetBrains convention.
            // (Omnibox search trigger moved to its own group AHEAD
            // of the editor-context group — leads the right cluster.)
            el('div', { className: 'bowire-topbar-group bowire-topbar-drawers',
                style: 'position:relative' },
                aiToggleBtn,
                themeBtn,
                toolsBtn,
                toolsMenu,
                // #98 — who is signed in. Returns null in single-user mode,
                // where there is nobody to identify; the fragment owns the
                // whole affordance so this stays one call.
                (typeof renderUserChip === 'function') ? renderUserChip() : null,
                // #1212 — ⛶ enters focus mode.
                (typeof renderFocusModeButton === 'function') ? renderFocusModeButton() : null,
                helpBtn,
                aboutBtn
            ),
            // #297 — overflow ⋮ button sits in its own trailing group so
            // the divider-between-groups CSS rule reads it as a peer
            // cluster instead of crowding the Drawers separator. The
            // popover is appended OUTSIDE the group so the group's
            // overflow:visible isn't required — popover is absolutely
            // positioned relative to bowire-topbar-right.
            el('div', {
                className: 'bowire-topbar-group bowire-topbar-right-overflow-group',
                style: 'display:none' // unhidden by _layoutTopbarRight when needed
            }, topbarRightOverflowBtn),
            topbarRightOverflowPopover
        );
        bar.appendChild(right);

        return bar;
    }

    // Theme toggle — three-state cycle (auto → dark → light → auto).
    //
    // CRITICAL: the onClick handler reads themePreference FRESH each
    // time it fires instead of closing over a captured value. morphdom
    // preserves DOM nodes across renders, which means it also preserves
    // the original click listeners — a captured `currentTheme` from the
    // first render would stay stuck at "dark" and every click would
    // compute `next = "light"`, so light → dark would silently no-op.
    // Reading the state at click time works regardless of how many
    // times the DOM has been re-diffed underneath us.
    // #129 — shared theme cycle so the overflow menu (and any future
    // caller) can advance the theme without rendering the visible
    // toggle button. Same auto → dark → light → auto rotation as the
    // toggle's onClick.
    function cycleTheme() {
        var cur = themePreference;
        var next = cur === 'auto' ? 'dark'
                 : cur === 'dark' ? 'light'
                 : 'auto';
        setThemePreference(next);
    }

    function renderThemeToggle() {
        var pref = themePreference;
        var iconName;
        var nextLabel;
        // State-pattern: icon shows the CURRENT theme, not the action
        // that a click would perform. Matches what GitHub / Apple /
        // VS Code / MudBlazor do — the Tooltip communicates the action
        // (see title attribute below). Action-pattern (sun while dark)
        // was confusing because the visible symbol didn't match the
        // actual state.
        if (pref === 'auto') {
            iconName = 'themeAuto';
            nextLabel = 'dark';
        } else if (pref === 'dark') {
            iconName = 'moon';  // we're in dark mode → show moon
            nextLabel = 'light';
        } else {
            iconName = 'sun';   // we're in light mode → show sun
            nextLabel = 'auto';
        }

        // Icon-only button \u2014 the topbar cluster is dense (env, watch,
        // theme, AI, about, settings). The visible label was redundant
        // with the icon's state-pattern, so dropped. The full state +
        // next-action is in the tooltip; the accessible name is in
        // aria-label.
        return el('button', {
            id: 'bowire-theme-toggle-btn',
            className: 'bowire-theme-toggle-btn' + (pref === 'auto' ? ' is-auto' : ''),
            title: t('topbar.themeTitle', {
                current: themeLabel(pref), next: themeLabel(nextLabel)
            }),
            'aria-label': t('topbar.themeAria', { current: themeLabel(pref) }),
            // #297 \u2014 overflow priority tag. data-topbar-icon mirrors
            // the icon picked above so the popover row shows the same
            // glyph as the inline button.
            'data-topbar-priority': '4',
            'data-topbar-label': t('drawer.theme'),
            'data-topbar-group': 'appearance',
            'data-topbar-icon': iconName,
            onClick: function () {
                var cur = themePreference;
                var next = cur === 'auto' ? 'dark'
                         : cur === 'dark' ? 'light'
                         : 'auto';
                setThemePreference(next);
                render();
            }
        },
            el('span', {
                innerHTML: svgIcon(iconName),
                style: 'width:16px;height:16px;display:flex'
            })
        );
    }

    // Empty-query suggestions: the methods the user touched most
    // recently, in MRU order. Filtered to only those still present in
    // the live `services` set so a stale recent doesn't dead-end the
    // user with an unselectable row. The onSelect mirrors the live
    // search variant exactly so picking a recent feels identical.
    function buildRecentMethodSuggestions() {
        var recents = getRecentMethods();
        if (!recents.length) return [];
        var out = [];
        for (var i = 0; i < recents.length; i++) {
            var r = recents[i];
            var svc = null, method = null;
            for (var si = 0; si < services.length && !method; si++) {
                if (services[si].name !== r.service) continue;
                svc = services[si];
                if (!svc.methods) break;
                for (var mi = 0; mi < svc.methods.length; mi++) {
                    if (svc.methods[mi].name === r.method) {
                        method = svc.methods[mi];
                        break;
                    }
                }
            }
            if (!svc || !method) continue;
            (function (mm, ms) {
                var proto = protocols.find(function (p) { return p.id === ms.source; });
                out.push({
                    group: 'Recently used',
                    label: mm.name,
                    sublabel: ms.name,
                    icon: proto ? proto.icon : null,
                    badge: mm.methodType === 'Unary' ? null : (mm.methodType || ''),
                    badgeType: (mm.methodType || '').toLowerCase(),
                    onSelect: function () {
                        searchSuggestionsOpen = false;
                        searchQuery = '';
                        openTab(ms, mm);
                    }
                });
            })(method, svc);
        }
        return out;
    }

    // #124 Phase 2 — scoring layer for the method-match ranking.
    // Returns 0 = no hit, higher = better. Layers as the issue body
    // enumerates:
    //   1000  exact name match (case-insensitive)
    //    500  name prefix match
    //    200  camelCase / snake / kebab boundary match in name
    //    100  plain substring in name
    //     50  substring elsewhere (fullName / service / description /
    //         summary / httpPath)
    // Plus boosts on top of the base score:
    //     +75 method is in the recently-used list (MRU bonus)
    //     +25 same-protocol bonus when a protocol filter is active
    // Workspace-affinity is implicit because services[] is already
    // workspace-scoped — no extra bonus needed today.
    function _scoreMethodMatch(method, svc, qLower) {
        var name = (method.name || '').toLowerCase();
        var base = 0;
        if (name === qLower) base = 1000;
        else if (name.indexOf(qLower) === 0) base = 500;
        else {
            // camelCase / snake / kebab boundary: query matches the start
            // of a name segment (after upper-case, _, - or /).
            var boundaryHit = false;
            var raw = method.name || '';
            for (var i = 0; i < raw.length - qLower.length + 1; i++) {
                var prevChar = i === 0 ? '_' : raw.charAt(i - 1);
                var atBoundary = i === 0
                    || prevChar === '_' || prevChar === '-' || prevChar === '/'
                    || (prevChar === prevChar.toLowerCase() && raw.charAt(i) !== raw.charAt(i).toLowerCase());
                if (atBoundary && raw.substring(i, i + qLower.length).toLowerCase() === qLower) {
                    boundaryHit = true;
                    break;
                }
            }
            if (boundaryHit) base = 200;
            else if (name.indexOf(qLower) !== -1) base = 100;
            else {
                var extras = (
                    (method.fullName || '') + ' ' +
                    (svc.name || '') + ' ' +
                    (method.description || '') + ' ' +
                    (method.summary || '') + ' ' +
                    (method.httpPath || '')
                ).toLowerCase();
                if (extras.indexOf(qLower) !== -1) base = 50;
            }
        }
        if (base === 0) return 0;
        // MRU bonus.
        try {
            var recents = (typeof getRecentMethods === 'function') ? getRecentMethods() : [];
            for (var r = 0; r < recents.length; r++) {
                if (recents[r].service === svc.name && recents[r].method === method.name) {
                    base += 75;
                    break;
                }
            }
        } catch { /* recents may not be loaded yet */ }
        // Protocol-filter affinity.
        try {
            if (typeof protocolFilter !== 'undefined' && protocolFilter.size > 0
                && protocolFilter.has(svc.source)) {
                base += 25;
            }
        } catch { /* ignore */ }
        // #156 — favorite bonus. Methods the operator has explicitly
        // pinned rise above tied matches; the dropdown also renders
        // a star glyph on the row so the user sees why it's at the
        // top. Same +50 weight as a substring-elsewhere hit, so a
        // favorite that matches by name beats an unfavorite that
        // matches by name (both have base 100), but a favorite
        // matched only by description (base 50) still loses to an
        // unfavorite matched by name (base 100). Intent: nudge, not
        // override.
        try {
            if (typeof isFavorite === 'function' && isFavorite(svc.name, method.name)) {
                base += 50;
            }
        } catch { /* ignore */ }
        return base;
    }

    // Builds the list of suggestions shown under the command palette.
    // Order: AI lane (?-prefix) → Methods (scored top 8) → Filters →
    // Recordings → Mocks → Navigate → Protocols → Environments. Each
    // suggestion carries an onSelect callback that does the work.
    function buildSearchSuggestions(query) {
        var q = (query || '').trim();
        if (!q) return [];
        var qLower = q.toLowerCase();
        var out = [];

        // --- #124 AI lane via `?` prefix ---
        // Single ? — empty prompt, just an affordance row.
        // ?<text> — routes the query to the Assistant. Phase 1 opens
        // the AI drawer with the question seeded; inline-streaming the
        // answer into the dropdown is Phase 2 (richer UI, needs
        // multiline rendering + cancellation).
        if (q.charAt(0) === '?') {
            var prompt = q.substring(1).trim();
            out.push({
                group: 'Assistant',
                label: prompt ? t('palette.askAssistantWith', { prompt: prompt })
    : t('palette.askAssistantShort'),
                sublabel: prompt
                    ? t('palette.askAssistant')
                    : t('palette.askHint'),
                icon: svgIcon('spark'),
                onSelect: function () {
                    searchSuggestionsOpen = false;
                    searchQuery = '';
                    aiDrawerOpen = true;
                    try { localStorage.setItem('bowire_ai_drawer_open', '1'); } catch { /* ignore */ }
                    if (prompt && typeof sendChat === 'function') {
                        try { sendChat(prompt); }
                        catch (e) { console.warn('[ai] sendChat failed', e); }
                    }
                    render();
                }
            });
            // ?-prefix returns exclusively the AI lane — the user opted
            // into the AI channel, don't pollute the dropdown with
            // method matches for "how"/"what" prefixes.
            return out;
        }

        // --- Methods (scored, top 8) ---
        var methodMatches = [];
        for (var si = 0; si < services.length; si++) {
            var svc = services[si];
            if (!svc.methods) continue;
            for (var mi = 0; mi < svc.methods.length; mi++) {
                var m = svc.methods[mi];
                var score = _scoreMethodMatch(m, svc, qLower);
                if (score > 0) methodMatches.push({ svc: svc, method: m, score: score });
            }
        }
        methodMatches.sort(function (a, b) { return b.score - a.score; });
        if (methodMatches.length > 8) methodMatches = methodMatches.slice(0, 8);
        for (var mmi = 0; mmi < methodMatches.length; mmi++) {
            (function (mm) {
                var proto = protocols.find(function (p) { return p.id === mm.svc.source; });
                // #156 — flag favorites in the sublabel so the operator
                // sees WHY the row ranks at the top. Star renders as
                // a leading glyph in the sublabel because the existing
                // suggestion shape doesn't have a separate trailing
                // marker slot.
                var fav = false;
                try { fav = (typeof isFavorite === 'function') && isFavorite(mm.svc.name, mm.method.name); }
                catch { /* ignore */ }
                out.push({
                    group: 'Methods',
                    // Label = just the method name. The service goes on
                    // the right as a sublabel — users asked for this so
                    // the scan reads as "method ← service" instead of
                    // duplicating the service name in two places.
                    label: mm.method.name,
                    sublabel: (fav ? '★ ' : '') + mm.svc.name,
                    icon: proto ? proto.icon : null,
                    badge: mm.method.methodType === 'Unary' ? null : (mm.method.methodType || ''),
                    badgeType: (mm.method.methodType || '').toLowerCase(),
                    onSelect: function () {
                        searchSuggestionsOpen = false;
                        searchQuery = '';
                        openTab(mm.svc, mm.method);
                    }
                });
            })(methodMatches[mmi]);
        }

        // --- Apply as name filter ---
        out.push({
            group: 'Filters',
            label: t('palette.applyFilter', { query: q }),
            sublabel: t('palette.filterSub'),
            icon: svgIcon('filter'),
            onSelect: function () {
                setNameFilter(q);
                searchQuery = '';
                searchSuggestionsOpen = false;
                render();
            }
        });

        // #124 — Recordings (by name). Up to 5 matches.
        if (typeof recordingsList !== 'undefined' && Array.isArray(recordingsList)) {
            var recMatches = 0;
            for (var ri = 0; ri < recordingsList.length && recMatches < 5; ri++) {
                (function (rec) {
                    if ((rec.name || '').toLowerCase().indexOf(qLower) === -1) return;
                    recMatches++;
                    var steps = (rec.steps ? rec.steps.length : 0);
                    out.push({
                        group: 'Recordings',
                        label: rec.name,
                        sublabel: steps + ' step' + (steps === 1 ? '' : 's'),
                        icon: svgIcon('filmstrip'),
                        onSelect: function () {
                            recordingManagerSelectedId = rec.id;
                            railMode = 'recordings';
                            try { localStorage.setItem('bowire_rail_mode', 'recordings'); } catch { /* ignore */ }
                            searchSuggestionsOpen = false;
                            searchQuery = '';
                            render();
                        }
                    });
                })(recordingsList[ri]);
            }
        }

        // #124 — Collections (by name). Selecting one promotes the
        // Workspaces rail with the matching collection focused inside
        // the workspace tree's main pane — same place the operator
        // manages collections day-to-day.
        if (typeof collectionsList !== 'undefined' && Array.isArray(collectionsList)) {
            var colMatches = 0;
            for (var ci = 0; ci < collectionsList.length && colMatches < 5; ci++) {
                (function (col) {
                    if ((col.name || '').toLowerCase().indexOf(qLower) === -1) return;
                    colMatches++;
                    var items = Array.isArray(col.items) ? col.items.length : 0;
                    out.push({
                        group: 'Collections',
                        label: col.name,
                        sublabel: items + ' item' + (items === 1 ? '' : 's'),
                        icon: svgIcon('folder'),
                        onSelect: function () {
                            if (typeof collectionManagerSelectedId !== 'undefined') {
                                collectionManagerSelectedId = col.id;
                            }
                            var ws = (typeof activeWorkspace === 'function') ? activeWorkspace() : null;
                            if (ws && typeof workspaceTreeSelection !== 'undefined') {
                                workspacesSelectedId = ws.id;
                                workspaceTreeSelection = { wsId: ws.id, kind: 'collection', value: col.id };
                            }
                            railMode = 'workspaces';
                            try { localStorage.setItem('bowire_rail_mode', 'workspaces'); } catch { /* ignore */ }
                            searchSuggestionsOpen = false;
                            searchQuery = '';
                            render();
                        }
                    });
                })(collectionsList[ci]);
            }
        }

        // #124 — Workspaces (switch active). Substring match on
        // workspace name. The active workspace is skipped so the
        // palette doesn't suggest "switch to the one you're already
        // on". Selecting reloads via switchWorkspace, same as the
        // topbar dropdown.
        if (typeof workspaces !== 'undefined' && Array.isArray(workspaces)) {
            for (var wi = 0; wi < workspaces.length; wi++) {
                (function (ws) {
                    if (ws.id === activeWorkspaceId) return;
                    if ((ws.name || '').toLowerCase().indexOf(qLower) === -1) return;
                    out.push({
                        group: 'Workspaces',
                        label: t('palette.switchTo', { name: ws.name }),
                        sublabel: t('drawer.workspace'),
                        icon: svgIcon('layers'),
                        onSelect: function () {
                            searchSuggestionsOpen = false;
                            searchQuery = '';
                            if (typeof switchWorkspace === 'function') switchWorkspace(ws.id);
                        }
                    });
                })(workspaces[wi]);
            }
        }

        // #124 — Active mocks (by recording name + port).
        if (typeof mocksList !== 'undefined' && Array.isArray(mocksList)) {
            for (var moi = 0; moi < mocksList.length; moi++) {
                (function (mk) {
                    var hay = (mk.recordingName || '') + ' ' + String(mk.port);
                    if (hay.toLowerCase().indexOf(qLower) === -1) return;
                    out.push({
                        group: 'Active mocks',
                        label: mk.recordingName || ('mock-' + mk.port),
                        sublabel: t('palette.port', { port: mk.port }),
                        icon: svgIcon('server'),
                        onSelect: function () {
                            // v2.2 — Mocks rail folded into Intercept ->
                            // Mock servers sub-tab.
                            mockSelectedId = mk.mockId;
                            railMode = 'intercept';
                            try { localStorage.setItem('bowire_rail_mode', 'intercept'); } catch { /* ignore */ }
                            try { localStorage.setItem('bowire_intercept_sub_tab', 'mock-servers'); } catch { /* ignore */ }
                            if (typeof sidebarView !== 'undefined') sidebarView = 'intercept';
                            try { localStorage.setItem('bowire_sidebar_view', 'intercept'); } catch { /* ignore */ }
                            if (typeof interceptSubView !== 'undefined') interceptSubView = 'mock-servers';
                            searchSuggestionsOpen = false;
                            searchQuery = '';
                            render();
                        }
                    });
                })(mocksList[moi]);
            }
        }

        // #124 — Rail-mode jumps. Lets the operator type 'home',
        // 'security', 'bench' etc. to navigate without clicking the
        // rail. Substring match on mode label + id. Collections,
        // Environments, and Recordings dropped — they live inside
        // the Workspaces tree now and have their own palette lanes
        // above (search by entity name), so a "Go to" jump would
        // navigate nowhere visible.
        var railJumps = [
            { id: 'home',         label: t('rail.home'),              icon: 'house' },
            { id: 'discover',     label: t('sidebar.discover'),          icon: 'discover' },
            { id: 'intercept',    label: t('rail.intercept'),         icon: 'trafficLight' },
            { id: 'flows',        label: t('rail.flows'),             icon: 'flow' },
            { id: 'benchmarks',   label: t('rail.benchmarks'),        icon: 'chart' },
            { id: 'security',     label: t('rail.security'),          icon: 'shield' },
            { id: 'workspaces',   label: t('sidebar.ws.title'),        icon: 'layers' },
        ];
        for (var rj = 0; rj < railJumps.length; rj++) {
            (function (mode) {
                if (mode.label.toLowerCase().indexOf(qLower) === -1
                    && mode.id.toLowerCase().indexOf(qLower) === -1) return;
                if (railMode === mode.id) return; // already there
                out.push({
                    group: 'Navigate',
                    label: t('palette.goTo', { mode: mode.label }),
                    sublabel: t('palette.railMode'),
                    icon: svgIcon(mode.icon),
                    onSelect: function () {
                        railMode = mode.id;
                        try { localStorage.setItem('bowire_rail_mode', mode.id); } catch { /* ignore */ }
                        // Mirror the rail-button click handler's
                        // sidebarView sync so the legacy main-pane
                        // routing picks up the right editor.
                        if (mode.id === 'environments') sidebarView = 'environments';
                        else if (mode.id === 'flows') sidebarView = 'flows';
                        else if (mode.id === 'intercept') sidebarView = 'intercept';
                        else if (mode.id === 'discover') sidebarView = 'services';
                        searchSuggestionsOpen = false;
                        searchQuery = '';
                        render();
                    }
                });
            })(railJumps[rj]);
        }

        // --- #252 — Compose entry-points ---
        // Two palette commands mirror the Home tiles: 'Compose new
        // request' (self-contained URL) and 'New from source…' (URL
        // bound to a workspace-managed Source). Match against label +
        // common keywords so 'new', 'compose', 'freeform', 'ad-hoc'
        // all surface them.
        var composeKeys = ['compose', 'new', 'request', 'freeform', 'ad-hoc', 'adhoc'];
        var composeMatch = composeKeys.some(function (k) { return k.indexOf(qLower) === 0 || qLower.indexOf(k) === 0; });
        if (composeMatch || 'compose new request'.indexOf(qLower) >= 0) {
            out.push({
                group: 'New',
                label: t('palette.composeNew'),
                sublabel: t('palette.composeNewSub'),
                icon: svgIcon('plus'),
                onSelect: function () {
                    if (typeof startFreeformRequest === 'function') {
                        startFreeformRequest({ urlMode: 'inline' });
                    }
                    searchSuggestionsOpen = false;
                    searchQuery = '';
                }
            });
        }
        var hasAnySrc = typeof serverUrls !== 'undefined'
            && Array.isArray(serverUrls) && serverUrls.length > 0;
        if (hasAnySrc && (composeMatch || 'new from source'.indexOf(qLower) >= 0 || 'source'.indexOf(qLower) === 0)) {
            out.push({
                group: 'New',
                label: t('palette.newFromSource'),
                sublabel: t('palette.newFromSourceSub'),
                icon: svgIcon('connect'),
                onSelect: function () {
                    if (typeof openNewFromSourceDialog === 'function') {
                        openNewFromSourceDialog();
                    } else if (typeof startFreeformRequest === 'function') {
                        startFreeformRequest({ urlMode: 'source', sourceUrl: serverUrls[0] });
                    }
                    searchSuggestionsOpen = false;
                    searchQuery = '';
                }
            });
        }

        // --- Protocol filter matches ---
        for (var pi = 0; pi < protocols.length; pi++) {
            (function (p) {
                if (!isProtocolEnabled(p.id)) return;
                if (p.name.toLowerCase().indexOf(qLower) === -1
                    && p.id.toLowerCase().indexOf(qLower) === -1) return;
                var count = services.filter(function (s) { return s.source === p.id; })
                    .reduce(function (acc, s) { return acc + (s.methods ? s.methods.length : 0); }, 0);
                if (count === 0) return;
                var already = protocolFilter.has(p.id);
                out.push({
                    group: 'Protocols',
                    label: t(already ? 'palette.removeFilter' : 'palette.filterBy', { name: p.name }),
                    // #688 - one message, two shapes.
                    sublabel: t(count === 1 ? 'palette.methodCountOne' : 'palette.methodCountMany',
                        { count: count }),
                    icon: p.icon,
                    onSelect: function () {
                        if (already) protocolFilter.delete(p.id);
                        else protocolFilter.add(p.id);
                        persistProtocolFilter();
                        refreshSelectedProtocolFromFilter();
                        searchSuggestionsOpen = false;
                        searchQuery = '';
                        render();
                    }
                });
            })(protocols[pi]);
        }

        // --- Environments ---
        var envs = getEnvironments();
        for (var ei = 0; ei < envs.length; ei++) {
            (function (env) {
                if (env.name.toLowerCase().indexOf(qLower) === -1) return;
                out.push({
                    group: 'Environments',
                    label: t('palette.switchEnv', { name: env.name }),
                    sublabel: (Object.keys(env.vars || {}).length) + ' variable'
                        + (Object.keys(env.vars || {}).length === 1 ? '' : 's'),
                    icon: svgIcon('globe'),
                    onSelect: function () {
                        setActiveEnvId(env.id);
                        searchSuggestionsOpen = false;
                        searchQuery = '';
                        render();
                    }
                });
            })(envs[ei]);
        }

        // #124 — Settings tabs. Both 'settings' as a keyword and the
        // tab names (General / Shortcuts / Data / Assistant / Plugins)
        // surface a jump. Selecting deep-links via openSettings(tab).
        var settingsTabs = [
            { id: null,        label: t('settings.openSettings'),            keywords: ['settings', 'preferences', 'options'] },
            { id: 'general',   label: t('palette.settingsGeneral'),       keywords: ['settings general'] },
            { id: 'shortcuts', label: t('palette.settingsShortcuts'),     keywords: ['settings shortcuts', 'keymap', 'bindings'] },
            { id: 'data',      label: t('palette.settingsData'),          keywords: ['settings data', 'reset', 'clear'] },
            { id: 'ai',        label: t('palette.settingsAi'),     keywords: ['settings ai', 'assistant', 'llm'] },
            { id: 'plugins',   label: t('palette.settingsPlugins'),       keywords: ['settings plugins'] },
            // v2.2 Workspace… sub-tree — one deep-link per sub-page so
            // the command palette lands operators on the right surface
            // instead of the pre-expansion "Workspace settings" pointer.
            { id: 'workspace-sources',      label: t('palette.settingsWsSources'),      keywords: ['workspace sources', 'urls', 'servers', 'headers'] },
            { id: 'workspace-environments', label: t('palette.settingsWsEnvs'), keywords: ['workspace environments', 'env', 'variables'] },
            { id: 'workspace-overrides',    label: t('palette.settingsWsOverrides'),    keywords: ['workspace overrides', 'per-workspace'] },
            { id: 'workspace-data',         label: t('palette.settingsWsData'),         keywords: ['workspace data', 'storage', 'clear workspace'] }
        ];
        for (var sti = 0; sti < settingsTabs.length; sti++) {
            (function (cmd) {
                var hay = cmd.label.toLowerCase() + ' ' + cmd.keywords.join(' ');
                if (hay.indexOf(qLower) === -1) return;
                out.push({
                    group: 'Settings',
                    label: cmd.label,
                    sublabel: t('palette.preferences'),
                    icon: svgIcon('settings'),
                    onSelect: function () {
                        searchSuggestionsOpen = false;
                        searchQuery = '';
                        if (typeof openSettings === 'function') openSettings(cmd.id || undefined);
                    }
                });
            })(settingsTabs[sti]);
        }

        // #124 — Help. Opens the Help drawer, plus surfaces specific
        // help topics matched against the loaded topic catalogue.
        if (('help'.indexOf(qLower) !== -1) || ('docs'.indexOf(qLower) !== -1)) {
            out.push({
                group: 'Help',
                label: t('palette.openHelp'),
                sublabel: t('palette.helpSub'),
                icon: svgIcon('help'),
                onSelect: function () {
                    searchSuggestionsOpen = false;
                    searchQuery = '';
                    if (typeof helpOpenDrawer === 'function') helpOpenDrawer();
                    else render();
                }
            });
        }
        if (typeof helpTopics !== 'undefined' && Array.isArray(helpTopics)) {
            var topicMatches = 0;
            for (var hi = 0; hi < helpTopics.length && topicMatches < 5; hi++) {
                (function (cmd) {
                    var hay = ((cmd.title || '') + ' ' + (cmd.id || '')).toLowerCase();
                    if (hay.indexOf(qLower) === -1) return;
                    topicMatches++;
                    out.push({
                        group: 'Help',
                        label: cmd.title || cmd.id,
                        sublabel: t('palette.helpTopic'),
                        icon: svgIcon('help'),
                        onSelect: function () {
                            searchSuggestionsOpen = false;
                            searchQuery = '';
                            if (typeof helpOpenDrawer === 'function') helpOpenDrawer(cmd.id);
                            else render();
                        }
                    });
                })(helpTopics[hi]);
            }
        }

        // #124 — Workbench commands. Static built-ins plus a window-
        // scoped extension hook so plugins can register their own
        // entries via window.bowireRegisterPaletteCommand(...). Each
        // command has { id, label, sublabel?, icon?, keywords?,
        // when?, run }. when() returns false to suppress (e.g. "Stop
        // all mocks" only when there are mocks running).
        var builtinCommands = [
            { id: 'cmd:start-recording', label: t('sidebar.recordings.start'),     icon: 'recording',
              keywords: 'record start capture',
              when: function () { return typeof startRecording === 'function'; },
              run: function () {
                  if (typeof startRecording === 'function') startRecording();
                  railMode = 'discover';
                  try { localStorage.setItem('bowire_rail_mode', 'discover'); } catch { /* ignore */ }
              } },
            { id: 'cmd:stop-all-mocks', label: t('palette.stopAllMocks'),       icon: 'stop',
              keywords: 'mock stop disable',
              when: function () { return typeof mocksList !== 'undefined' && Array.isArray(mocksList) && mocksList.length > 0; },
              run: function () {
                  if (typeof stopAllMocks === 'function') stopAllMocks();
                  else if (typeof mocksList !== 'undefined') mocksList.forEach(function (m) {
                      if (typeof stopMock === 'function') stopMock(m.mockId);
                  });
              } },
            { id: 'cmd:toggle-console', label: t('palette.toggleConsole'), icon: 'clock',
              keywords: 'console log activity terminal',
              run: function () { if (typeof toggleConsole === 'function') toggleConsole(); } },
            { id: 'cmd:toggle-tests',   label: t('palette.toggleTests'),  icon: 'beaker',
              keywords: 'tests assertions',
              run: function () {
                  if (typeof testsDrawerOpen !== 'undefined') {
                      testsDrawerOpen = !testsDrawerOpen;
                      try { localStorage.setItem('bowire_tests_drawer_open', testsDrawerOpen ? '1' : '0'); }
                      catch { /* ignore */ }
                  }
              } },
            { id: 'cmd:toggle-assistant', label: t('palette.toggleAssistant'), icon: 'bot',
              keywords: 'assistant ai chat',
              run: function () {
                  aiDrawerOpen = !aiDrawerOpen;
                  try { localStorage.setItem('bowire_ai_drawer_open', aiDrawerOpen ? '1' : '0'); }
                  catch { /* ignore */ }
              } },
            { id: 'cmd:toggle-sidebar',  label: t('palette.toggleSidebar'),      icon: 'sidebar',
              keywords: 'sidebar collapse expand',
              run: function () {
                  if (typeof toggleSidebarCollapsed === 'function') toggleSidebarCollapsed();
              } },
            { id: 'cmd:open-shortcuts',  label: t('palette.showShortcuts'), icon: 'list',
              keywords: 'shortcuts cheatsheet keybindings',
              run: function () { if (typeof shortcutSheetOpen !== 'undefined') shortcutSheetOpen = true; } },
            { id: 'cmd:reset-hints',     label: t('palette.resetHints'), icon: 'info',
              keywords: 'hint banner notification reset clear',
              when: function () {
                  return typeof listDismissedHints === 'function' && listDismissedHints().length > 0;
              },
              run: function () {
                  if (typeof resetAllDismissedHints === 'function') resetAllDismissedHints();
              } }
        ];
        var pluginCommands = (typeof window !== 'undefined' && Array.isArray(window.__bowirePaletteCommands))
            ? window.__bowirePaletteCommands : [];
        var allCommands = builtinCommands.concat(pluginCommands);
        for (var cmi = 0; cmi < allCommands.length; cmi++) {
            (function (cmd) {
                if (typeof cmd.when === 'function') {
                    try { if (!cmd.when()) return; } catch { return; }
                }
                var hay = ((cmd.label || '') + ' ' + (cmd.keywords || '')).toLowerCase();
                if (hay.indexOf(qLower) === -1) return;
                out.push({
                    group: 'Commands',
                    label: cmd.label,
                    sublabel: cmd.sublabel || 'Workbench command',
                    icon: typeof cmd.icon === 'string'
                        ? svgIcon(cmd.icon) : (cmd.icon || svgIcon('lightning')),
                    onSelect: function () {
                        searchSuggestionsOpen = false;
                        searchQuery = '';
                        try { cmd.run(); }
                        catch (e) { console.warn('[palette] command failed', cmd.id, e); }
                        if (typeof render === 'function') render();
                    }
                });
            })(allCommands[cmi]);
        }

        return out;
    }

    // ---- Environments UI ----

    function renderEnvSelector() {
        var bar = el('div', { id: 'bowire-sidebar-env-bar', className: 'bowire-env-bar' });

        var envs = getEnvironments();
        var activeId = getActiveEnvId();
        var activeEnv = envs.find(function (e) { return e.id === activeId; });
        var activeColor = safeColor(activeEnv && activeEnv.color, 'var(--bowire-text-tertiary)');
        var envBtnWrapper = el('div', { className: 'bowire-env-dropdown-wrapper' });

        // Lucide 'globe' filled with the env's chosen colour. The full
        // outer circle takes the colour as both stroke + fill, so the
        // glyph reads as a coloured planet at a glance; the meridian
        // + horizon lines render on top in currentColor so the
        // latitude / longitude marks remain visible (and adapt to
        // theme + hover state). When no env is active the fill falls
        // back to tertiary text so the chip reads as "empty / pick".
        function _envGlyph(color) {
            // Outer circle: filled with the env's colour, outline drawn
            // in currentColor so the planet still reads as a globe (with
            // a visible silhouette) instead of a flat coloured disc.
            // Meridian + horizon also currentColor → all three "globe
            // lines" share the same stroke and pop against the fill.
            return '<svg viewBox="0 0 24 24" stroke="currentColor" stroke-width="2" width="14" height="14">'
                + '<circle cx="12" cy="12" r="10" fill="' + safeColor(color, 'currentColor') + '"/>'
                + '<line x1="2" y1="12" x2="22" y2="12" fill="none"/>'
                + '<path d="M12 2a15.3 15.3 0 014 10 15.3 15.3 0 01-4 10 15.3 15.3 0 01-4-10 15.3 15.3 0 014-10z" fill="none"/>'
                + '</svg>';
        }

        // Environments are workspace-scoped (#A). Without an active
        // workspace the env chip should NOT advertise 'Workspace
        // defaults' (which doesn't exist) and shouldn't open a picker.
        // Render as a non-clickable, greyed-out label saying 'No
        // workspace'. Same gate-spirit as the env-create disable in
        // the dropdown action below.
        //
        // The onClick handler RE-READS activeWorkspaceId at click time
        // — morphdom preserves this trigger button across renders, so
        // capturing the render-time flag in the closure leaves the
        // gate stuck on its first-render value (e.g. after 0→1
        // workspace transition the button gets re-rendered with the
        // 'enabled' class but the closure still holds noWorkspaceActive
        // = true, so click does nothing). See feedback-morphdom-stale-
        // handler-pitfall.
        var noWorkspaceActive = !activeWorkspaceId;

        var envBtn = el('button', {
            id: 'bowire-env-dropdown-btn',
            className: 'bowire-env-dropdown-btn'
                + (noWorkspaceActive ? ' bowire-env-dropdown-btn-disabled' : ''),
            title: noWorkspaceActive
                ? t('main.env.needWorkspace')
                : t('main.env.activeSwitch'),
            'aria-disabled': noWorkspaceActive ? 'true' : null,
            onClick: function (e) {
                e.stopPropagation();
                // Re-read at click time, NOT the closure-captured
                // render-time value.
                if (!activeWorkspaceId) return;
                // Close the workspace dropdown if it's open. They
                // sit next to each other in the topbar and only one
                // should ever be visible at a time.
                if (workspaceMenuOpen) {
                    workspaceMenuOpen = false;
                    render();
                }
                var existing = envBtnWrapper.querySelector('.bowire-env-dropdown-menu');
                if (existing) { existing.remove(); return; }
                // Re-read every piece of state at click time. morphdom
                // can preserve the trigger button across renders; its old
                // onClick closure would otherwise capture the previous
                // render's `activeId` / `envs` and the freshly-opened
                // dropdown would build with stale data — check ends up on
                // the wrong row, list misses newly-created envs, etc.
                // See feedback-morphdom-stale-handler-pitfall for the
                // general recipe.
                var envs = getEnvironments();
                var activeId = getActiveEnvId();
                var menu = el('div', { className: 'bowire-env-dropdown-menu' });

                function _envRow(env, isActive, label, color, onPick) {
                    var tools = el('div', { className: 'bowire-env-dropdown-item-tools' },
                        el('span', {
                            className: 'bowire-env-dropdown-item-check' + (isActive ? ' is-active' : ''),
                            textContent: '✓',
                            'aria-hidden': isActive ? 'false' : 'true'
                        })
                    );
                    // #49 — an environment the host declared is not this
                    // person's to rename or delete: the server strips it back
                    // out on save, so offering the controls would mean an edit
                    // that silently vanishes. That is exactly the failure this
                    // feature exists to avoid, so the row says whose it is
                    // instead of pretending.
                    if (env && !env.provisioned) {
                        // Per-row pencil → bowirePrompt rename, persisted
                        // via updateEnvironment. Mirrors the workspace
                        // dropdown's pencil affordance — pencil first
                        // because rename is the most common per-row tweak.
                        tools.appendChild(el('button', {
                            type: 'button',
                            className: 'bowire-env-dropdown-item-rename',
                            title: t('sidebar.envs.rename'),
                            'aria-label': t('sidebar.envs.rename'),
                            innerHTML: svgIcon('pencil'),
                            onClick: function (ev) {
                                ev.stopPropagation();
                                var envId = env.id;
                                var oldName = env.name || '';
                                menu.remove();
                                bowirePrompt(t('sidebar.envs.rename'), {
                                    title: t('sidebar.renameShort'),
                                    defaultValue: oldName,
                                    confirmText: t('sidebar.renameShort'),
                                    validator: function (val) {
                                        var trimmed = String(val || '').trim();
                                        if (!trimmed) return t('common.nameRequired');
                                        if (trimmed.toLowerCase() === String(oldName || '').trim().toLowerCase()) return null;
                                        if (typeof _isEnvironmentNameTaken === 'function'
                                            && _isEnvironmentNameTaken(trimmed, envId)) {
                                            if (typeof toast === 'function') {
                                                toast(t('env.nameTaken', { name: trimmed }), 'error');
                                            }
                                            return t('common.duplicate');
                                        }
                                        return null;
                                    }
                                }).then(function (renamed) {
                                    if (renamed) {
                                        if (typeof updateEnvironment === 'function') {
                                            updateEnvironment(envId, { name: renamed });
                                        }
                                        render();
                                    }
                                });
                            }
                        }));
                        // Per-row gear → jump straight to the env's editor
                        // in the Workspaces rail (mirrors the workspace
                        // chip's per-row "edit settings" affordance).
                        tools.appendChild(el('button', {
                            type: 'button',
                            className: 'bowire-env-dropdown-item-edit',
                            title: t('env.edit'),
                            'aria-label': t('env.edit'),
                            innerHTML: svgIcon('settings'),
                            onClick: function (ev) {
                                ev.stopPropagation();
                                menu.remove();
                                if (typeof envSidebarSelectedId !== 'undefined') {
                                    envSidebarSelectedId = env.id;
                                }
                                workspacesSelectedId = activeWorkspaceId;
                                workspaceTreeSelection = { wsId: activeWorkspaceId, kind: 'env', value: env.id };
                                railMode = 'workspaces';
                                try { localStorage.setItem('bowire_rail_mode', 'workspaces'); }
                                catch { /* ignore */ }
                                render();
                            }
                        }));
                        // Per-row trash. Mirrors the workspace dropdown
                        // pattern — delete is one hover away on every row.
                        tools.appendChild(el('button', {
                            type: 'button',
                            className: 'bowire-env-dropdown-item-trash',
                            title: t('sidebar.envs.deleteHeading'),
                            'aria-label': t('sidebar.envs.deleteHeading'),
                            innerHTML: svgIcon('trash'),
                            onClick: function (ev) {
                                ev.stopPropagation();
                                var envId = env.id;
                                var envName = env.name || '(unnamed)';
                                menu.remove();
                                bowireConfirm(
                                    t('main.env.deleteConfirm', { name: envName }),
                                    function () {
                                        if (typeof deleteEnvironment === 'function') deleteEnvironment(envId);
                                        render();
                                    },
                                    { title: t('sidebar.envs.deleteHeading'), confirmText: t('common.delete'), danger: true }
                                );
                            }
                        }));
                    }
                    return el('div', {
                        className: 'bowire-env-dropdown-item' + (isActive ? ' active' : ''),
                        onClick: onPick
                    },
                        el('span', {
                            className: 'bowire-env-dropdown-item-glyph',
                            innerHTML: _envGlyph(color)
                        }),
                        el('span', { className: 'bowire-env-dropdown-item-name', textContent: label }),
                        env && env.provisioned
                            ? el('span', {
                                className: 'bowire-env-dropdown-item-meta',
                                textContent: t('env.fromHost'),
                                title: t('env.fromHostTitle')
                            })
                            : null,
                        tools
                    );
                }

                // Renamed from "No environment" — the empty-env state
                // doesn't disable variables, it just turns off the env
                // override layer. Globals + workspace defaults still
                // resolve (see getMergedVars in history-env.js). The
                // label reflects what's actually active.
                menu.appendChild(_envRow(null, !activeId, t('topbar.workspaceDefaults'),
                    'var(--bowire-text-tertiary)',
                    function () { setActiveEnvId(''); menu.remove(); render(); }
                ));
                for (var di = 0; di < envs.length; di++) {
                    (function (env) {
                        menu.appendChild(_envRow(env, env.id === activeId, env.name,
                            safeColor(env.color, 'var(--bowire-accent)'),
                            function () { setActiveEnvId(env.id); menu.remove(); render(); }
                        ));
                    })(envs[di]);
                }

                menu.appendChild(el('div', { className: 'bowire-env-dropdown-divider' }));
                // Environments are workspace-scoped (#A — self-
                // contained workspaces). Without an active workspace
                // there's no bucket to create the env in. Disable the
                // 'New environment…' action + show a hint instead of
                // landing the operator on a dialog that can't persist
                // the result.
                var canCreateEnv = !!activeWorkspaceId;
                menu.appendChild(el('div', {
                    className: 'bowire-env-dropdown-item bowire-env-dropdown-item-action'
                        + (canCreateEnv ? '' : ' bowire-env-dropdown-item-disabled'),
                    title: canCreateEnv
                        ? t('main.env.createInActive')
                        : t('main.env.needWorkspace'),
                    'aria-disabled': canCreateEnv ? null : 'true',
                    onClick: canCreateEnv ? function () {
                        menu.remove();
                        if (typeof openCreateEnvironmentDialog !== 'function') return;
                        openCreateEnvironmentDialog(function (env) {
                            if (typeof envSidebarSelectedId !== 'undefined') {
                                envSidebarSelectedId = env.id;
                            }
                            if (typeof setActiveEnvId === 'function') setActiveEnvId(env.id);
                            // Jump operator straight into the new env's editor
                            // so editing the variables happens in one flow.
                            workspacesSelectedId = activeWorkspaceId;
                            workspaceTreeSelection = { wsId: activeWorkspaceId, kind: 'env', value: env.id };
                            railMode = 'workspaces';
                            try { localStorage.setItem('bowire_rail_mode', 'workspaces'); }
                            catch { /* ignore */ }
                            render();
                        });
                    } : function (e) { e.stopPropagation(); }
                },
                    el('span', { className: 'bowire-env-dropdown-item-icon', textContent: '+' }),
                    el('span', { textContent: canCreateEnv
                        ? t('sidebar.envs.new')
                        : t('main.env.newNeedsWs') })
                ));

                envBtnWrapper.appendChild(menu);
                setTimeout(function () {
                    document.addEventListener('click', function h() { menu.remove(); document.removeEventListener('click', h); }, { once: true });
                }, 0);
            }
        },
            el('span', {
                className: 'bowire-env-btn-glyph',
                innerHTML: _envGlyph(activeColor)
            }),
            el('span', { className: 'bowire-env-btn-text', textContent: noWorkspaceActive
                ? t('topbar.noWorkspace')
                : (activeEnv ? activeEnv.name : t('topbar.workspaceDefaults')) }),
            noWorkspaceActive
                ? null
                : el('span', { className: 'bowire-env-btn-chevron', innerHTML: svgIcon('chevronDown') })
        );
        envBtnWrapper.appendChild(envBtn);
        bar.appendChild(envBtnWrapper);

        // Lock indicator when active env has an auth helper configured
        if (activeEnvHasAuth()) {
            var authLabel = (function () {
                var a = activeEnv && activeEnv.auth;
                if (!a) return 'Auth';  // i18n-exempt: the name of an authentication scheme
                if (a.type === 'bearer') return 'Bearer';  // i18n-exempt: the name of an authentication scheme
                if (a.type === 'basic')  return 'Basic';  // i18n-exempt: the name of an authentication scheme
                if (a.type === 'apikey') return 'API Key';  // i18n-exempt: the name of an authentication scheme
                if (a.type === 'negotiate') return 'Negotiate';  // i18n-exempt: the name of an authentication scheme
                if (a.type === 'ntlm') return 'NTLM';  // i18n-exempt: the name of an authentication scheme
                if (a.type === 'digest') return 'Digest';  // i18n-exempt: the name of an authentication scheme
                return 'Auth';  // i18n-exempt: the name of an authentication scheme
            })();
            bar.appendChild(el('span', {
                className: 'bowire-env-auth-badge',
                title: t('env.authBadgeTitle', { scheme: authLabel }),
                innerHTML: svgIcon('lock')
            }));
        }

        // Old env settings gear button removed — environments have
        // their own sidebar tab now, and settings live in the global
        // Settings dialog.

        // Suppress unused-var lint
        void activeEnv;
        return bar;
    }


    // renderEnvManager removed — environment editing now lives
    // inline in the main pane (renderEnvironmentEditor in render-main.js).
    // The function stub remains so any stale call sites don't crash.
    function renderEnvManager() {
        var existing = $('.bowire-env-modal-overlay');
        if (existing) existing.remove();
    }

    // ---- Environment Diff ----
    // The compare dropdown lives at the top of the variable editor when
    // an env is selected. Picking a target env flips the right panel to
    // a diff table; picking "(none)" returns to the editor view.
    function renderEnvCompareDropdown(currentEnv, allEnvs) {
        var bar = el('div', { className: 'bowire-env-compare-bar' });
        bar.appendChild(el('span', {
            className: 'bowire-env-compare-label',
            textContent: t('env.compareWith')
        }));
        var select = el('select', {
            id: 'bowire-env-compare-select',
            className: 'bowire-env-compare-select',
            onChange: function (e) {
                var val = e.target.value;
                envManagerDiffTargetId = val || null;
                // renderEnvManager is a no-op stub since the env editor
                // moved inline (renderEnvironmentEditor in render-main.js)
                // — call the global render() so the diff body actually
                // re-renders when the user picks a compare-target.
                render();
            }
        });
        select.appendChild(el('option', { value: '', textContent: t('env.compareNone') }));
        for (var i = 0; i < allEnvs.length; i++) {
            var opt = allEnvs[i];
            if (opt.id === currentEnv.id) continue;
            var optEl = el('option', { value: opt.id, textContent: opt.name });
            if (opt.id === envManagerDiffTargetId) optEl.selected = true;
            select.appendChild(optEl);
        }
        bar.appendChild(select);
        return bar;
    }

    // Builds the diff table itself. Each row is one variable name that
    // appears in either env, classified as equal / changed / only-in-A
    // / only-in-B. Globals are folded in so the user sees the effective
    // value at request time, not just what's per-env. The diff sorts
    // alphabetically because there's no meaningful order across envs.
    function renderEnvDiffPane(envA, envB, allEnvs) {
        var pane = el('div', { className: 'bowire-env-diff-pane' });
        pane.appendChild(renderEnvCompareDropdown(envA, allEnvs));

        if (!envB) {
            pane.appendChild(el('div', { className: 'bowire-env-diff-empty',
                textContent: t('env.comparePick') }));
            return pane;
        }

        var globals = getGlobalVars();
        // Effective vars = globals overridden by per-env vars, mirroring
        // getMergedVars() behaviour at request time.
        function effective(env) {
            var out = {};
            for (var k in globals) if (Object.prototype.hasOwnProperty.call(globals, k)) out[k] = globals[k];
            var ev = env.vars || {};
            for (var k2 in ev) if (Object.prototype.hasOwnProperty.call(ev, k2)) out[k2] = ev[k2];
            return out;
        }
        var aVars = effective(envA);
        var bVars = effective(envB);

        var keySet = {};
        for (var k1 in aVars) keySet[k1] = true;
        for (var k2 in bVars) keySet[k2] = true;
        var allKeys = Object.keys(keySet).sort();

        var summary = { equal: 0, changed: 0, onlyA: 0, onlyB: 0 };
        var rows = allKeys.map(function (key) {
            var inA = Object.prototype.hasOwnProperty.call(aVars, key);
            var inB = Object.prototype.hasOwnProperty.call(bVars, key);
            var aVal = inA ? String(aVars[key]) : '';
            var bVal = inB ? String(bVars[key]) : '';
            var status;
            if (inA && inB) {
                if (aVal === bVal) { status = 'equal'; summary.equal++; }
                else { status = 'changed'; summary.changed++; }
            } else if (inA) {
                status = 'only-a'; summary.onlyA++;
            } else {
                status = 'only-b'; summary.onlyB++;
            }
            return { key: key, aVal: aVal, bVal: bVal, status: status };
        });

        // Header summary line — quick scan of how the envs relate.
        pane.appendChild(el('div', { className: 'bowire-env-diff-summary' },
            el('span', { className: 'bowire-env-diff-summary-title',
                textContent: envA.name + ' vs ' + envB.name }),
            el('span', { className: 'bowire-env-diff-chip equal',
                textContent: t('env.diffEqual', { count: summary.equal }) }),
            el('span', { className: 'bowire-env-diff-chip changed',
                textContent: t('env.diffChanged', { count: summary.changed }) }),
            el('span', { className: 'bowire-env-diff-chip only-a',
                textContent: t('env.diffOnlyIn',
                    { count: summary.onlyA, env: envA.name }) }),
            el('span', { className: 'bowire-env-diff-chip only-b',
                textContent: t('env.diffOnlyIn',
                    { count: summary.onlyB, env: envB.name }) })
        ));

        if (rows.length === 0) {
            pane.appendChild(el('div', { className: 'bowire-env-diff-empty',
                textContent: t('env.compareBothEmpty') }));
            return pane;
        }

        var table = el('table', { className: 'bowire-env-diff-table' });
        var thead = el('thead');
        thead.appendChild(el('tr', {},
            el('th', { textContent: t('env.variable') }),
            el('th', { textContent: envA.name }),
            el('th', { textContent: envB.name })
        ));
        table.appendChild(thead);
        var tbody = el('tbody');
        for (var i = 0; i < rows.length; i++) {
            var r = rows[i];
            tbody.appendChild(el('tr', { className: 'bowire-env-diff-row ' + r.status },
                el('td', { className: 'bowire-env-diff-key', textContent: r.key }),
                el('td', { className: 'bowire-env-diff-val', textContent: r.aVal }),
                el('td', { className: 'bowire-env-diff-val', textContent: r.bVal })
            ));
        }
        table.appendChild(tbody);
        pane.appendChild(table);
        return pane;
    }

    // ---- Auth Section (per-environment) ----
    // Type dropdown + dynamic config fields. Auth is stored on the env as
    // { type: 'none'|'bearer'|'basic'|'apikey', ...config }. Substitution
    // happens at request time, so users can store secrets as variables and
    // reference them as ${token}, ${apiKey}, etc.

    // #679 - which challenge-response schemes the server can use (Windows-
    // integrated needs a Windows host). Fetched once; until it answers, the
    // scheme is offered, and the server refuses it with the same reason.
    var httpAuthCapabilities = null;
    var httpAuthCapabilitiesLoading = false;
    function loadHttpAuthCapabilities() {
        if (httpAuthCapabilities || httpAuthCapabilitiesLoading) return;
        httpAuthCapabilitiesLoading = true;
        fetch(config.prefix + '/api/auth/capabilities')
            .then(function (r) { return r.ok ? r.json() : null; })
            .catch(function () { return null; })
            .then(function (data) {
                httpAuthCapabilities = (data && data.schemes) || [];
                httpAuthCapabilitiesLoading = false;
                if (typeof renderEnvManager === 'function') renderEnvManager();
            });
    }
    function _httpAuthCapability(id) {
        return (httpAuthCapabilities || []).find(function (c) { return c.id === id; });
    }
    function httpAuthCapabilityAvailable(id) {
        var c = _httpAuthCapability(id);
        return !httpAuthCapabilities || !c || c.available;
    }
    function httpAuthCapabilityReason(id) {
        var c = _httpAuthCapability(id);
        return c && !c.available ? t('auth.notAvailableHere', { reason: c.reason || '' }) : '';
    }

    function renderAuthSection(getAuth, setAuth) {
        var section = el('div', { className: 'bowire-auth-section' });

        section.appendChild(el('div', { className: 'bowire-auth-header' },
            el('span', { innerHTML: svgIcon('lock'), className: 'bowire-auth-icon' }),
            el('span', { className: 'bowire-auth-title', textContent: t('auth.title') })
        ));

        var auth = getAuth() || { type: 'none' };

        // Type dropdown
        var typeRow = el('div', { className: 'bowire-auth-row' });
        typeRow.appendChild(el('label', { className: 'bowire-auth-label', textContent: t('auth.type') }));
        var typeSelect = el('select', {
            className: 'bowire-auth-select',
            onChange: function (e) {
                var nextType = e.target.value;
                // Reset config to defaults for the new type
                var next = { type: nextType };
                if (nextType === 'bearer') next.token = '';
                else if (nextType === 'basic') { next.username = ''; next.password = ''; }
                else if (nextType === 'apikey') { next.key = '', next.value = ''; }
                else if (nextType === 'jwt') {
                    next.algorithm = 'HS256';
                    next.header = '{\n  "alg": "HS256",\n  "typ": "JWT"\n}';
                    next.payload = '{\n  "sub": "user123",\n  "iat": ${now},\n  "exp": ${now+3600}\n}';
                    next.secret = '';
                }
                else if (nextType === 'oauth2_cc') {
                    next.tokenUrl = '';
                    next.clientId = '';
                    next.clientSecret = '';
                    next.scope = '';
                    next.audience = '';
                    clearOauthTokenCache();
                }
                else if (nextType === 'custom_token') {
                    next.tokenUrl = '';
                    next.tokenMethod = 'POST';
                    next.tokenContentType = 'application/json';
                    next.tokenBody = '{\n  "username": "${user}",\n  "password": "${password}"\n}';
                    next.tokenHeaders = '';
                    next.tokenJsonPath = 'token';
                    next.expiresInJsonPath = 'expiresIn';
                    next.tokenPrefix = 'Bearer ';
                    clearCustomTokenCache();
                }
                else if (nextType === 'aws_sigv4') {
                    next.accessKey = '';
                    next.secretKey = '';
                    next.region = 'us-east-1';
                    next.service = 'execute-api';
                    next.sessionToken = '';
                }
                else if (nextType === 'oauth2_ac') {
                    next.authorizationUrl = '';
                    next.tokenUrl = '';
                    next.clientId = '';
                    next.clientSecret = '';
                    next.scope = '';
                    clearOauth2AcTokenCacheForEnv(getActiveEnvId());
                }
                else if (nextType === 'mtls') {
                    next.certificate = '';
                    next.privateKey = '';
                    next.passphrase = '';
                    next.caCertificate = '';
                    next.allowSelfSigned = false;
                }
                setAuth(next);
                renderEnvManager();
                render(); // refresh sidebar lock indicator
            }
        });
        var types = [
            { value: 'none', label: t('auth.none') },
            { value: 'bearer', label: 'Bearer Token' },  // i18n-exempt: the name of an authentication scheme; somebody searching for one searches for that name
            { value: 'session', label: t('auth.session') },
            { value: 'basic', label: 'Basic Auth' },  // i18n-exempt: the name of an authentication scheme; somebody searching for one searches for that name
            { value: 'apikey', label: 'API Key' },  // i18n-exempt: the name of an authentication scheme; somebody searching for one searches for that name
            { value: 'jwt', label: 'JWT (HMAC / RSA / ECDSA)' },  // i18n-exempt: the name of an authentication scheme; somebody searching for one searches for that name
            { value: 'oauth2_cc', label: t('auth.oauthCc') },
            { value: 'oauth2_ac', label: t('auth.oauthAc') },
            { value: 'custom_token', label: t('auth.customToken') },
            { value: 'aws_sigv4', label: t('auth.awsSigv4') },
            { value: 'mtls', label: t('auth.mtls') },
            // #679 - challenge-response schemes. Windows-integrated only where
            // the host can use it; elsewhere the note below says why not.
            { value: 'negotiate', label: t('auth.negotiate'), capability: 'negotiate' },
            { value: 'ntlm', label: 'NTLM' },  // i18n-exempt: the name of an authentication scheme
            { value: 'digest', label: 'Digest' }  // i18n-exempt: the name of an authentication scheme
        ];
        loadHttpAuthCapabilities();
        types = types.filter(function (tp) {
            return !tp.capability || httpAuthCapabilityAvailable(tp.capability) || auth.type === tp.value;
        });
        for (var ti = 0; ti < types.length; ti++) {
            var opt = el('option', { value: types[ti].value, textContent: types[ti].label });
            if (auth.type === types[ti].value) opt.setAttribute('selected', 'selected');
            typeSelect.appendChild(opt);
        }
        typeRow.appendChild(typeSelect);
        section.appendChild(typeRow);

        // Type-specific config inputs
        if (auth.type === 'bearer') {
            section.appendChild(renderAuthField(t('rbAuth.token'), 'bowire-auth-token', auth.token || '',
                t('rbAuth.ph.bearerToken'), 'password',
                function (v) { setAuth(Object.assign({}, getAuth(), { type: 'bearer', token: v })); }));
        } else if (auth.type === 'session') {
            // #32 — zero-config mode. The workbench's own login token
            // (when an OIDC / SSO provider is active and exposes its
            // access token) flows through to the target as a Bearer
            // header on every invoke. No fields to fill in.
            section.appendChild(el('p', {
                className: 'bowire-auth-session-note',
                textContent: t('auth.sessionHint')
            }));
        } else if (auth.type === 'basic') {
            section.appendChild(renderAuthField(t('rbAuth.username'), 'bowire-auth-username', auth.username || '',
                t('rbAuth.ph.username'), 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { type: 'basic', username: v })); }));
            section.appendChild(renderAuthField(t('rbAuth.password'), 'bowire-auth-password', auth.password || '',
                t('rbAuth.ph.password'), 'password',
                function (v) { setAuth(Object.assign({}, getAuth(), { type: 'basic', password: v })); }));
        } else if (auth.type === 'negotiate') {
            section.appendChild(el('p', { className: 'bowire-auth-session-note', textContent: t('auth.negotiateHint') }));
            if (!httpAuthCapabilityAvailable('negotiate')) {
                section.appendChild(el('p', { className: 'bowire-auth-session-note', textContent: httpAuthCapabilityReason('negotiate') }));
            }
        } else if (auth.type === 'ntlm' || auth.type === 'digest') {
            var httpType = auth.type;
            if (httpType === 'ntlm') {
                section.appendChild(renderAuthField(t('auth.domain'), 'bowire-auth-domain', auth.domain || '',
                    t('rbAuth.ph.domain'), 'text',
                    function (v) { setAuth(Object.assign({}, getAuth(), { type: httpType, domain: v })); }));
            }
            section.appendChild(renderAuthField(t('rbAuth.username'), 'bowire-auth-username', auth.username || '',
                t('rbAuth.ph.username'), 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { type: httpType, username: v })); }));
            section.appendChild(renderAuthField(t('rbAuth.password'), 'bowire-auth-password', auth.password || '',
                t('rbAuth.ph.passwordOrSecret'), 'password',
                function (v) { setAuth(Object.assign({}, getAuth(), { type: httpType, password: v })); }));
            section.appendChild(el('p', { className: 'bowire-auth-session-note',
                textContent: t(httpType === 'ntlm' ? 'auth.ntlmHint' : 'auth.digestHint') }));
        } else if (auth.type === 'apikey') {
            // Location toggle — header (default) vs query string. Some
            // services (legacy REST APIs, public APIs that want a clickable
            // URL) expect the key in the URL instead of an HTTP header.
            var locRow = el('div', { className: 'bowire-auth-row' });
            locRow.appendChild(el('label', { className: 'bowire-auth-label', textContent: t('auth.location') }));
            var locSel = el('select', {
                className: 'bowire-auth-select',
                onChange: function (e) {
                    setAuth(Object.assign({}, getAuth(), { location: e.target.value }));
                }
            });
            [
                { value: 'header', label: t('rb.tab.header') },
                { value: 'query', label: t('auth.queryString') }
            ].forEach(function (loc) {
                var o = el('option', { value: loc.value, textContent: loc.label });
                if ((auth.location || 'header') === loc.value) o.setAttribute('selected', 'selected');
                locSel.appendChild(o);
            });
            locRow.appendChild(locSel);
            section.appendChild(locRow);

            var keyLabel = (auth.location === 'query') ? t('rbAuth.queryParamName') : t('rbAuth.headerName');
            var keyPlaceholder = (auth.location === 'query') ? 'e.g. api_key' : 'e.g. X-Api-Key';  // i18n-exempt: example parameter and header names
            section.appendChild(renderAuthField(keyLabel, 'bowire-auth-key', auth.key || '',
                keyPlaceholder, 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { type: 'apikey', key: v })); }));
            section.appendChild(renderAuthField(t('rb.kv.value'), 'bowire-auth-value', auth.value || '',
                t('rbAuth.ph.apiKeyValue'), 'password',
                function (v) { setAuth(Object.assign({}, getAuth(), { type: 'apikey', value: v })); }));
        } else if (auth.type === 'jwt') {
            // Algorithm dropdown — HMAC, RSA, and ECDSA all in one list.
            // The asymmetric algorithms switch the secret field to a PEM
            // textarea below.
            var algRow = el('div', { className: 'bowire-auth-row' });
            algRow.appendChild(el('label', { className: 'bowire-auth-label', textContent: t('auth.algorithm') }));
            var algSel = el('select', {
                className: 'bowire-auth-select',
                onChange: function (e) {
                    setAuth(Object.assign({}, getAuth(), { algorithm: e.target.value }));
                    // Same renderEnvManager-stub story as the compare-
                    // dropdown above: the env editor moved inline, the
                    // helper is now a no-op, full render() is required
                    // to actually re-paint the secret-label / textarea.
                    render();
                }
            });
            var jwtAlgGroups = [
                { label: t('auth.hmac'), algs: ['HS256', 'HS384', 'HS512'] },
                { label: t('auth.rsa'), algs: ['RS256', 'RS384', 'RS512'] },
                { label: t('auth.ecdsa'), algs: ['ES256', 'ES384', 'ES512'] }
            ];
            for (var jg = 0; jg < jwtAlgGroups.length; jg++) {
                var grp = el('optgroup', { label: jwtAlgGroups[jg].label });
                for (var ja = 0; ja < jwtAlgGroups[jg].algs.length; ja++) {
                    var aName = jwtAlgGroups[jg].algs[ja];
                    var o = el('option', { value: aName, textContent: aName });
                    if ((auth.algorithm || 'HS256') === aName) o.setAttribute('selected', 'selected');
                    grp.appendChild(o);
                }
                algSel.appendChild(grp);
            }
            algRow.appendChild(algSel);
            section.appendChild(algRow);

            // Header textarea
            section.appendChild(renderAuthTextarea(t('rb.tab.header'), auth.header || '',
                '{ "alg": "HS256", "typ": "JWT" }',
                function (v) { setAuth(Object.assign({}, getAuth(), { header: v })); }));

            // Payload textarea
            section.appendChild(renderAuthTextarea(t('main.tab.payload'), auth.payload || '',
                '{ "sub": "user123", "iat": ${now}, "exp": ${now+3600} }',
                function (v) { setAuth(Object.assign({}, getAuth(), { payload: v })); }));

            // Secret — text input for HMAC, multi-line PEM textarea for
            // RSA / ECDSA so users can paste the full key block.
            if (isAsymmetricJwtAlg(auth.algorithm)) {
                section.appendChild(renderAuthTextarea(t('rbAuth.privateKeyPkcs8'), auth.secret || '',
                    '-----BEGIN PRIVATE KEY-----\nMIIEvQIBADAN...\n-----END PRIVATE KEY-----',  // i18n-exempt: a PEM example
                    function (v) { setAuth(Object.assign({}, getAuth(), { secret: v })); }));
                section.appendChild(el('div', {
                    className: 'bowire-auth-hint',
                    textContent: t('auth.pkcs8Hint')
                }));
            } else {
                section.appendChild(renderAuthField(t('rbAuth.secret'), 'bowire-auth-secret', auth.secret || '',
                    t('rbAuth.ph.signingSecret'), 'password',
                    function (v) { setAuth(Object.assign({}, getAuth(), { secret: v })); }));
            }

            // Live preview
            section.appendChild(renderJwtPreview(auth));
        } else if (auth.type === 'oauth2_cc') {
            section.appendChild(renderAuthField(t('rbAuth.tokenUrl'), 'bowire-auth-tokenurl', auth.tokenUrl || '',
                'https://login.example.com/oauth2/token', 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { tokenUrl: v })); clearOauthTokenCache(); }));
            section.appendChild(renderAuthField(t('rbAuth.clientId'), 'bowire-auth-clientid', auth.clientId || '',
                t('rbAuth.ph.clientId'), 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { clientId: v })); clearOauthTokenCache(); }));
            section.appendChild(renderAuthField(t('rbAuth.clientSecret'), 'bowire-auth-clientsecret', auth.clientSecret || '',
                t('rbAuth.ph.clientSecret'), 'password',
                function (v) { setAuth(Object.assign({}, getAuth(), { clientSecret: v })); clearOauthTokenCache(); }));
            section.appendChild(renderAuthField(t('rbAuth.scope'), 'bowire-auth-scope', auth.scope || '',
                t('rbAuth.ph.optionalSpaceSeparated'), 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { scope: v })); clearOauthTokenCache(); }));
            section.appendChild(renderAuthField(t('rbAuth.audience'), 'bowire-auth-audience', auth.audience || '',
                t('rbAuth.ph.optional'), 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { audience: v })); clearOauthTokenCache(); }));

            // Test button + cache status
            section.appendChild(renderOauthTestButton(auth));
        } else if (auth.type === 'custom_token') {
            section.appendChild(renderAuthField(t('rbAuth.tokenUrl'), 'bowire-auth-tokenurl', auth.tokenUrl || '',
                'https://api.example.com/login', 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { tokenUrl: v })); clearCustomTokenCache(); }));

            // HTTP method dropdown
            var methRow = el('div', { className: 'bowire-auth-row' });
            methRow.appendChild(el('label', { className: 'bowire-auth-label', textContent: t('rbGrpc.method') }));
            var methSel = el('select', {
                className: 'bowire-auth-select',
                onChange: function (e) {
                    setAuth(Object.assign({}, getAuth(), { tokenMethod: e.target.value }));
                    clearCustomTokenCache();
                }
            });
            ['POST', 'GET', 'PUT'].forEach(function (m) {
                var o = el('option', { value: m, textContent: m });
                if ((auth.tokenMethod || 'POST') === m) o.setAttribute('selected', 'selected');
                methSel.appendChild(o);
            });
            methRow.appendChild(methSel);
            section.appendChild(methRow);

            section.appendChild(renderAuthField('Content-Type', 'bowire-auth-contenttype', auth.tokenContentType || 'application/json',  // i18n-exempt: an HTTP header name
                'application/json', 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { tokenContentType: v })); clearCustomTokenCache(); }));

            section.appendChild(renderAuthTextarea(t('rbAuth.requestBody'), auth.tokenBody || '',
                '{ "username": "${user}", "password": "${password}" }',
                function (v) { setAuth(Object.assign({}, getAuth(), { tokenBody: v })); clearCustomTokenCache(); }));

            section.appendChild(renderAuthTextarea(t('rbAuth.requestHeaders'), auth.tokenHeaders || '',
                '{ "X-Api-Key": "${apiKey}" }',
                function (v) { setAuth(Object.assign({}, getAuth(), { tokenHeaders: v })); clearCustomTokenCache(); }));

            section.appendChild(renderAuthField(t('rbAuth.tokenJsonPath'), 'bowire-auth-tokenpath', auth.tokenJsonPath || 'token',
                'e.g. token, data.access_token, auth.jwt', 'text',  // i18n-exempt: example JSON paths
                function (v) { setAuth(Object.assign({}, getAuth(), { tokenJsonPath: v })); clearCustomTokenCache(); }));

            section.appendChild(renderAuthField(t('rbAuth.expiryJsonPath'), 'bowire-auth-expirypath', auth.expiresInJsonPath || '',
                t('rbAuth.ph.expiryPath'), 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { expiresInJsonPath: v })); clearCustomTokenCache(); }));

            section.appendChild(renderAuthField(t('rbAuth.tokenPrefix'), 'bowire-auth-tokenprefix', auth.tokenPrefix == null ? 'Bearer ' : auth.tokenPrefix,  // i18n-exempt: the Authorization scheme prefix
                t('rbAuth.ph.tokenPrefix'), 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { tokenPrefix: v })); }));

            section.appendChild(renderCustomTokenTestButton(auth));
        } else if (auth.type === 'oauth2_ac') {
            section.appendChild(renderAuthField(t('rbAuth.authorizationUrl'), 'bowire-auth-oauth-authurl', auth.authorizationUrl || '',
                'https://login.example.com/oauth2/authorize', 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { authorizationUrl: v })); clearOauth2AcTokenCacheForEnv(getActiveEnvId()); }));
            section.appendChild(renderAuthField(t('rbAuth.tokenUrl'), 'bowire-auth-oauth-tokenurl', auth.tokenUrl || '',
                'https://login.example.com/oauth2/token', 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { tokenUrl: v })); clearOauth2AcTokenCacheForEnv(getActiveEnvId()); }));
            section.appendChild(renderAuthField(t('rbAuth.clientId'), 'bowire-auth-oauth-clientid', auth.clientId || '',
                t('rbAuth.ph.clientId'), 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { clientId: v })); clearOauth2AcTokenCacheForEnv(getActiveEnvId()); }));
            section.appendChild(renderAuthField(t('rbAuth.clientSecretPublic'), 'bowire-auth-oauth-clientsecret', auth.clientSecret || '',
                t('rbAuth.ph.confidentialOnly'), 'password',
                function (v) { setAuth(Object.assign({}, getAuth(), { clientSecret: v })); clearOauth2AcTokenCacheForEnv(getActiveEnvId()); }));
            section.appendChild(renderAuthField(t('rbAuth.scope'), 'bowire-auth-oauth-scope', auth.scope || '',
                t('rbAuth.ph.scopes'), 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { scope: v })); clearOauth2AcTokenCacheForEnv(getActiveEnvId()); }));

            // Read-only redirect URI hint — users have to register this
            // exact URL with the IdP for the flow to succeed.
            var redirectRow = el('div', { className: 'bowire-auth-row' });
            redirectRow.appendChild(el('label', { className: 'bowire-auth-label', textContent: t('auth.redirectUri') }));
            redirectRow.appendChild(el('input', {
                className: 'bowire-auth-input',
                type: 'text',
                value: oauthRedirectUri(),
                readonly: 'readonly',
                onClick: function () { this.select(); }
            }));
            section.appendChild(redirectRow);
            section.appendChild(el('div', {
                className: 'bowire-auth-hint',
                textContent: t('auth.redirectHint')
            }));

            section.appendChild(renderOauth2AcStatus(auth));
        } else if (auth.type === 'aws_sigv4') {
            section.appendChild(el('div', {
                className: 'bowire-auth-hint',
                textContent: t('auth.awsHint')
            }));
            section.appendChild(renderAuthField('Access Key ID', 'bowire-auth-aws-access', auth.accessKey || '',  // i18n-exempt: the name AWS gives the field
                t('rbAuth.ph.awsAccessKey'), 'text',
                function (v) { setAuth(Object.assign({}, getAuth(), { accessKey: v })); }));
            section.appendChild(renderAuthField('Secret Access Key', 'bowire-auth-aws-secret', auth.secretKey || '',  // i18n-exempt: the name AWS gives the field
                t('rbAuth.ph.awsSecretKey'), 'password',
                function (v) { setAuth(Object.assign({}, getAuth(), { secretKey: v })); }));
            section.appendChild(renderAuthField(t('rbAuth.region'), 'bowire-auth-aws-region', auth.region || 'us-east-1',
                'e.g. us-east-1', 'text',  // i18n-exempt: an example value
                function (v) { setAuth(Object.assign({}, getAuth(), { region: v })); }));
            section.appendChild(renderAuthField(t('flows.fieldService'), 'bowire-auth-aws-service', auth.service || '',
                'e.g. execute-api, s3, dynamodb', 'text',  // i18n-exempt: example values
                function (v) { setAuth(Object.assign({}, getAuth(), { service: v })); }));
            section.appendChild(renderAuthField(t('rbAuth.sessionToken'), 'bowire-auth-aws-session', auth.sessionToken || '',
                t('rbAuth.ph.stsSessionToken'), 'password',
                function (v) { setAuth(Object.assign({}, getAuth(), { sessionToken: v })); }));
        } else if (auth.type === 'mtls') {
            section.appendChild(el('div', {
                className: 'bowire-auth-hint',
                textContent: t('auth.mtlsHint')
            }));
            section.appendChild(renderAuthTextarea(t('rbAuth.clientCert'), auth.certificate || '',
                '-----BEGIN CERTIFICATE-----\nMIID...\n-----END CERTIFICATE-----',  // i18n-exempt: a PEM example
                function (v) { setAuth(Object.assign({}, getAuth(), { certificate: v })); }));
            section.appendChild(renderAuthTextarea(t('rbAuth.privateKeyPem'), auth.privateKey || '',
                '-----BEGIN PRIVATE KEY-----\nMIIE...\n-----END PRIVATE KEY-----',  // i18n-exempt: a PEM example
                function (v) { setAuth(Object.assign({}, getAuth(), { privateKey: v })); }));
            section.appendChild(renderAuthField(t('rbAuth.passphrase'), 'bowire-auth-mtls-passphrase', auth.passphrase || '',
                t('rbAuth.ph.passphrase'), 'password',
                function (v) { setAuth(Object.assign({}, getAuth(), { passphrase: v })); }));
            section.appendChild(renderAuthTextarea(t('rbAuth.caCert'), auth.caCertificate || '',
                t('rbAuth.ph.caCert'),
                function (v) { setAuth(Object.assign({}, getAuth(), { caCertificate: v })); }));

            var allowRow = el('div', { className: 'bowire-auth-row' });
            allowRow.appendChild(el('label', { className: 'bowire-auth-label', textContent: t('auth.allowSelfSigned') }));
            var checkboxWrap = el('div', { className: 'bowire-auth-checkbox-wrap' });
            var allowCheck = el('input', {
                type: 'checkbox',
                className: 'bowire-auth-checkbox',
                onChange: function (e) { setAuth(Object.assign({}, getAuth(), { allowSelfSigned: !!e.target.checked })); }
            });
            if (auth.allowSelfSigned) allowCheck.setAttribute('checked', 'checked');
            checkboxWrap.appendChild(allowCheck);
            checkboxWrap.appendChild(el('span', {
                className: 'bowire-auth-checkbox-hint',
                textContent: t('auth.selfSignedHint')
            }));
            allowRow.appendChild(checkboxWrap);
            section.appendChild(allowRow);
        }

        // Cookie-jar toggle: independent of the auth type, lives at the
        // bottom of the section so it composes with any auth helper
        // (Bearer, Basic, mTLS, ...). When on, every request sends the
        // active env id as the __bowireCookieEnv__ marker; RestInvoker
        // hands the per-env CookieContainer to a fresh HttpClientHandler
        // so Set-Cookie persists across calls.
        section.appendChild(el('div', {
            className: 'bowire-auth-section-divider',
            textContent: t('auth.sessionCookies')
        }));

        var cookieRow = el('div', { className: 'bowire-auth-row' });
        cookieRow.appendChild(el('label', { className: 'bowire-auth-label', textContent: t('auth.persistCookies') }));
        var cookieWrap = el('div', { className: 'bowire-auth-checkbox-wrap' });
        var cookieCheck = el('input', {
            type: 'checkbox',
            className: 'bowire-auth-checkbox',
            onChange: function (e) { setAuth(Object.assign({}, getAuth(), { persistCookies: !!e.target.checked })); }
        });
        if (auth.persistCookies) cookieCheck.setAttribute('checked', 'checked');
        cookieWrap.appendChild(cookieCheck);
        cookieWrap.appendChild(el('span', {
            className: 'bowire-auth-checkbox-hint',
            textContent: t('auth.persistCookiesHint')
        }));
        cookieRow.appendChild(cookieWrap);
        section.appendChild(cookieRow);

        // #681 - the cookie manager: what the jar holds, by domain, with edit,
        // add, delete and clear. The jar lives on the server (per workspace
        // and environment, persisted), so every change goes through the API.
        if (auth.persistCookies) {
            section.appendChild(renderCookieManager());
        }

        // Recordings mask Cookie header values by default; this is the switch.
        var keepRow = el('div', { className: 'bowire-auth-row' });
        keepRow.appendChild(el('label', { className: 'bowire-auth-label', textContent: t('auth.cookies.recordValues') }));
        var keepWrap = el('div', { className: 'bowire-auth-checkbox-wrap' });
        var keepCheck = el('input', {
            type: 'checkbox',
            className: 'bowire-auth-checkbox',
            onChange: function (e) {
                try { localStorage.setItem('bowire_record_cookie_values', e.target.checked ? 'true' : 'false'); } catch (err) { /* private mode */ }
            }
        });
        try { if (localStorage.getItem('bowire_record_cookie_values') === 'true') keepCheck.setAttribute('checked', 'checked'); } catch (err) { /* private mode */ }
        keepWrap.appendChild(keepCheck);
        keepWrap.appendChild(el('span', { className: 'bowire-auth-checkbox-hint', textContent: t('auth.cookies.recordValuesHint') }));
        keepRow.appendChild(keepWrap);
        section.appendChild(keepRow);

        return section;
    }

    var cookieManager = { envId: null, loading: false, cookies: null, editing: null, reveal: {}, error: null };

    function _cookieJarUrl(envId, extra) {
        var ws = (typeof workspaceParam === 'function') ? workspaceParam(true) : '';
        return config.prefix + '/api/auth/cookie-jar?env=' + encodeURIComponent(envId) + ws + (extra || '');
    }

    function loadCookieJar(envId, force) {
        if (!envId) return;
        if (cookieManager.loading) return;
        if (!force && cookieManager.envId === envId && cookieManager.cookies) return;
        cookieManager.loading = true;
        cookieManager.envId = envId;
        fetch(_cookieJarUrl(envId))
            .then(function (r) { return r.ok ? r.json() : null; })
            .catch(function () { return null; })
            .then(function (data) {
                cookieManager.loading = false;
                cookieManager.cookies = (data && data.cookies) || [];
                if (typeof renderEnvManager === 'function') renderEnvManager();
            });
    }

    function _cookieJarSend(method, extra, body) {
        var envId = cookieManager.envId;
        if (!envId) return;
        var init = { method: method, headers: { 'Content-Type': 'application/json' } };
        if (body) init.body = JSON.stringify(body);
        fetch(_cookieJarUrl(envId, extra), init)
            .then(function (r) { return r.json().then(function (j) { return { ok: r.ok, json: j }; }); })
            .then(function (res) {
                if (!res.ok) {
                    cookieManager.error = (res.json && res.json.error) || t('auth.cookies.saveFailed');
                } else {
                    cookieManager.error = null;
                    cookieManager.cookies = res.json.cookies || [];
                    cookieManager.editing = null;
                    if (method === 'DELETE' && !extra) toast(t('auth.cookiesCleared'));
                }
                if (typeof renderEnvManager === 'function') renderEnvManager();
            })
            .catch(function (e) {
                cookieManager.error = method === 'DELETE'
                    ? t('auth.clearCookiesFailed', { reason: (e && e.message) || e })
                    : t('auth.cookies.saveFailed');
                if (typeof renderEnvManager === 'function') renderEnvManager();
            });
    }

    function _cookieKey(c) { return (c.domain || '') + '|' + (c.path || '/') + '|' + c.name; }

    function _cookieQuery(c) {
        return '&domain=' + encodeURIComponent(c.domain) + '&path=' + encodeURIComponent(c.path || '/') + '&name=' + encodeURIComponent(c.name);
    }

    function renderCookieManager() {
        var box = el('div', { className: 'bowire-cookie-manager' });
        var envId = getActiveEnvId();
        if (!envId) return box;
        loadCookieJar(envId, false);

        var cookies = cookieManager.envId === envId ? cookieManager.cookies : null;
        var head = el('div', { className: 'bowire-cookie-manager-head' },
            el('span', { className: 'bowire-cookie-manager-title', textContent: cookies
                ? t('auth.cookies.count', { count: cookies.length })
                : t('auth.cookies.loading') }),
            el('button', { className: 'bowire-auth-preview-btn', textContent: t('auth.cookies.add'),
                onClick: function () {
                    cookieManager.editing = { original: null, cookie: { name: '', value: '', domain: '', path: '/', secure: false, httpOnly: false, sameSite: '', session: true, expires: '' } };
                    renderEnvManager();
                } }),
            el('button', { className: 'bowire-auth-preview-btn', textContent: t('auth.cookies.refresh'),
                onClick: function () { loadCookieJar(envId, true); } }),
            el('button', { className: 'bowire-auth-preview-btn danger', textContent: t('auth.clearCookies'),
                disabled: !cookies || cookies.length === 0,
                onClick: function () { _cookieJarSend('DELETE'); } })
        );
        box.appendChild(head);
        if (cookieManager.error) {
            box.appendChild(el('div', { className: 'bowire-cookie-manager-error', textContent: cookieManager.error }));
        }
        if (cookieManager.editing) box.appendChild(renderCookieEditor(cookieManager.editing));
        if (!cookies) return box;
        if (cookies.length === 0) {
            box.appendChild(el('div', { className: 'bowire-cookie-manager-empty', textContent: t('auth.cookies.empty') }));
            return box;
        }

        var byDomain = {};
        cookies.forEach(function (c) {
            var d = (c.domain || '').replace(/^\./, '');
            (byDomain[d] = byDomain[d] || []).push(c);
        });
        Object.keys(byDomain).sort().forEach(function (domain) {
            var group = el('div', { className: 'bowire-cookie-domain' });
            group.appendChild(el('div', { className: 'bowire-cookie-domain-head' },
                el('span', { className: 'bowire-cookie-domain-name', textContent: domain }),
                el('button', { className: 'bowire-auth-preview-btn', textContent: t('auth.cookies.clearDomain'),
                    onClick: function () { _cookieJarSend('DELETE', '&domain=' + encodeURIComponent(domain)); } })));
            byDomain[domain].forEach(function (c) {
                var key = _cookieKey(c);
                var shown = !!cookieManager.reveal[key];
                var flags = [];
                if (c.secure) flags.push('Secure');  // i18n-exempt: the cookie attribute's name
                if (c.httpOnly) flags.push('HttpOnly');  // i18n-exempt: the cookie attribute's name
                if (c.sameSite) flags.push('SameSite=' + c.sameSite);  // i18n-exempt: the cookie attribute's name
                var expiry = c.session ? t('auth.cookies.session') : new Date(c.expires).toLocaleString();
                group.appendChild(el('div', { className: 'bowire-cookie-row' },
                    el('div', { className: 'bowire-cookie-main' },
                        el('code', { className: 'bowire-cookie-name', textContent: c.name }),
                        el('code', { className: 'bowire-cookie-value', textContent: shown ? c.value : '••••••' })),
                    el('div', { className: 'bowire-cookie-meta', textContent: (c.path || '/') + ' · ' + expiry + (flags.length ? ' · ' + flags.join(' ') : '') }),
                    el('div', { className: 'bowire-cookie-actions' },
                        el('button', { className: 'bowire-auth-preview-btn', textContent: shown ? t('auth.cookies.hide') : t('auth.cookies.show'),
                            onClick: function () { cookieManager.reveal[key] = !shown; renderEnvManager(); } }),
                        el('button', { className: 'bowire-auth-preview-btn', textContent: t('auth.cookies.edit'),
                            onClick: function () {
                                var copy = Object.assign({}, c);
                                copy.expires = c.session ? '' : _toLocalInput(c.expires);
                                cookieManager.editing = { original: c, cookie: copy };
                                renderEnvManager();
                            } }),
                        el('button', { className: 'bowire-auth-preview-btn danger', textContent: t('auth.cookies.delete'),
                            onClick: function () { _cookieJarSend('DELETE', _cookieQuery(c)); } }))));
            });
            box.appendChild(group);
        });
        return box;
    }

    function _toLocalInput(iso) {
        var d = new Date(iso);
        if (isNaN(d.getTime())) return '';
        var pad = function (n) { return (n < 10 ? '0' : '') + n; };
        return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate()) + 'T' + pad(d.getHours()) + ':' + pad(d.getMinutes());
    }

    function renderCookieEditor(editing) {
        var c = editing.cookie;
        var form = el('div', { className: 'bowire-cookie-editor' });
        function field(label, prop, type, placeholder) {
            var input = el('input', {
                className: 'bowire-auth-input', type: type || 'text', placeholder: placeholder || '',
                onInput: function (e) { c[prop] = e.target.value; }
            });
            input.value = c[prop] || '';
            form.appendChild(el('label', { className: 'bowire-cookie-editor-row' },
                el('span', { textContent: label }), input));
        }
        field(t('auth.cookies.name'), 'name');
        field(t('auth.cookies.value'), 'value');
        field(t('auth.cookies.domain'), 'domain', 'text', 'api.example.com');
        field(t('auth.cookies.path'), 'path', 'text', '/');
        field(t('auth.cookies.expires'), 'expires', 'datetime-local');
        function check(label, prop) {
            var box = el('input', { type: 'checkbox', onChange: function (e) { c[prop] = !!e.target.checked; } });
            box.checked = !!c[prop];
            form.appendChild(el('label', { className: 'bowire-cookie-editor-check' }, box, el('span', { textContent: label })));
        }
        check('Secure', 'secure');  // i18n-exempt: the cookie attribute's name
        check('HttpOnly', 'httpOnly');  // i18n-exempt: the cookie attribute's name
        var sameSite = el('select', { className: 'bowire-auth-select', onChange: function (e) { c.sameSite = e.target.value; } },
            el('option', { value: '', textContent: t('auth.cookies.sameSiteUnset') }),
            el('option', { value: 'Strict', textContent: 'Strict' }),  // i18n-exempt: a SameSite value
            el('option', { value: 'Lax', textContent: 'Lax' }),  // i18n-exempt: a SameSite value
            el('option', { value: 'None', textContent: 'None' }));  // i18n-exempt: a SameSite value
        sameSite.value = c.sameSite || '';
        form.appendChild(el('label', { className: 'bowire-cookie-editor-row' }, el('span', { textContent: 'SameSite' }), sameSite));  // i18n-exempt: the cookie attribute's name
        form.appendChild(el('div', { className: 'bowire-cookie-editor-actions' },
            el('button', { className: 'bowire-auth-preview-btn', textContent: t('auth.cookies.save'),
                onClick: function () {
                    var body = {
                        name: c.name, value: c.value, domain: c.domain, path: c.path || '/',
                        secure: !!c.secure, httpOnly: !!c.httpOnly, sameSite: c.sameSite || null,
                        session: !c.expires,
                        expires: c.expires ? new Date(c.expires).toISOString() : '0001-01-01T00:00:00'
                    };
                    _cookieJarSend('PUT', editing.original ? _cookieQuery(editing.original) : '', body);
                } }),
            el('button', { className: 'bowire-auth-preview-btn', textContent: t('auth.cookies.cancel'),
                onClick: function () { cookieManager.editing = null; renderEnvManager(); } })));
        return form;
    }

    /**
     * Recursive checkbox tree for the GraphQL selection-set picker. Each
     * node renders a checkbox + the field name + an inline type hint;
     * nested object fields render their own children indented underneath.
     * Toggling a checkbox updates graphqlSelections and triggers a render
     * so the query editor below picks up the new selection. The depth cap
     * matches the mapper's (3 levels) so the tree never grows wider than
     * what the schema actually exposes.
     */
    function renderGraphQLSelectionTree(messageInfo, prefix, selections, depth) {
        var container = el('div', { className: 'bowire-graphql-selection-tree' + (depth > 0 ? ' nested' : '') });
        if (!messageInfo || !messageInfo.fields || messageInfo.fields.length === 0) {
            container.appendChild(el('div', { className: 'bowire-graphql-selection-empty', textContent:
                t('main.noFieldsDiscovered') }));
            return container;
        }

        for (var i = 0; i < messageInfo.fields.length; i++) {
            (function (f) {
                var path = prefix ? prefix + '.' + f.name : f.name;
                var checked = !!selections[path];

                var row = el('label', { className: 'bowire-graphql-selection-row' });
                var cb = el('input', {
                    type: 'checkbox',
                    className: 'bowire-form-checkbox',
                    onChange: function () {
                        setGraphQLSelection(path, this.checked);
                        // Drop any manual query override so the regenerated
                        // query reflects the new selection.
                        delete graphqlQueryOverrides[graphqlMethodKey()];
                        render();
                    }
                });
                if (checked) cb.setAttribute('checked', 'checked');
                row.appendChild(cb);
                row.appendChild(el('span', {
                    className: 'bowire-graphql-selection-name',
                    textContent: f.name
                }));
                var typeText = f.type;
                if (f.isRepeated) typeText = '[' + typeText + ']';
                row.appendChild(el('span', { className: 'bowire-graphql-selection-type', textContent: typeText }));
                container.appendChild(row);

                // Recurse into nested object types when the field is
                // checked. Collapsing on uncheck keeps the tree compact.
                if (f.type === 'message' && f.messageType && checked) {
                    container.appendChild(renderGraphQLSelectionTree(f.messageType, path, selections, depth + 1));
                }
            })(messageInfo.fields[i]);
        }
        return container;
    }

    function renderOauth2AcStatus(auth) {
        var preview = el('div', { className: 'bowire-auth-preview' });
        preview.appendChild(el('div', { className: 'bowire-auth-preview-label', textContent: t('auth.authStatus') }));

        var envId = getActiveEnvId();
        var key = oauth2AcCacheKey(envId, auth);
        var cached = oauth2AcTokenCache[key];

        var output = el('div', { className: 'bowire-auth-preview-token' });
        if (cached) {
            var nowSec = Math.floor(Date.now() / 1000);
            var ttl = cached.expiresAt - nowSec;
            var statusText = ttl > 0
                ? t(cached.refreshToken ? 'rbAuth.authorizedRefreshable'
                    : 'rbAuth.authorized', { seconds: Math.max(0, ttl) })
                : t(cached.refreshToken ? 'rbAuth.expiredRefreshable'
                    : 'rbAuth.expired');
            output.textContent = statusText;
            output.classList.add('ok');
            output.classList.remove('error');
        } else {
            output.textContent = t('rbAuth.notAuthorized');
        }

        var authorizeBtn = el('button', {
            className: 'bowire-auth-preview-btn',
            textContent: cached ? t('rbAuth.reauthorize') : t('rbAuth.authorize'),
            onClick: async function () {
                try {
                    var fresh = await authorizeOauth2Ac(getActiveEnvId(), getAuth());
                    var ttl2 = Math.max(0, fresh.expiresAt - Math.floor(Date.now() / 1000));
                    output.textContent = t(fresh.refreshToken ? 'rbAuth.authorizedRefreshable'
    : 'rbAuth.authorized', { seconds: ttl2 });
                    output.classList.add('ok');
                    output.classList.remove('error');
                    render();
                } catch (e) {
                    output.textContent = e.message;
                    output.classList.add('error');
                    output.classList.remove('ok');
                }
            }
        });
        preview.appendChild(authorizeBtn);

        if (cached) {
            preview.appendChild(el('button', {
                className: 'bowire-auth-preview-btn',
                textContent: t('userChip.signOut'),
                onClick: function () {
                    clearOauth2AcTokenCacheForEnv(getActiveEnvId());
                    renderEnvManager();
                    render();
                }
            }));
        }

        preview.appendChild(output);
        return preview;
    }

    function renderCustomTokenTestButton(auth) {
        var preview = el('div', { className: 'bowire-auth-preview' });
        preview.appendChild(el('div', { className: 'bowire-auth-preview-label', textContent: t('auth.tokenTest') }));
        var output = el('div', { className: 'bowire-auth-preview-token', textContent: t('auth.clickFetch') });
        var btn = el('button', {
            className: 'bowire-auth-preview-btn',
            textContent: t('auth.fetchToken'),
            onClick: async function () {
                clearCustomTokenCache();
                try {
                    var token = await fetchCustomToken(auth);
                    output.textContent = token;
                    output.classList.add('ok');
                    output.classList.remove('error');
                } catch (e) {
                    output.textContent = e.message;
                    output.classList.add('error');
                    output.classList.remove('ok');
                }
            }
        });
        preview.appendChild(btn);
        preview.appendChild(output);
        return preview;
    }

    function renderAuthTextarea(label, value, placeholder, onChange) {
        var row = el('div', { className: 'bowire-auth-row bowire-auth-row-stack' });
        row.appendChild(el('label', { className: 'bowire-auth-label', textContent: label }));
        row.appendChild(el('textarea', {
            className: 'bowire-auth-textarea',
            placeholder: placeholder || '',
            spellcheck: 'false',
            autocomplete: 'off',
            rows: '4',
            onInput: function (e) { onChange(e.target.value); }
        }, value));
        return row;
    }

    function renderJwtPreview(auth) {
        var preview = el('div', { className: 'bowire-auth-preview' });
        preview.appendChild(el('div', { className: 'bowire-auth-preview-label', textContent: t('auth.previewSigned') }));
        var output = el('div', { className: 'bowire-auth-preview-token', textContent: t('auth.clickSign') });
        var btn = el('button', {
            className: 'bowire-auth-preview-btn',
            textContent: t('auth.sign'),
            onClick: async function () {
                try {
                    var jwt = await buildJwt(auth);
                    output.textContent = jwt;
                    output.classList.add('ok');
                    output.classList.remove('error');
                } catch (e) {
                    output.textContent = e.message;
                    output.classList.add('error');
                    output.classList.remove('ok');
                }
            }
        });
        preview.appendChild(btn);
        preview.appendChild(output);
        return preview;
    }

    function renderOauthTestButton(auth) {
        var preview = el('div', { className: 'bowire-auth-preview' });
        preview.appendChild(el('div', { className: 'bowire-auth-preview-label', textContent: t('auth.tokenTest') }));
        var output = el('div', { className: 'bowire-auth-preview-token', textContent: t('auth.clickFetch') });
        var btn = el('button', {
            className: 'bowire-auth-preview-btn',
            textContent: t('auth.fetchToken'),
            onClick: async function () {
                output.textContent = t('rbAuth.fetching');
                output.classList.remove('ok', 'error');
                try {
                    clearOauthTokenCache();
                    var token = await fetchOauthClientCredentialsToken(auth);
                    output.textContent = token;
                    output.classList.add('ok');
                } catch (e) {
                    output.textContent = e.message;
                    output.classList.add('error');
                }
            }
        });
        preview.appendChild(btn);
        preview.appendChild(output);
        return preview;
    }

    function renderAuthField(label, className, value, placeholder, type, onChange) {
        var row = el('div', { className: 'bowire-auth-row' });
        row.appendChild(el('label', { className: 'bowire-auth-label', textContent: label }));
        row.appendChild(el('input', {
            className: 'bowire-auth-input ' + className,
            type: type || 'text',
            value: value,
            placeholder: placeholder || '',
            spellcheck: 'false',
            autocomplete: 'off',
            onInput: function (e) { onChange(e.target.value); }
        }));
        return row;
    }

    // renderVarEditor removed — replaced by renderEnvVariableTable
    // in render-main.js (full-width main pane with multi-line values).

