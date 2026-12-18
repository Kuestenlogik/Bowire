// #1184 — the release waits for nuget.org to index the release before it
// dispatches the sibling cascade. At v2.14.0 it gated only on the contract
// package; the tool package stayed unresolvable for over 25 minutes, so the
// SDK repos installed the previous host and their e2e failed.
//
// These tests run the ACTUAL shell of the "Wait for nuget.org to index the
// release" step, extracted from release.yml, with `curl` replaced by a stub
// that serves flat-container index files from a temporary directory.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, mkdirSync, writeFileSync, rmSync, mkdtempSync, chmodSync } from 'node:fs';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { dirname, resolve, join } from 'node:path';
import { tmpdir } from 'node:os';

const REPO = resolve(dirname(fileURLToPath(import.meta.url)), '../../..');
const release = readFileSync(resolve(REPO, '.github/workflows/release.yml'), 'utf8');

function extractStep(name) {
    const lines = release.split('\n');
    const start = lines.findIndex((l) => l.trim() === `- name: ${name}`);
    assert.ok(start >= 0, `step "${name}" not found`);
    const indent = lines[start].indexOf('-');
    let end = start + 1;
    while (end < lines.length && !(lines[end].trim() !== '' && lines[end].indexOf(lines[end].trim()) <= indent)) end++;
    const step = lines.slice(start, end);
    const env = {};
    const envAt = step.findIndex((l) => l.trim() === 'env:');
    for (let i = envAt + 1; envAt >= 0 && i < step.length && /^\s+[A-Z_]+:/.test(step[i]); i++) {
        const [, key, value] = step[i].match(/^\s+([A-Z_]+):\s*(.*)$/);
        env[key] = value;
    }
    const runAt = step.findIndex((l) => l.trim() === 'run: |');
    assert.ok(runAt >= 0, 'step has no run block');
    const body = step.slice(runAt + 1);
    const bodyIndent = body[0].length - body[0].trimStart().length;
    const script = body.map((l) => l.slice(bodyIndent)).join('\n');
    return { env, script };
}

const WAIT = extractStep('Wait for nuget.org to index the release');

function run({ indexed, version = '2.19.0' }) {
    const dir = mkdtempSync(join(tmpdir(), 'nuget-wait-'));
    try {
        const feed = join(dir, 'feed');
        for (const [id, versions] of Object.entries(indexed)) {
            mkdirSync(join(feed, id), { recursive: true });
            writeFileSync(join(feed, id, 'index.json'), JSON.stringify({ versions }));
        }
        const bin = join(dir, 'bin');
        mkdirSync(bin);
        // Serve "<NUGET_FLAT>/<id>/index.json?t=N" from the feed directory;
        // a missing file fails like a 404 under curl -f. Every request is logged.
        writeFileSync(join(bin, 'curl'), `#!/usr/bin/env bash
url="\${@: -1}"; path="\${url%%\\?*}"; path="\${path#"$NUGET_FLAT"}"
echo "$path" >> "${join(dir, 'requests.log')}"
cat "${feed}$path" 2>/dev/null || exit 22
`);
        chmodSync(join(bin, 'curl'), 0o755);
        const result = spawnSync('bash', ['-eo', 'pipefail', '-c', WAIT.script], {
            encoding: 'utf8',
            env: {
                ...process.env,
                PATH: `${bin}:${process.env.PATH}`,
                NEW_V: version,
                NUGET_FLAT: 'https://nuget.test/flat',
                NUGET_WAIT_IDS: WAIT.env.NUGET_WAIT_IDS,
                NUGET_WAIT_POLL: '0',
                NUGET_WAIT_CEILING: '1',
            },
        });
        let requests = '';
        try { requests = readFileSync(join(dir, 'requests.log'), 'utf8'); } catch { /* none */ }
        return { ...result, requests };
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
}

describe('release: wait for nuget.org before the cascade', () => {
    it('waits for the contract package and the tool package', () => {
        assert.deepEqual(WAIT.env.NUGET_WAIT_IDS.split(/\s+/), ['kuestenlogik.bowire', 'kuestenlogik.bowire.tool']);
    });

    it('passes without a warning once both packages list the version', () => {
        const r = run({ indexed: {
            'kuestenlogik.bowire': ['2.18.0', '2.19.0'],
            'kuestenlogik.bowire.tool': ['2.18.0', '2.19.0'],
        } });
        assert.equal(r.status, 0, r.stderr);
        assert.doesNotMatch(r.stdout, /::warning::/);
        assert.match(r.stdout, /resolves kuestenlogik\.bowire 2\.19\.0/);
        assert.match(r.stdout, /resolves kuestenlogik\.bowire\.tool 2\.19\.0/);
        assert.match(r.requests, /\/kuestenlogik\.bowire\.tool\/index\.json/);
    });

    it('keeps polling the tool package after the contract package is indexed', () => {
        const r = run({ indexed: {
            'kuestenlogik.bowire': ['2.19.0'],
            'kuestenlogik.bowire.tool': ['2.18.0'],
        } });
        assert.equal(r.status, 0, r.stderr);
        assert.match(r.stdout, /kuestenlogik\.bowire\.tool not indexed yet/);
        assert.match(r.stdout, /::warning::kuestenlogik\.bowire\.tool 2\.19\.0 still not indexed/);
        assert.doesNotMatch(r.stdout, /resolves kuestenlogik\.bowire\.tool/);
        const toolPolls = r.requests.split('\n').filter((l) => l.includes('.tool/')).length;
        assert.ok(toolPolls > 1, `polled the tool index ${toolPolls} time(s)`);
    });

    it('does not take a prefix match for the version', () => {
        const r = run({ indexed: {
            'kuestenlogik.bowire': ['2.19.0'],
            'kuestenlogik.bowire.tool': ['2.19.0-rc.1', '2.19.01'],
        } });
        assert.match(r.stdout, /::warning::kuestenlogik\.bowire\.tool 2\.19\.0 still not indexed/);
    });
});
