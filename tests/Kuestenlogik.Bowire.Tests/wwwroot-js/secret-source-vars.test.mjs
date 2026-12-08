// #682 — the secret-store variable source's client half in prologue.js:
// the host's prefixes (paged from /api/v1/secret-sources), the batch
// prefetch against /api/v1/secrets:resolve, the synchronous cache read,
// and the export sanitiser. Snipped out of the fragment and run against
// injected stand-ins, as keyring-vars.test.mjs does.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';

const __dirname = dirname(fileURLToPath(import.meta.url));
const SRC = readFileSync(
    resolve(__dirname, '../../../src/Kuestenlogik.Bowire/wwwroot/js/prologue.js'),
    'utf8'
);

// Brace-match the function body, but skip braces that live inside string
// literals, regex literals (e.g. /\{\{keyring\.…\}\}/), and comments —
// prefetchKeyringVars carries a regex whose escaped braces would otherwise
// throw off a naive depth counter.
function extractFn(name, keyword = 'function') {
    const needle = `${keyword} ${name}(`;
    const start = SRC.indexOf(needle);
    assert.ok(start >= 0, `${needle} not found`);
    const open = SRC.indexOf('{', start);
    let depth = 0, i = open, prevSig = '';
    for (; i < SRC.length; i++) {
        const c = SRC[i], n = SRC[i + 1];
        if (c === '/' && n === '/') { i = SRC.indexOf('\n', i); if (i < 0) i = SRC.length; continue; }
        if (c === '/' && n === '*') { i = SRC.indexOf('*/', i + 2) + 1; continue; }
        if (c === '"' || c === "'" || c === '`') { i = skipString(SRC, i, c); prevSig = c; continue; }
        if (c === '/' && '=(,:[!&|?{;'.includes(prevSig)) { i = skipRegex(SRC, i); prevSig = '/'; continue; }
        if (c === '{') depth++;
        else if (c === '}') { depth--; if (depth === 0) { i++; break; } }
        if (!/\s/.test(c)) prevSig = c;
    }
    return SRC.slice(start, i);
}

function skipString(s, i, quote) {
    for (i++; i < s.length; i++) {
        if (s[i] === '\\') { i++; continue; }
        if (s[i] === quote) return i;
    }
    return s.length;
}

function skipRegex(s, i) {
    let inClass = false;
    for (i++; i < s.length; i++) {
        if (s[i] === '\\') { i++; continue; }
        if (s[i] === '[') inClass = true;
        else if (s[i] === ']') inClass = false;
        else if (s[i] === '/' && !inClass) return i;
    }
    return s.length;
}

function makeHarness({ moduleEnabled = true, routes }) {
    const calls = [];
    const toasts = [];
    const fetchImpl = (url, opts) => {
        calls.push({ url, body: opts && opts.body ? JSON.parse(opts.body) : null });
        const route = routes(url, opts && opts.body ? JSON.parse(opts.body) : null);
        if (!route) return Promise.resolve({ ok: false, json: () => Promise.resolve(null) });
        return Promise.resolve({ ok: true, json: () => Promise.resolve(route) });
    };
    const body = `
        var _secretSourceCache = {};
        var _secretSourceInflight = {};
        var _secretSourceReported = {};
        var _secretSourcePrefixes = [];
        var _secretSourcePrefixesLoad = null;
        var _keyringVarsCache = {};
        var config = { prefix: '/bowire' };
        var fetch = fetchImpl;
        function isModuleEnabled(id) { return id === 'secret-sources' && moduleEnabled; }
        function toast(message, kind) { toasts.push({ message: message, kind: kind }); }
        function getWorkspaceSecrets() { return {}; }
        ${extractFn('_escapeSecretPrefix')}
        ${extractFn('secretRefPrefixPattern')}
        ${extractFn('isSecretSourceKey')}
        ${extractFn('resolveSecretSourceVar')}
        ${extractFn('loadSecretSourcePrefixes')}
        ${extractFn('prefetchSecretSourceVars', 'async function')}
        ${extractFn('sanitiseForExport')}
        ${extractFn('_walkAndReplace')}
        return {
            prefetch: prefetchSecretSourceVars,
            load: loadSecretSourcePrefixes,
            resolve: resolveSecretSourceVar,
            isKey: isSecretSourceKey,
            pattern: secretRefPrefixPattern,
            sanitise: sanitiseForExport,
        };
    `;
    const h = new Function('moduleEnabled', 'fetchImpl', 'toasts', body)(moduleEnabled, fetchImpl, toasts);
    return Object.assign(h, { calls, toasts });
}

