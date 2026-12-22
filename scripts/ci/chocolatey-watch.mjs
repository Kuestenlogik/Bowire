#!/usr/bin/env node
// Look back at the versions `Publish: Chocolatey` pushed, and report the ones moderation refused (#1047).
//
// `chocolatey.yml` ends when `choco push` has handed the package to the community feed. The
// feed's moderation (validation, verification of the install in a clean VM, a virus scan and, for
// some packages, a human reviewer) gives its verdict minutes to days later. A package it refuses
// never reaches `choco install bowire`, while the publish run stays green. This runs on a
// schedule, reads the feed's own record of every bowire version (the NuGet v2 OData feed's
// FindPackagesById, which carries the moderation fields), and turns a refused version into the
// chocolatey tracking issue (.github/actions/publish-failure-issue).
//
// A version still in moderation is left alone; an approved or exempted one raises nothing. Each
// version and reason is reported once: the report carries a marker, and a refusal whose marker the
// open tracking issue already holds is not reported again.
//
// Usage: node scripts/ci/chocolatey-watch.mjs [--package bowire] [--days 21]
//                                             [--feed https://community.chocolatey.org/api/v2]
//                                             [--repo owner/name] [--output <file>]
// Writes `refused=true|false`, `version=` and `hint=` to <file> (default $GITHUB_OUTPUT) and
// prints the same. Exit 0 either way: the tracking issue is the signal, not a red run.
import { appendFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

export const FEED = 'https://community.chocolatey.org/api/v2';

/** The moderation fields of every `<entry>` in one page of the feed's Atom XML, and its next link. */
export function parseFeed(xml) {
  const text = String(xml ?? '');
  const entries = [...text.matchAll(/<entry\b[\s\S]*?<\/entry>/g)].map(([entry]) => {
    const props = {};
    for (const [, name, attrs, value] of entry.matchAll(/<d:(\w+)([^>]*?)(?:\/>|>([\s\S]*?)<\/d:\1>)/g)) {
      props[name] = /m:null="true"/.test(attrs) || value === undefined ? null : decode(value);
    }
    return props;
  });
  const next = /<link\b[^>]*\brel="next"[^>]*\bhref="([^"]+)"/.exec(text) ?? /<link\b[^>]*\bhref="([^"]+)"[^>]*\brel="next"/.exec(text);
  return { entries, next: next ? decode(next[1]) : null };
}

function decode(s) {
  return s.replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&apos;/g, "'").replace(/&amp;/g, '&');
}

const lower = v => String(v ?? '').trim().toLowerCase();

/**
 * The verdict on one version: `approved` (approved or exempted), `refused` (with the reason), or
 * `pending` (still in moderation). Moderation refuses a version by rejecting it, by failing its
 * validation or verification, by flagging it in the virus scan, or by waiting on the maintainer.
 */
export function classify(p) {
  const status = lower(p?.PackageStatus);
  if (status === 'rejected') return { verdict: 'refused', reason: 'Rejected' };
  if (p?.IsApproved === 'true' || p?.IsApproved === true || status === 'approved' || status === 'exempted') return { verdict: 'approved' };
  if (lower(p?.PackageValidationResultStatus) === 'failing') return { verdict: 'refused', reason: 'Validation failing' };
  if (lower(p?.PackageTestResultStatus) === 'failing') return { verdict: 'refused', reason: 'Verification failing' };
  if (lower(p?.PackageScanStatus) === 'flagged') return { verdict: 'refused', reason: 'Scan flagged' };
  if (lower(p?.PackageSubmittedStatus) === 'waiting') return { verdict: 'refused', reason: 'Waiting for maintainer' };
  return { verdict: 'pending' };
}

/** When the feed says a version was published; the feed writes UTC without a zone. Null when it does not say. */
export function publishedAt(p) {
  const s = String(p?.Published ?? '').trim();
  if (!s) return null;
  const at = new Date(/(Z|[+-]\d\d:?\d\d)$/.test(s) ? s : `${s}Z`);
  return Number.isNaN(at.getTime()) ? null : at;
}

/** Whether a version was published since `since`; a version the feed gives no date for counts as recent. */
export const isRecent = (p, since) => { const at = publishedAt(p); return !at || at >= since; };

/**
 * A version as the report may carry it: only the characters a NuGet version uses. Anything else,
 * from a feed that answers with something unexpected, is left out, so nothing the feed sends can
 * add a line or a key to the workflow's outputs.
 */
export const safeVersion = v => (/^[0-9A-Za-z][0-9A-Za-z.+-]{0,63}$/.test(String(v ?? '')) ? String(v) : '');

