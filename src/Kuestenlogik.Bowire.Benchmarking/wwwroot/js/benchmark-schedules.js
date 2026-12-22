// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0
//
// #232 — the scheduled-runs panel in the Benchmarks rail.
//
// Schedules live server-side (.bowire/benchmark-schedules), because a cron
// entry has to fire with no browser open — that is the whole point. This
// panel therefore READS them and can pause / resume one; authoring stays on
// the CLI, where an operator is explicit about a target the server will call
// unattended.
//
// Embedded in Kuestenlogik.Bowire.Benchmarking and spliced into the workbench
// bundle's shared IIFE, so core helpers (el / render) are in scope. Splice
// order across rail packages is not guaranteed — only `var`s and hoisted
// functions at top level.

var bowireBenchmarkSchedules = null;
var bowireBenchmarkSchedulesError = null;
var bowireBenchmarkSchedulesLoading = false;

function bowireSchedulesPrefix() {
    return (window.__BOWIRE_CONFIG__ && window.__BOWIRE_CONFIG__.prefix) || '';
}

async function bowireLoadBenchmarkSchedules() {
    bowireBenchmarkSchedulesLoading = true;
    bowireBenchmarkSchedulesError = null;
    render();
    try {
        var resp = await fetch(bowireSchedulesPrefix() + '/api/benchmarks/schedules', {
            headers: { 'Accept': 'application/json' }
        });
        if (!resp.ok) {
            // A host without the Benchmarking package mounted answers 404;
            // say so plainly rather than showing an empty list that reads
            // as "no schedules".
            bowireBenchmarkSchedulesError = resp.status === 404
                ? t('bench.noScheduling')
                : t('bench.schedulesFailed', { status: resp.status });
            bowireBenchmarkSchedules = null;
        } else {
            bowireBenchmarkSchedules = await resp.json();
        }
    } catch (err) {
        bowireBenchmarkSchedulesError = 'Could not load schedules: ' + (err && err.message ? err.message : err);
        bowireBenchmarkSchedules = null;
    } finally {
        bowireBenchmarkSchedulesLoading = false;
        render();
    }
}

async function bowireToggleBenchmarkSchedule(id, enabled) {
    try {
        var resp = await fetch(bowireSchedulesPrefix() + '/api/benchmarks/schedules/' + encodeURIComponent(id) + '/enabled', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ enabled: enabled })
        });
        if (!resp.ok) {
            bowireBenchmarkSchedulesError = 'Could not update the schedule (' + resp.status + ').';
            render();
            return;
        }
        // Re-read the list: the server recomputes the next firing time, and
        // guessing it here would drift from what actually fires.
        await bowireLoadBenchmarkSchedules();
    } catch (err) {
        bowireBenchmarkSchedulesError = 'Could not update the schedule: ' + (err && err.message ? err.message : err);
        render();
    }
}

// "in 4h 12m" is what an operator wants from a next-firing time; the exact
// timestamp goes in the title attribute for when they need it.
function bowireFormatUntil(iso) {
    if (!iso) return null;
    var when = new Date(iso);
    if (isNaN(when.getTime())) return null;
    var deltaMs = when.getTime() - Date.now();
    if (deltaMs <= 0) return t('bench.dueNow');
    var minutes = Math.round(deltaMs / 60000);
    if (minutes < 60) return 'in ' + minutes + 'm';
    var hours = Math.floor(minutes / 60);
    var rest = minutes % 60;
    if (hours < 24) return 'in ' + hours + 'h' + (rest > 0 ? ' ' + rest + 'm' : '');
    var days = Math.floor(hours / 24);
    return 'in ' + days + 'd' + (hours % 24 > 0 ? ' ' + (hours % 24) + 'h' : '');
}

function bowireFormatScheduleMs(value) {
    if (typeof value !== 'number') return '—';
    return value >= 100 ? Math.round(value) + 'ms' : (Math.round(value * 100) / 100) + 'ms';
}

// #1123 — a declared metric's value: no unit, four significant digits.
function bowireFormatScheduleNumber(value) {
    if (typeof value !== 'number') return '—';
    return String(Number(value.toPrecision(4)));
}

// #1123 — one line per declared metric of a run, and the rates it used.
function bowireScheduleMetricLines(last) {
    var lines = [];
    var metrics = last && last.metrics ? last.metrics : {};
    Object.keys(metrics).sort().forEach(function (name) {
        var m = metrics[name];
        lines.push(t('bench.scheduleMetric', {
            name: name, sum: bowireFormatScheduleNumber(m.sum), p95: bowireFormatScheduleNumber(m.p95)
        }));
    });
    if (last && last.priceProfile) {
        lines.push(t('bench.scheduleRates', { profile: last.priceProfile.name }));
    }
    return lines;
}

