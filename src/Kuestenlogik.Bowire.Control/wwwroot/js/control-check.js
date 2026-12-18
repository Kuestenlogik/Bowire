// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1223 — Check in Design: a dry run on the server of what Take control would
// find (bindings, methods, target and services, feeds, claims). Nothing is sent
// to the target. The rows list in the Check tab; the elements they name are
// outlined while designing.

var BOWIRE_CONTROL_CHECK_PAGE = 100;

/** Run the check, following its pages; the Check tab shows the rows. */
async function bowireControlCheck() {
    var s = bowireControl;
    s.check = { running: true, rows: [], error: '' };
    s.designTab = 'check';
    render();
    var rows = [];
    var token = '';
    try {
        do {
            var resp = await fetch(config.prefix + '/api/v1/control:check', {
                method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    serverUrl: s.serverUrl,
                    protocol: s.protocol || bowireControlProtocolOf(s.serverUrl),
                    bindings: s.bindings,
                    feeds: s.feeds || [],
                    pageSize: BOWIRE_CONTROL_CHECK_PAGE,
                    pageToken: token,
                }),
            });
            var page = await resp.json().catch(function () { return {}; });
            if (!resp.ok) throw new Error(page.message || String(resp.status));
            rows = rows.concat(page.checks || []);
            token = page.nextPageToken || '';
        } while (token);
        s.check = { running: false, rows: rows, error: '' };
    } catch (e) {
        s.check = { running: false, rows: [], error: (e && e.message) || String(e) };
    }
    render();
}

/** Why the last check found a problem with an element, or null. */
function bowireControlCheckProblem(elementId) {
    var rows = (bowireControl.check && bowireControl.check.rows) || [];
    for (var i = 0; i < rows.length; i++) {
        if (rows[i].state === 'problem' && (rows[i].elements || []).indexOf(elementId) >= 0) return rows[i].reason;
    }
    return null;
}

/** The Design tab where a row's subject is set up; the Check tab itself for the rest. */
function bowireControlCheckTab(row) {
    return row.kind === 'binding' || row.kind === 'method' ? 'bindings' : row.kind === 'feed' ? 'feeds' : 'check';
}

/** The Check tab: the button, and the rows of the last check. */
function bowireControlRenderCheck() {
    var s = bowireControl;
    var check = s.check || { rows: [] };
    var head = el('div', { className: 'bowire-control-toolbar' }, [
        el('button', { id: 'bowire-control-check-run', type: 'button', className: 'bowire-settings-action-btn',
            disabled: check.running ? 'disabled' : null, onClick: function () { bowireControlCheck(); } },
            check.running ? t('control.dryRun.running') : t('control.dryRun.run')),
        el('span', { className: 'bowire-control-hint' }, t('control.dryRun.hint')),
    ]);
    var body = check.error
        ? el('div', { className: 'bowire-control-error', role: 'alert' }, t('control.dryRun.failed', { reason: check.error }))
        : !check.rows.length
            ? el('div', { className: 'bowire-control-hint' }, check.running ? '' : t('control.dryRun.none'))
            : el('table', { className: 'bowire-control-table bowire-control-check' }, [
                el('tr', {}, ['kind', 'subject', 'state', 'reason'].map(function (k) { return el('th', {}, t('control.dryRun.col.' + k)); })),
            ].concat(check.rows.map(function (row, i) {
                return el('tr', {
                    id: 'bowire-control-check-row-' + i,
                    className: 'bowire-control-dryrun-' + row.state,
                    title: t('control.dryRun.open'),
                    onClick: function () { s.designTab = bowireControlCheckTab(row); render(); },
                }, [
                    el('td', {}, t('control.dryRun.kind.' + row.kind)),
                    el('td', {}, row.subject),
                    el('td', {}, (row.state === 'ok' ? '✓ ' : row.state === 'problem' ? '✕ ' : '? ') + t('control.dryRun.state.' + row.state)),
                    el('td', {}, row.reason),
                ]);
            })));
    return el('div', { className: 'bowire-control-check-panel' }, [head, body]);
}
