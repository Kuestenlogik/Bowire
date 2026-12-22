// #1123 — benchmark-schedules.js: a scheduled run's declared metrics and the
// rates it used, and a breached metric threshold shown without a unit.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const _prelude = `
    var config = { prefix: '' };
    function render() {}
    function t(key, args) { return key + ' ' + JSON.stringify(args || {}); }
    function el(tag, attrs, kids) { return { tag: tag, attrs: attrs || {}, kids: kids }; }
`;
const _postlude = `
    return {
        bowireFormatScheduleNumber: bowireFormatScheduleNumber,
        bowireScheduleMetricLines: bowireScheduleMetricLines,
        bowireRenderScheduleRow: bowireRenderScheduleRow
    };
`;
const load = compileFragment(
    '../../../src/Kuestenlogik.Bowire.Benchmarking/wwwroot/js/benchmark-schedules.js',
    ['window'],
    _prelude + '\n' + _postlude
);

test('a metric value keeps four significant digits and no unit', () => {
    const f = load({ window: {} });
    assert.equal(f.bowireFormatScheduleNumber(0.0123456), '0.01235');
    assert.equal(f.bowireFormatScheduleNumber(1234.5678), '1235');
    assert.equal(f.bowireFormatScheduleNumber(null), '—');
});

test('each declared metric gets a line, then the rates the run used', () => {
    const f = load({ window: {} });
    const lines = f.bowireScheduleMetricLines({
        metrics: { 'tokens-out': { sum: 1200, p95: 30 }, cost: { sum: 0.0425, p95: 0.0011 } },
        priceProfile: { name: 'model-a', rates: { input: 0.000003 } }
    });
    assert.deepEqual(lines, [
        'bench.scheduleMetric {"name":"cost","sum":"0.0425","p95":"0.0011"}',
        'bench.scheduleMetric {"name":"tokens-out","sum":"1200","p95":"30"}',
        'bench.scheduleRates {"profile":"model-a"}'
    ]);
    assert.deepEqual(f.bowireScheduleMetricLines({}), []);
});

test('a breached metric threshold shows its value without ms, a latency one with', () => {
    const f = load({ window: {} });
    const row = f.bowireRenderScheduleRow({
        id: 's', name: 's', enabled: false, cron: '0 3 * * *', timezone: 'UTC', target: 'S/M', iterations: 5, concurrency: 1,
        lastRun: {
            passed: false, p50: 10, p95: 20, count: 5, errors: 0, triggeredBy: 'schedule',
            metrics: { cost: { sum: 0.0425, p95: 0.0011 } },
            thresholds: [
                { spec: 'cost-sum < 0.01', actual: 0.0425, ok: false, metric: true },
                { spec: 'p95 < 10', actual: 20, ok: false, metric: false }
            ]
        }
    });
    const texts = row.kids.map((k) => (typeof k.kids === 'string' ? k.kids : ''));
    assert.ok(texts.includes('bench.scheduleMetric {"name":"cost","sum":"0.0425","p95":"0.0011"}'));
    assert.ok(texts.includes('bench.scheduleBreach {"spec":"cost-sum < 0.01","actual":"0.0425"}'));
    assert.ok(texts.includes('bench.scheduleBreach {"spec":"p95 < 10","actual":"20ms"}'));
});
