    // #1212 — focus mode. The active rail's stage takes the whole window: the
    // topbar, the activity rail, the sidebar, the drawers and the statusbar
    // step aside, and a small floating rail keeps the way to every rail and to
    // the command palette. ⛶ in the topbar or Ctrl/Cmd+Shift+F enters it; the
    // floating rail's ⛶, the same chord or Esc leaves it.
    //
    // Esc has one rule above it: a surface that holds Esc for something that
    // must not wait (an armed control panel disarms on Esc) gets the key
    // first, and focus mode only leaves on the next Esc. Safety wins.
    //
    // The choice survives a reload, the way the open rail does.

    var BOWIRE_FOCUS_KEY = 'bowire_focus_mode';  // i18n-exempt: a storage key
    var focusMode = focusModeRead(typeof localStorage !== 'undefined' ? localStorage : null);

    /** The stored choice: on only when it was switched on, so a broken store means off. */
    function focusModeRead(store) {
        try { return !!store && store.getItem(BOWIRE_FOCUS_KEY) === '1'; } catch { return false; }
    }

    function focusModeSet(on) {
        focusMode = !!on;
        try { localStorage.setItem(BOWIRE_FOCUS_KEY, focusMode ? '1' : '0'); } catch { /* private mode */ }
        render();
    }

    function focusModeToggle() { focusModeSet(!focusMode); }

    /** Ctrl/Cmd+Shift+F, the chord that enters and leaves. */
    function focusModeIsChord(e) {
        return !!(e && (e.ctrlKey || e.metaKey) && e.shiftKey && !e.altKey
            && (e.key === 'F' || e.key === 'f'));
    }

    /**
     * What Esc does to focus mode: nothing outside it, nothing while a
     * surface holds the key (it acts on it first), otherwise leave.
     */
    function focusEscAction(focused, held) {
        if (!focused) return 'none';
        if (held) return 'hold';
        return 'leave';
    }

    /** Whether a surface holds Esc right now: an armed control panel does. */
    function focusEscHeld() {
        return typeof bowireControlHoldsEscape === 'function' && !!bowireControlHoldsEscape();
    }

    /** The rails the floating rail offers: the ones the activity rail shows. */
    function focusRailModes(modes, isEnabled) {
        return (modes || []).filter(function (m) {
            return !m.hideFromRail && (typeof isEnabled === 'function' ? isEnabled(m.id) : true);
        });
    }

    /** The topbar button that enters focus mode. */
    function renderFocusModeButton() {
        return el('button', {
            id: 'bowire-focus-mode-btn',
            type: 'button',
            className: 'bowire-theme-toggle-btn',
            title: t('focus.enter'),
            'aria-label': t('focus.enter'),
            'data-topbar-priority': '4',
            'data-topbar-label': t('focus.label'),
            'data-topbar-icon': 'focus',
            'data-topbar-group': 'info',
            onClick: function () { focusModeSet(true); }
        }, el('span', {
            innerHTML: svgIcon('focus'),
            style: 'width:16px;height:16px;display:flex'
        }));
    }

    /** The floating rail: every rail, the command palette, and the way out. */
    function renderFocusRail() {
        if (!focusMode) return null;
        var modes = focusRailModes(
            typeof _railModes !== 'undefined' ? _railModes : [],
            typeof isRailEnabled === 'function' ? isRailEnabled : null);
        var rail = el('nav', {
            id: 'bowire-focus-rail',
            className: 'bowire-focus-rail',
            'aria-label': t('focus.rail')
        });
        modes.forEach(function (m) {
            var disabled = !!m.requiresWorkspace && !activeWorkspaceId;
            rail.appendChild(el('button', {
                type: 'button',
                className: 'bowire-focus-rail-btn' + (railMode === m.id ? ' active' : ''),
                'data-focus-rail-id': m.id,
                title: m.label,
                'aria-label': m.label,
                'aria-current': railMode === m.id ? 'page' : null,
                disabled: disabled ? 'disabled' : null,
                onClick: function () { if (!disabled) switchRailMode(m.id); }
            }, el('span', { innerHTML: svgIcon(m.icon) })));
        });
        rail.appendChild(el('div', { className: 'bowire-focus-rail-divider', role: 'separator' }));
        rail.appendChild(el('button', {
            id: 'bowire-focus-rail-palette',
            type: 'button',
            className: 'bowire-focus-rail-btn',
            title: t('topbar.searchTitle'),
            'aria-label': t('drawer.openPalette'),
            // The document's outside-click handler closes the palette on
            // the bubble of the very click that opened it; the topbar
            // trigger is excused by id, this button by keeping the click.
            onClick: function (e) {
                if (e && typeof e.stopPropagation === 'function') e.stopPropagation();
                searchSuggestionsOpen = true;
                searchSuggestionIndex = 0;
                render();
                afterRender(function () {
                    var input = document.getElementById('bowire-command-palette-input');
                    if (input) { input.focus(); input.select(); }
                });
            }
        }, el('span', { innerHTML: svgIcon('search') })));
        rail.appendChild(el('button', {
            id: 'bowire-focus-rail-exit',
            type: 'button',
            className: 'bowire-focus-rail-btn',
            title: t('focus.leave'),
            'aria-label': t('focus.leave'),
            onClick: function () { focusModeSet(false); }
        }, el('span', { innerHTML: svgIcon('focusExit') })));
        return rail;
    }