function bowireRenderScheduleRow(entry) {
    var nextText = !entry.enabled ? 'paused'
        : (bowireFormatUntil(entry.nextRun) || 'invalid cron');

    var head = el('div', { class: 'bowire-schedule-head' }, [
        el('span', { class: 'bowire-schedule-name' }, entry.name || entry.id),
        el('span', {
            class: 'bowire-schedule-next' + (entry.enabled ? '' : ' bowire-schedule-paused'),
            title: entry.nextRun ? t('bench.nextRun', { when: entry.nextRun }) : ''
        }, nextText),
        el('button', {
            class: 'bowire-schedule-toggle',
            title: entry.enabled ? t('bench.pauseSchedule') : t('bench.resumeSchedule'),
            'data-schedule-id': entry.id,
            onclick: function () {
                // Re-resolve the id from the DOM at click time: morphdom
                // preserves nodes across re-renders, so a captured entry
                // object can go stale.
                var id = this.getAttribute('data-schedule-id');
                var current = (bowireBenchmarkSchedules || []).filter(function (s) { return s.id === id; })[0];
                bowireToggleBenchmarkSchedule(id, current ? !current.enabled : true);
            }
        }, entry.enabled ? t('intercept.pause') : t('intercept.resume'))
    ]);

    var meta = el('div', { class: 'bowire-schedule-meta' },
        entry.cron + ' [' + (entry.timezone || 'UTC') + ']  ·  ' + entry.target + '  ·  ' +
        entry.iterations + '× @ c' + entry.concurrency);

    var kids = [head, meta];

    if (entry.lastRun) {
        var last = entry.lastRun;
        kids.push(el('div', { class: 'bowire-schedule-last' }, [
            el('span', {
                class: 'bowire-schedule-verdict-' + (last.passed ? 'pass' : 'fail')
            }, last.passed ? 'PASS' : 'FAIL'),
            el('span', {}, ' p50 ' + bowireFormatScheduleMs(last.p50)
                + ' · p95 ' + bowireFormatScheduleMs(last.p95)
                + ' · ' + last.count + ' ok, ' + last.errors + ' failed'
                + ' (' + last.triggeredBy + ')')
        ]));
        bowireScheduleMetricLines(last).forEach(function (line) {
            kids.push(el('div', { class: 'bowire-schedule-metric' }, line));
        });
        (last.thresholds || []).forEach(function (th) {
            if (th.ok) return;
            var actual = th.metric ? bowireFormatScheduleNumber(th.actual) : bowireFormatScheduleMs(th.actual);
            kids.push(el('div', { class: 'bowire-schedule-breach' },
                t('bench.scheduleBreach', { spec: th.spec, actual: actual })));
        });
    } else {
        kids.push(el('div', { class: 'bowire-schedule-last' }, t('bench.scheduleNeverRun')));
    }

    return el('li', { class: 'bowire-schedule-row' }, kids);
}

function renderBenchmarkSchedules() {
    var body = [
        el('div', { class: 'bowire-schedule-toolbar' }, [
            el('strong', {}, t('bench.scheduledRuns')),
            el('button', {
                class: 'bowire-schedule-refresh',
                disabled: bowireBenchmarkSchedulesLoading ? 'disabled' : null,
                onclick: function () { bowireLoadBenchmarkSchedules(); }
            }, bowireBenchmarkSchedulesLoading ? t('settings.loading') : t('sidebar.sources.refresh'))
        ])
    ];

    if (bowireBenchmarkSchedulesError) {
        body.push(el('div', { class: 'bowire-schedule-error' }, bowireBenchmarkSchedulesError));
    } else if (!bowireBenchmarkSchedules) {
        body.push(el('div', { class: 'bowire-schedule-empty' }, t('bench.pressRefresh')));
    } else if (bowireBenchmarkSchedules.length === 0) {
        body.push(el('div', { class: 'bowire-schedule-empty' },
            t('bench.noSchedules', {
                command: 'bowire bench schedule add <id> --cron "0 3 * * *" --target Svc/Method -url rest@http://…'  // i18n-exempt: a CLI command
            })));
    } else {
        body.push(el('ul', { class: 'bowire-schedule-list' },
            bowireBenchmarkSchedules.map(bowireRenderScheduleRow)));
    }

    return el('div', { class: 'bowire-schedule-panel' }, body);
}

window.__bowireRailRenderers = window.__bowireRailRenderers || {};
window.__bowireRailRenderers.benchmarkSchedules = renderBenchmarkSchedules;
