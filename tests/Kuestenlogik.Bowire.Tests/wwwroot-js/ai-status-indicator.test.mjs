// #1239 — the Assistant tab said the AI package was not installed until the
// page had its AI status: getStatus() is null before the first
// /api/ai/status call settles, and the drawer read that null as "no
// package". ai.js now says whether the status is known yet, and the drawer
// shows it as loading until it is.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';
import { t } from './_load-fragment.mjs';

const __dirname = dirname(fileURLToPath(import.meta.url));
const DRAWER = readFileSync(
    resolve(__dirname, '../../../src/Kuestenlogik.Bowire/wwwroot/js/render-env-auth.js'), 'utf8');
const AI = readFileSync(
    resolve(__dirname, '../../../src/Kuestenlogik.Bowire.Ai/wwwroot/js/ai.js'), 'utf8');

// Brace matcher that skips strings and comments (neither function carries a
// regex literal).
function extractFn(src, name) {
    const needle = `function ${name}(`;
    const start = src.indexOf(needle);
    assert.ok(start >= 0, `${needle} not found`);
    let depth = 0, i = src.indexOf('{', start);
    for (; i < src.length; i++) {
        const c = src[i], n = src[i + 1];
        if (c === '/' && n === '/') { i = src.indexOf('\n', i); continue; }
        if (c === '/' && n === '*') { i = src.indexOf('*/', i + 2) + 1; continue; }
        if (c === '"' || c === "'" || c === '`') {
            for (i++; i < src.length && src[i] !== c; i++) if (src[i] === '\\') i++;
            continue;
        }
        if (c === '{') depth++;
        else if (c === '}' && --depth === 0) { i++; break; }
    }
    return src.slice(start, i);
}

const indicator = new Function('t', `${extractFn(DRAWER, 'assistantStatusIndicator')}
    return assistantStatusIndicator;`)(t);

function ai(status, known) {
    return { getStatus: () => status, isStatusKnown: () => known };
}

test('before the status call settles, the dot reads as loading, not as a missing package', () => {
    const r = indicator(ai(null, false));
    assert.equal(r.state, 'loading');
    assert.equal(r.title, t('ai.statusLoading'));
    assert.notEqual(r.title, t('ai.statusNotInstalled'));
});

test('a host with a model reads as connected, naming provider and model', () => {
    const r = indicator(ai({ hasClient: true, providerId: 'ollama', model: 'llama3.2' }, true));
    assert.equal(r.state, 'connected');
    assert.match(r.title, /ollama/);
    assert.match(r.title, /llama3\.2/);
});

test('a host without a model reads as idle', () => {
    const r = indicator(ai({ hasClient: false }, true));
    assert.equal(r.state, 'idle');
    assert.equal(r.title, t('ai.statusNoModel'));
});

test('a settled call without an answer, or no AI script at all, reads as not installed', () => {
    assert.equal(indicator(ai(null, true)).state, 'missing');
    assert.equal(indicator(null).state, 'missing');
    assert.equal(indicator({}).state, 'missing');
});

test('an AI script without isStatusKnown keeps the earlier reading', () => {
    assert.equal(indicator({ getStatus: () => null }).state, 'missing');
    assert.equal(indicator({ getStatus: () => ({ hasClient: false }) }).state, 'idle');
});

function statusHarness(fetchImpl) {
    return new Function('fetch', `
        var aiStatus = null;
        var aiStatusKnown = false;
        var aiInflightStatus = null;
        var activeWorkspaceId = '';
        function aiPrefix() { return ''; }
        ${extractFn(AI, 'refreshAiStatus')}
        return {
            refresh: refreshAiStatus,
            known: function () { return aiStatusKnown; },
            status: function () { return aiStatus; }
        };`)(fetchImpl);
}

test('ai.js knows its status once the call answers', async () => {
    const h = statusHarness(() => Promise.resolve({ ok: true, json: () => ({ hasClient: true }) }));
    assert.equal(h.known(), false);
    await h.refresh();
    assert.equal(h.known(), true);
    assert.deepEqual(h.status(), { hasClient: true });
});

test('ai.js knows its status once the call fails, too', async () => {
    const h = statusHarness(() => Promise.reject(new Error('offline')));
    await h.refresh();
    assert.equal(h.known(), true);
    assert.equal(h.status(), null);
});

test('isStatusKnown is part of window.__bowireAi', () => {
    assert.match(AI, /isStatusKnown:\s*function\s*\(\)\s*\{\s*return aiStatusKnown;\s*\}/);
});
