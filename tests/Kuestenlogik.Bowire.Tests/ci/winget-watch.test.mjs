// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0
//
// #1047 — 2.9.1 and 2.10.0 never reached winget: the validator refused both PRs because the
// manifest's PublisherUrl did not resolve, and every `Publish: Winget` run was green.
//
// scripts/ci/check-manifest-urls.mjs fails the publish run on a dead manifest URL before a PR
// is opened; scripts/ci/winget-watch.mjs comes back to the PRs afterwards and reports a refusal
// through the winget tracking issue, once per PR and label.

import { describe, it, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { mkdtempSync, writeFileSync, rmSync, mkdirSync, readFileSync } from 'node:fs';
import { execFile } from 'node:child_process';
import { tmpdir } from 'node:os';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { dirname, join, resolve } from 'node:path';

// The script runs as a child against a server in this process, so the child is awaited, never
// run synchronously: spawnSync would block the server it is talking to.
const runScript = (...args) => new Promise(done =>
    execFile(process.execPath, [resolve(REPO, 'scripts/ci/check-manifest-urls.mjs'), ...args], { encoding: 'utf8' },
        (err, stdout, stderr) => done({ status: err ? err.code : 0, stdout, stderr })));

const REPO = resolve(dirname(fileURLToPath(import.meta.url)), '../../..');
const watch = await import(pathToFileURL(resolve(REPO, 'scripts/ci/winget-watch.mjs')).href);
const urls = await import(pathToFileURL(resolve(REPO, 'scripts/ci/check-manifest-urls.mjs')).href);

describe('winget-watch: classify', () => {
    it('leaves a PR still being validated alone', () => {
        assert.equal(watch.classify({ state: 'open', labels: [{ name: 'Azure-Pipeline-Passed' }, { name: 'New-Package' }] }).verdict, 'pending');
    });

    it('raises nothing for a merged PR, whatever its labels', () => {
        assert.equal(watch.classify({ state: 'closed', merged_at: '2026-11-04T00:00:00Z', labels: [{ name: 'Needs-Author-Feedback' }] }).verdict, 'merged');
        assert.equal(watch.classify({ state: 'closed', pull_request: { merged_at: '2026-11-04T00:00:00Z' }, labels: [] }).verdict, 'merged');
    });

    it('reports a validation-error label, and Needs-Author-Feedback', () => {
        assert.deepEqual(
            [watch.classify({ state: 'open', labels: [{ name: 'URL-Validation-Error' }] }).label,
             watch.classify({ state: 'open', labels: [{ name: 'Validation-Executable-Error' }] }).label,
             watch.classify({ state: 'open', labels: ['Needs-Author-Feedback'] }).label],
            ['URL-Validation-Error', 'Validation-Executable-Error', 'Needs-Author-Feedback']);
    });

    it('reports a PR closed without being merged', () => {
        const v = watch.classify({ state: 'closed', merged_at: null, labels: [{ name: 'No-Recent-Activity' }] });
        assert.equal(v.verdict, 'refused');
        assert.equal(v.label, 'closed without merge');
    });
});

describe('winget-watch: what the report says', () => {
    it('reads the version from the wingetcreate PR title', () => {
        assert.equal(watch.prVersion('New version: KuestenLogik.Bowire version 2.10.0'), '2.10.0');
        assert.equal(watch.prVersion('KuestenLogik.Bowire 2.9.1'), '2.9.1');
        assert.equal(watch.prVersion('Something else'), '');
    });

    it('quotes the newest bot comment, its markup escaped', () => {
        const message = watch.validatorMessage([
            { user: { login: 'wingetbot', type: 'Bot' }, body: 'Validation started' },
            { user: { login: 'someone', type: 'User' }, body: 'any news?' },
            { user: { login: 'microsoft-github-policy-service[bot]', type: 'Bot' }, body: '<!-- x -->Validation Pipeline Run <b>failed</b>: URL https://kuestenlogik.com did not resolve' },
        ]);
        assert.equal(message, '&lt;!-- x --&gt;Validation Pipeline Run &lt;b&gt;failed&lt;/b&gt;: URL https://kuestenlogik.com did not resolve');
        assert.equal(watch.validatorMessage([{ user: { type: 'User' }, body: 'hi' }]), '');
        assert.equal(watch.validatorMessage([{ user: { type: 'Bot' }, body: '<scr<b>ipt> & x' }]), '&lt;scr&lt;b&gt;ipt&gt; &amp; x');
        assert.equal(watch.validatorMessage([{ user: { type: 'Bot' }, body: 'x'.repeat(50) }], 10).length, 10);
    });

    it('reports each PR and label once: a marker the tracking issue holds is not reported again', () => {
        const refusals = [
            { number: 457247, label: 'closed without merge', version: '2.9.1', url: 'u1' },
            { number: 470688, label: 'Needs-Author-Feedback', version: '2.10.0', url: 'u2' },
        ];
        const seen = `<!-- publish-failure:winget -->\n${watch.refusalMarker(457247, 'closed without merge')}`;
        assert.deepEqual(watch.unreported(refusals, seen).map(r => r.number), [470688]);
        // A new label on the same PR is a new refusal.
        assert.equal(watch.unreported([{ ...refusals[0], label: 'URL-Validation-Error' }], seen).length, 1);
    });

    it('drops a refusal whose version reached winget through another PR', () => {
        const refusals = [{ number: 1, version: '2.10.0', label: 'closed without merge' }, { number: 2, version: '2.11.0', label: 'closed without merge' }];
        assert.deepEqual(watch.withoutMergedVersions(refusals, ['2.10.0']).map(r => r.number), [2]);
    });

    it('names the PR, the label and the validator message, each under its marker', () => {
        const hint = watch.refusalHint([{ number: 470688, url: 'https://github.com/microsoft/winget-pkgs/pull/470688', label: 'Needs-Author-Feedback', version: '2.10.0', message: 'URL did not resolve' }]);
        assert.match(hint, /<!-- winget-pr:470688:needs-author-feedback -->/);
        assert.match(hint, /pull\/470688 \(2\.10\.0\) — \*\*Needs-Author-Feedback\*\*/);
        assert.match(hint, /Validator: URL did not resolve/);
    });
});

describe('check-manifest-urls', () => {
    let server;
    let base;
    let dir;

    before(async () => {
        server = createServer((req, res) => {
            if (req.url === '/ok') { res.writeHead(200); res.end('ok'); return; }
            if (req.url === '/moved') { res.writeHead(301, { location: '/ok' }); res.end(); return; }
            if (req.url === '/no-head') { res.writeHead(req.method === 'HEAD' ? 405 : 200); res.end(); return; }
            res.writeHead(404); res.end();
        });
        await new Promise(r => server.listen(0, '127.0.0.1', r));
        base = `http://127.0.0.1:${server.address().port}`;
        dir = mkdtempSync(join(tmpdir(), 'bowire-1047-'));
    });

    after(() => {
        server.closeAllConnections();
        server.close();
        rmSync(dir, { recursive: true, force: true });
    });

    it('finds the URLs of a winget manifest and a nuspec', () => {
        const yaml = 'PublisherUrl: https://kuestenlogik.com\nInstallers:\n  - Architecture: x64\n    InstallerUrl: https://github.com/a/b.msi\nDocumentations:\n  - DocumentLabel: Docs\n    DocumentUrl: "https://bowire.io/docs/"\nPublisherUrl: https://kuestenlogik.com\n';
        assert.deepEqual(urls.manifestUrls(yaml), ['https://kuestenlogik.com', 'https://github.com/a/b.msi', 'https://bowire.io/docs/']);
        assert.deepEqual(urls.manifestUrls('<projectUrl>https://bowire.io/</projectUrl><iconUrl> https://x/i.png </iconUrl><id>bowire</id>'),
            ['https://bowire.io/', 'https://x/i.png']);
    });

    it('takes a 2xx after redirects, and a GET where HEAD is refused', async () => {
        assert.equal((await urls.probe(`${base}/ok`)).ok, true);
        assert.equal((await urls.probe(`${base}/moved`)).ok, true);
        assert.equal((await urls.probe(`${base}/no-head`)).ok, true);
        assert.deepEqual(await urls.probe(`${base}/gone`), { ok: false, status: 404, error: '' });
        const dead = await urls.probe('http://127.0.0.1:1/', { timeoutMs: 2000 });
        assert.equal(dead.ok, false);
        assert.equal(dead.status, 0);
    });

    it('fails the run on a manifest with a URL that does not answer, naming it', async () => {
        const manifests = join(dir, 'manifests');
        mkdirSync(manifests);
        writeFileSync(join(manifests, 'KuestenLogik.Bowire.locale.en-US.yaml'), `PublisherUrl: ${base}/gone\nPackageUrl: ${base}/ok\n`);
        writeFileSync(join(manifests, 'KuestenLogik.Bowire.installer.yaml'), `    InstallerUrl: ${base}/moved\n`);

        const run = await runScript(manifests);

        assert.equal(run.status, 1, run.stdout + run.stderr);
        assert.match(run.stdout, new RegExp(`::error file=.*locale\\.en-US\\.yaml::${base}/gone answered 404`));
        assert.doesNotMatch(run.stdout, /\/ok answered|\/moved answered/);
    });

    it('passes when every URL answers', async () => {
        const file = join(dir, 'bowire.nuspec');
        writeFileSync(file, `<projectUrl>${base}/ok</projectUrl><docsUrl>${base}/moved</docsUrl>`);
        const run = await runScript(file);
        assert.equal(run.status, 0, run.stdout + run.stderr);
        assert.match(run.stdout, /All 2 manifest URL\(s\) in 1 file\(s\) answer with a 2xx/);
    });
});

describe('the workflows', () => {
    const winget = readFileSync(resolve(REPO, '.github/workflows/winget.yml'), 'utf8');
    const chocolatey = readFileSync(resolve(REPO, '.github/workflows/chocolatey.yml'), 'utf8');
    const watchYml = readFileSync(resolve(REPO, '.github/workflows/winget-watch.yml'), 'utf8');

    it('check the manifest URLs before anything is submitted', () => {
        assert.ok(winget.indexOf('check-manifest-urls.mjs') > 0);
        assert.ok(winget.indexOf('check-manifest-urls.mjs') < winget.indexOf('wingetcreate.exe submit'));
        assert.ok(chocolatey.indexOf('check-manifest-urls.mjs') > 0);
        assert.ok(chocolatey.indexOf('check-manifest-urls.mjs') < chocolatey.indexOf('- name: choco push'));
    });

    it('watch the winget PRs on a schedule and report through the tracking issue', () => {
        assert.match(watchYml, /schedule:\s*\n\s*- cron:/);
        assert.match(watchYml, /workflow_dispatch:/);
        assert.match(watchYml, /node scripts\/ci\/winget-watch\.mjs/);
        assert.match(watchYml, /if: steps\.watch\.outputs\.refused == 'true'[\s\S]*uses: \.\/\.github\/actions\/publish-failure-issue[\s\S]*channel: winget/);
    });
});
