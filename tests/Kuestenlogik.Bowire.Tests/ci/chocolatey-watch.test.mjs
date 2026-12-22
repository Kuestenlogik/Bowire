// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0
//
// #1047 — a package Chocolatey moderation refuses never reaches `choco install bowire`, while the
// `Publish: Chocolatey` run that pushed it stays green. scripts/ci/chocolatey-watch.mjs reads the
// feed's moderation fields afterwards and reports a refusal through the chocolatey tracking
// issue, once per version and reason. The feed's shape is the one community.chocolatey.org
// returned for bowire 2.19.0 (FindPackagesById, NuGet v2 OData, Atom XML).

import { describe, it, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createServer } from 'node:http';
import { readFileSync } from 'node:fs';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { dirname, resolve } from 'node:path';

const REPO = resolve(dirname(fileURLToPath(import.meta.url)), '../../..');
const watch = await import(pathToFileURL(resolve(REPO, 'scripts/ci/chocolatey-watch.mjs')).href);

// One entry as the feed writes it; `over` replaces or adds moderation fields.
function entry(version, over = {}) {
    const props = {
        Version: version,
        Published: '2026-12-21T23:48:11.113',
        IsApproved: 'true',
        PackageStatus: 'Approved',
        PackageSubmittedStatus: 'Ready',
        PackageTestResultUrl: 'https://gist.github.com/choco-bot/9a82d8d7ee98498da907d6609b5929fc',
        PackageTestResultStatus: 'Passing',
        PackageValidationResultStatus: 'Passing',
        PackageReviewer: null,
        PackageScanStatus: 'NotFlagged',
        ...over,
    };
    const typed = { IsApproved: ' m:type="Edm.Boolean"', Published: ' m:type="Edm.DateTime"' };
    const xml = Object.entries(props).map(([k, v]) => v === null
        ? `<d:${k} m:null="true" />`
        : `<d:${k}${typed[k] ?? ''}>${String(v).replace(/&/g, '&amp;')}</d:${k}>`).join('');
    return `<entry><id>https://community.chocolatey.org/api/v2/Packages(Id='bowire',Version='${version}')</id>`
        + `<title type="text">bowire</title><m:properties>${xml}</m:properties></entry>`;
}

const page = (entries, next) => '<?xml version="1.0" encoding="utf-8"?>'
    + '<feed xml:base="https://community.chocolatey.org/api/v2/" xmlns="http://www.w3.org/2005/Atom" '
    + 'xmlns:d="http://schemas.microsoft.com/ado/2007/08/dataservices" xmlns:m="http://schemas.microsoft.com/ado/2007/08/dataservices/metadata">'
    + '<title type="text">FindPackagesById</title>' + entries.join('')
    + (next ? `<link rel="next" href="${next.replace(/&/g, '&amp;')}" />` : '') + '</feed>';

const props = (version, over) => watch.parseFeed(page([entry(version, over)])).entries[0];

describe('chocolatey-watch: reading the feed', () => {
    it('reads the moderation fields of each entry, a null as null', () => {
        const { entries, next } = watch.parseFeed(page([entry('2.19.0'), entry('2.18.0')]));
        assert.equal(entries.length, 2);
        assert.equal(entries[0].Version, '2.19.0');
        assert.equal(entries[0].PackageStatus, 'Approved');
        assert.equal(entries[0].IsApproved, 'true');
        assert.equal(entries[0].PackageReviewer, null);
        assert.equal(next, null);
    });

    it('follows the next link, with its query decoded', () => {
        const { next } = watch.parseFeed(page([entry('2.19.0')], "https://x/api/v2/FindPackagesById?id='bowire'&$skiptoken='bowire','2.9.0'"));
        assert.equal(next, "https://x/api/v2/FindPackagesById?id='bowire'&$skiptoken='bowire','2.9.0'");
    });

    it('takes the feed\'s published time as UTC', () => {
        assert.equal(watch.publishedAt({ Published: '2026-12-21T23:48:11.113' }).toISOString(), '2026-12-21T23:48:11.113Z');
        assert.equal(watch.publishedAt({ Published: '' }), null);
    });
});