/** A link the report may carry: https, with no space, quote or angle bracket. Otherwise none. */
export const safeLink = u => (/^https:\/\/[^\s"'<>`]{1,300}$/.test(String(u ?? '')) ? String(u) : '');

/** The refusals among the versions published since `since` (a Date), newest first. */
export function refusalsOf(entries, pkg, since) {
  return entries
    .filter(p => safeVersion(p?.Version) && isRecent(p, since))
    .map(p => ({ p, v: classify(p) }))
    .filter(({ v }) => v.verdict === 'refused')
    .map(({ p, v }) => ({
      version: safeVersion(p.Version),
      reason: v.reason,
      url: `https://community.chocolatey.org/packages/${pkg}/${safeVersion(p.Version)}`,
      testUrl: safeLink(p.PackageTestResultUrl),
    }))
    .sort((a, b) => b.version.localeCompare(a.version, 'en', { numeric: true }));
}

/** The marker a report of this version under this reason carries, so the same refusal is reported once. */
export function refusalMarker(version, reason) {
  const slug = s => String(s).toLowerCase().replace(/[^a-z0-9.]+/g, '-');
  return `<!-- choco-package:${slug(version)}:${slug(reason)} -->`;
}

/** The refusals whose marker `seen` (the tracking issue's body and comments) does not hold yet. */
export function unreported(refusals, seen) {
  const text = String(seen ?? '');
  return refusals.filter(r => !text.includes(refusalMarker(r.version, r.reason)));
}

/** The text that goes into the tracking issue: one entry per refused version, each with its marker. */
export function refusalHint(refusals) {
  const lines = refusals.map(r => [
    refusalMarker(r.version, r.reason),
    `- ${r.url} — **${r.reason}**.`,
    r.testUrl ? `  Verifier log: ${r.testUrl}` : '',
  ].filter(Boolean).join('\n'));
  return [
    'Chocolatey moderation refused the package after the publish run had passed:',
    '',
    ...lines,
    '',
    'Read what the package page and the verifier log name, fix it, then re-run `Publish: Chocolatey` for the version, or answer the moderator on the package page. See packaging/chocolatey/README.md, "When moderation refuses a version".',
  ].join('\n');
}

/** Every entry the feed holds for `pkg`, following the next links (at most `maxPages`). */
export async function readFeed(feed, pkg, { fetchImpl = fetch, maxPages = 20 } = {}) {
  let url = `${feed.replace(/\/$/, '')}/FindPackagesById()?id='${encodeURIComponent(pkg)}'`;
  const entries = [];
  for (let page = 0; url && page < maxPages; page++) {
    const res = await fetchImpl(url, { headers: { accept: 'application/atom+xml' } });
    if (!res.ok) throw new Error(`${url} answered ${res.status}`);
    const parsed = parseFeed(await res.text());
    entries.push(...parsed.entries);
    url = parsed.entries.length ? parsed.next : null;
  }
  return entries;
}

const gh = (...args) => JSON.parse(execFileSync('gh', args, { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 }));

function trackingIssueText(repo) {
  const marker = '<!-- publish-failure:chocolatey -->';
  const issues = gh('api', `repos/${repo}/issues?state=open&per_page=100`);
  const issue = issues.find(i => !i.pull_request && i.body?.includes(marker));
  if (!issue) return '';
  const comments = gh('api', `repos/${repo}/issues/${issue.number}/comments?per_page=100`);
  return [issue.body, ...comments.map(c => c.body)].join('\n');
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  const args = process.argv.slice(2);
  const opt = (name, fallback) => { const i = args.indexOf(name); return i >= 0 ? args[i + 1] : fallback; };
  const pkg = opt('--package', 'bowire');
  const days = Number(opt('--days', '21'));
  const feed = opt('--feed', FEED);
  const repo = opt('--repo', process.env.GITHUB_REPOSITORY);
  const output = opt('--output', process.env.GITHUB_OUTPUT);

  const entries = await readFeed(feed, pkg);
  const since = new Date(Date.now() - days * 86400000);
  for (const p of entries.filter(e => isRecent(e, since))) {
    const v = classify(p);
    console.log(`${pkg} ${p.Version}: ${v.verdict}${v.reason ? ` (${v.reason})` : ''}`);
  }
  const fresh = unreported(refusalsOf(entries, pkg, since), repo ? trackingIssueText(repo) : '');
  const hint = fresh.length ? refusalHint(fresh) : '';
  const version = [...new Set(fresh.map(r => r.version))].join(', ');
  const delimiter = `EOF_${Date.now()}`;
  const out = `refused=${fresh.length > 0}\nversion=${version}\nhint<<${delimiter}\n${hint}\n${delimiter}\n`;
  if (output) appendFileSync(output, out);
  console.log(fresh.length
    ? `${fresh.length} refused Chocolatey version(s) not reported yet:\n${hint}`
    : 'No refused Chocolatey version that is not reported yet.');
}