// Two pages of sources, then values for what is asked.
function hostRoutes(values = {}, errors = {}) {
    return (url, body) => {
        if (url === '/bowire/api/v1/secret-sources?pageSize=100') {
            return { sources: [{ prefix: 'akv' }, { prefix: 'vault' }], nextPageToken: 'p2' };
        }
        if (url === '/bowire/api/v1/secret-sources?pageSize=100&pageToken=p2') {
            return { sources: [{ prefix: 'awssm' }], nextPageToken: '' };
        }
        if (url === '/bowire/api/v1/secrets:resolve') {
            const v = {}, e = {};
            for (const ref of body.references) {
                if (ref in values) v[ref] = values[ref];
                else e[ref] = errors[ref] || 'not found';
            }
            return { values: v, errors: e };
        }
        return null;
    };
}

test('the prefixes are read over every page, once', async () => {
    const h = makeHarness({ routes: hostRoutes() });
    assert.deepEqual(await h.load(), ['akv', 'vault', 'awssm']);
    await h.load();
    assert.equal(h.calls.length, 2);
    assert.ok(h.isKey('vault.secret/app#token'));
    assert.ok(!h.isKey('env.host'));
    assert.equal(h.pattern(), 'secret|keyring|akv|vault|awssm');
});

test('a send reads both spellings in one call and the cache answers after', async () => {
    const h = makeHarness({ routes: hostRoutes({ 'vault.secret/app#token': 't0k', 'awssm.prod/db#pw': 'pw' }) });

    await h.prefetch(['Bearer {{vault.secret/app#token}}', '{"p":"${awssm.prod/db#pw}","h":"{{env.host}}"}']);

    const resolveCalls = h.calls.filter((c) => c.url.endsWith('secrets:resolve'));
    assert.equal(resolveCalls.length, 1);
    assert.deepEqual(resolveCalls[0].body.references.sort(), ['awssm.prod/db#pw', 'vault.secret/app#token']);
    assert.equal(h.resolve('vault.secret/app#token'), 't0k');
    assert.equal(h.resolve('awssm.prod/db#pw'), 'pw');

    await h.prefetch('Bearer {{vault.secret/app#token}}');
    assert.equal(h.calls.filter((c) => c.url.endsWith('secrets:resolve')).length, 1);
});

test('a reference that cannot be read stays a placeholder and is reported once', async () => {
    const missing = '{{vault.…}} needs the package Kuestenlogik.Bowire.Secrets.Vault (HashiCorp Vault), which is not installed.';
    const h = makeHarness({ routes: hostRoutes({}, { 'vault.secret/app#token': missing }) });

    await h.prefetch('{{vault.secret/app#token}}');
    await h.prefetch('{{vault.secret/app#token}}');

    assert.equal(h.resolve('vault.secret/app#token'), null);
    assert.deepEqual(h.toasts, [{ message: '{{vault.secret/app#token}}: ' + missing, kind: 'error' }]);
});

test('nothing is fetched when the module is off or no template has a reference', async () => {
    const off = makeHarness({ moduleEnabled: false, routes: hostRoutes() });
    await off.prefetch('{{vault.secret/app#token}}');
    assert.equal(off.calls.length, 0);

    const plain = makeHarness({ routes: hostRoutes() });
    await plain.prefetch('{"id":1}');
    assert.equal(plain.calls.length, 0);
});

test('a value read from a store is masked at every export boundary', async () => {
    const h = makeHarness({ routes: hostRoutes({ 'vault.secret/app#token': 's3cr3t-value' }) });
    await h.prefetch('{{vault.secret/app#token}}');

    assert.deepEqual(
        h.sanitise({ headers: { Authorization: 'Bearer s3cr3t-value' }, list: ['s3cr3t-value'] }),
        { headers: { Authorization: 'Bearer ***' }, list: ['***'] });
});