describe('chocolatey-watch: classify', () => {
    it('raises nothing for an approved or exempted version', () => {
        assert.equal(watch.classify(props('2.19.0')).verdict, 'approved');
        assert.equal(watch.classify(props('2.19.0', { IsApproved: 'false', PackageStatus: 'Exempted' })).verdict, 'approved');
    });

    it('leaves a version still in moderation alone', () => {
        assert.equal(watch.classify(props('2.20.0', {
            IsApproved: 'false', PackageStatus: 'Submitted', PackageSubmittedStatus: 'Pending',
            PackageTestResultStatus: 'Pending', PackageValidationResultStatus: 'Pending', PackageScanStatus: 'NotFlagged',
        })).verdict, 'pending');
        assert.equal(watch.classify(props('2.20.0', { IsApproved: 'false', PackageStatus: 'Submitted', PackageTestResultStatus: null })).verdict, 'pending');
    });

    it('reports a rejected version, a failing validation or verification, a flagged scan, and a moderator waiting', () => {
        const waiting = { IsApproved: 'false', PackageStatus: 'Submitted' };
        assert.deepEqual([
            watch.classify(props('2.20.0', { IsApproved: 'false', PackageStatus: 'Rejected' })).reason,
            watch.classify(props('2.20.0', { ...waiting, PackageValidationResultStatus: 'Failing' })).reason,
            watch.classify(props('2.20.0', { ...waiting, PackageTestResultStatus: 'Failing' })).reason,
            watch.classify(props('2.20.0', { ...waiting, PackageScanStatus: 'Flagged' })).reason,
            watch.classify(props('2.20.0', { ...waiting, PackageSubmittedStatus: 'Waiting' })).reason,
        ], ['Rejected', 'Validation failing', 'Verification failing', 'Scan flagged', 'Waiting for maintainer']);
    });
});

describe('chocolatey-watch: what the report says', () => {
    const since = new Date('2026-12-01T00:00:00Z');
    const failing = { IsApproved: 'false', PackageStatus: 'Submitted', PackageTestResultStatus: 'Failing' };

    it('reports only versions published in the window, newest first, with the package page and the verifier log', () => {
        const { entries } = watch.parseFeed(page([
            entry('2.9.0', { ...failing, Published: '2026-11-01T00:00:00' }),
            entry('2.19.0'),
            entry('2.10.0', { IsApproved: 'false', PackageStatus: 'Rejected', Published: '2026-12-02T00:00:00' }),
            entry('2.20.0', { ...failing, Published: '2026-12-22T01:00:00' }),
        ]));
        const refusals = watch.refusalsOf(entries, 'bowire', since);
        assert.deepEqual(refusals.map(r => [r.version, r.reason]), [['2.20.0', 'Verification failing'], ['2.10.0', 'Rejected']]);
        assert.equal(refusals[0].url, 'https://community.chocolatey.org/packages/bowire/2.20.0');
        assert.equal(refusals[0].testUrl, 'https://gist.github.com/choco-bot/9a82d8d7ee98498da907d6609b5929fc');
    });

    it('links no verifier log that is not https', () => {
        const { entries } = watch.parseFeed(page([entry('2.20.0', { ...failing, PackageTestResultUrl: 'javascript:alert(1)' })]));
        assert.equal(watch.refusalsOf(entries, 'bowire', since)[0].testUrl, '');
    });

    it('carries nothing from the feed that could add a line or a key to the workflow outputs', () => {
        const { entries } = watch.parseFeed(page([
            entry('2.20.0\nrefused=false', failing),
            entry('2.21.0', { ...failing, PackageTestResultUrl: 'https://x/log\nhint<<EOF' }),
        ]));
        const refusals = watch.refusalsOf(entries, 'bowire', since);
        assert.deepEqual(refusals.map(r => [r.version, r.testUrl]), [['2.21.0', '']]);
        assert.equal(watch.safeVersion('2.20.0-rc.1+build'), '2.20.0-rc.1+build');
        assert.equal(watch.safeLink('https://gist.github.com/choco-bot/9a82'), 'https://gist.github.com/choco-bot/9a82');
    });

    it('reports each version and reason once: a marker the tracking issue holds is not reported again', () => {
        const refusals = [{ version: '2.20.0', reason: 'Verification failing' }, { version: '2.20.0', reason: 'Rejected' }];
        const seen = `earlier report\n${watch.refusalMarker('2.20.0', 'Verification failing')}`;
        assert.deepEqual(watch.unreported(refusals, seen).map(r => r.reason), ['Rejected']);
        assert.equal(watch.refusalMarker('2.20.0', 'Waiting for maintainer'), '<!-- choco-package:2.20.0:waiting-for-maintainer -->');
    });

    it('names the version, the reason and the log, each under its marker, and what to do', () => {
        const hint = watch.refusalHint([{ version: '2.20.0', reason: 'Verification failing',
            url: 'https://community.chocolatey.org/packages/bowire/2.20.0', testUrl: 'https://gist.github.com/x' }]);
        assert.match(hint, /<!-- choco-package:2\.20\.0:verification-failing -->\n- https:\/\/community\.chocolatey\.org\/packages\/bowire\/2\.20\.0 — \*\*Verification failing\*\*\.\n  Verifier log: https:\/\/gist\.github\.com\/x/);
        assert.match(hint, /When moderation refuses a version/);
    });
});

describe('chocolatey-watch: against a feed', () => {
    let server;
    let base;
    const asked = [];

    before(async () => {
        server = createServer((req, res) => {
            asked.push(decodeURIComponent(req.url));
            res.writeHead(200, { 'content-type': 'application/atom+xml' });
            if (req.url.includes('skiptoken')) res.end(page([entry('2.18.0', { IsApproved: 'false', PackageStatus: 'Rejected' })], `${base}/api/v2/FindPackagesById()?id='bowire'&$skiptoken=2`));
            else res.end(page([entry('2.19.0')], `${base}/api/v2/FindPackagesById()?id='bowire'&$skiptoken=1`));
        });
        await new Promise(r => server.listen(0, '127.0.0.1', r));
        base = `http://127.0.0.1:${server.address().port}`;
    });

    after(() => { server.closeAllConnections(); server.close(); });

    it('follows the next links, up to maxPages', async () => {
        const entries = await watch.readFeed(`${base}/api/v2/`, 'bowire', { maxPages: 5 });
        assert.deepEqual(entries.map(e => e.Version), ['2.19.0', ...Array(4).fill('2.18.0')]);
        assert.equal(asked[0], "/api/v2/FindPackagesById()?id='bowire'");
        assert.equal(watch.refusalsOf(entries.slice(0, 2), 'bowire', new Date(0))[0].reason, 'Rejected');
    });

    it('fails on a feed that does not answer', async () => {
        await assert.rejects(watch.readFeed(`${base}/api/v2`, 'bowire', { fetchImpl: async () => ({ ok: false, status: 503 }) }), /answered 503/);
    });
});

describe('the workflow', () => {
    const yml = readFileSync(resolve(REPO, '.github/workflows/chocolatey-watch.yml'), 'utf8');

    it('watches the feed on a schedule and reports through the chocolatey tracking issue', () => {
        assert.match(yml, /schedule:/);
        assert.match(yml, /workflow_dispatch:/);
        assert.match(yml, /node scripts\/ci\/chocolatey-watch\.mjs --package bowire/);
        assert.match(yml, /uses: \.\/\.github\/actions\/publish-failure-issue/);
        assert.match(yml, /channel: chocolatey/);
        assert.match(yml, /issues: write/);
    });
});
