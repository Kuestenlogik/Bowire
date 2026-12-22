#!/usr/bin/env node
// Look back at the winget-pkgs PRs a release opened, and report the ones the validator refused (#1047).
//
// `winget.yml` ends when `wingetcreate submit` has opened the PR against microsoft/winget-pkgs.
// Whether Microsoft's validation accepts it arrives minutes to hours later, and a PR left with an
// error is closed after about two weeks. That is how 2.9.1 and 2.10.0 never reached winget while
// every publish run was green. This runs on a schedule, finds the PRs for KuestenLogik.Bowire,
// and turns a refused one into the winget tracking issue (.github/actions/publish-failure-issue).
//
// A PR still being validated is left alone; a merged PR raises nothing. Each PR and label is
// reported once: the report carries a marker, and a refusal whose marker the open tracking issue
// already holds is not reported again.
//
// Usage: node scripts/ci/winget-watch.mjs [--package KuestenLogik.Bowire] [--days 21]
//                                         [--repo owner/name] [--output <file>]
// Writes `refused=true|false`, `version=` and `hint=` to <file> (default $GITHUB_OUTPUT) and
// prints the same. Exit 0 either way: the tracking issue is the signal, not a red run.
import { appendFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

/** Labels the winget-pkgs pipeline puts on a PR it will not merge without the author. */
export const REFUSAL_LABELS = [
  'Needs-Author-Feedback',
  'Validation-Completed-With-Error',
  'Blocking-Issue',
  'Internal-Error',
];

/** Whether a label says the validator refused the PR: one of REFUSAL_LABELS, or any `…-Error`. */
export function isRefusalLabel(name) {
  const n = String(name ?? '');
  return REFUSAL_LABELS.some(l => l.toLowerCase() === n.toLowerCase()) || /-error$/i.test(n);
}

/**
 * The verdict on one winget-pkgs PR (GitHub's REST shape, or a search result with
 * `pull_request.merged_at`): `merged`, `refused` (with the label, or `closed without merge`),
 * or `pending`.
 */
export function classify(pr) {
  const mergedAt = pr?.merged_at ?? pr?.pull_request?.merged_at ?? null;
  if (mergedAt) return { verdict: 'merged' };
  const labels = (pr?.labels ?? []).map(l => (typeof l === 'string' ? l : l?.name)).filter(Boolean);
  if (pr?.state === 'closed') return { verdict: 'refused', label: 'closed without merge', labels };
  const refusal = labels.find(isRefusalLabel);
  return refusal ? { verdict: 'refused', label: refusal, labels } : { verdict: 'pending', labels };
}

/** The version a wingetcreate PR is for: "New version: KuestenLogik.Bowire version 2.10.0" → "2.10.0". */
export function prVersion(title) {
  const m = /\bversion\s+v?(\d+(?:\.\d+)+(?:[-+][0-9A-Za-z.-]+)?)\s*$/i.exec(String(title ?? ''));
  if (m) return m[1];
  const any = /\b(\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?)\b/.exec(String(title ?? ''));
  return any ? any[1] : '';
}

/**
 * What the validator said: the newest comment from a bot (wingetbot, the policy service, …),
 * with its markup escaped, cut to `max` characters. Empty when no bot commented.
 */
export function validatorMessage(comments, max = 600) {
  const bot = [...(comments ?? [])].reverse()
    .find(c => c?.user?.type === 'Bot' || /bot\b|\[bot\]|policy-service/i.test(c?.user?.login ?? ''));
  if (!bot?.body) return '';
  // The message goes into an issue. Markup is escaped, not stripped: stripping tags pass by pass
  // can leave fragments that form a new one ("<scr<b>ipt"), escaping leaves none.
  const text = bot.body
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/\s+/g, ' ')
    .trim();
  return text.length > max ? `${text.slice(0, max - 1)}…` : text;
}

/** The refusals left once a version that reached winget through another PR is taken out. */
export function withoutMergedVersions(refusals, mergedVersions) {
  const merged = new Set(mergedVersions ?? []);
  return refusals.filter(r => !r.version || !merged.has(r.version));
}

/** The marker a report of this PR under this label carries, so the same refusal is reported once. */
export function refusalMarker(number, label) {
  return `<!-- winget-pr:${number}:${String(label).toLowerCase().replace(/[^a-z0-9]+/g, '-')} -->`;
}

/** The refusals whose marker `seen` (the tracking issue's body and comments) does not hold yet. */
export function unreported(refusals, seen) {
  const text = String(seen ?? '');
  return refusals.filter(r => !text.includes(refusalMarker(r.number, r.label)));
}

/** The text that goes into the tracking issue: one entry per refused PR, each with its marker. */
export function refusalHint(refusals) {
  const lines = refusals.map(r => [
    refusalMarker(r.number, r.label),
    `- ${r.url} (${r.version || 'unknown version'}) — **${r.label}**.`,
    r.message ? `  Validator: ${r.message}` : '',
  ].filter(Boolean).join('\n'));
  return [
    'the winget-pkgs validator refused the submission after the publish run had passed:',
    '',
    ...lines,
    '',
    'Fix what it names (a URL that does not resolve, an installer that fails, …), then re-run `Publish: Winget` for the version, or answer on the PR. See packaging/winget/README.md, "When the validator refuses a PR".',
  ].join('\n');
}

const gh = (...args) => JSON.parse(execFileSync('gh', args, { encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 }));

function findRefusals(pkg, days) {
  const since = new Date(Date.now() - days * 86400000).toISOString().slice(0, 10);
  const q = `repo:microsoft/winget-pkgs is:pr in:title "${pkg}" updated:>=${since}`;
  const found = gh('api', '-X', 'GET', 'search/issues', '-f', `q=${q}`, '-f', 'per_page=100').items ?? [];
  const refusals = [];
  const merged = [];
  for (const item of found) {
    if (!String(item.title).includes(pkg)) continue;
    const pr = gh('api', `repos/microsoft/winget-pkgs/pulls/${item.number}`);
    const v = classify(pr);
    console.log(`#${pr.number} ${pr.title}: ${v.verdict}${v.label ? ` (${v.label})` : ''}`);
    if (v.verdict === 'merged') merged.push(prVersion(pr.title));
    if (v.verdict !== 'refused') continue;
    const comments = gh('api', `repos/microsoft/winget-pkgs/issues/${pr.number}/comments?per_page=100`);
    refusals.push({
      number: pr.number, url: pr.html_url, label: v.label,
      version: prVersion(pr.title), message: validatorMessage(comments),
    });
  }
  return withoutMergedVersions(refusals, merged);
}

function trackingIssueText(repo) {
  const marker = '<!-- publish-failure:winget -->';
  const issues = gh('api', `repos/${repo}/issues?state=open&per_page=100`);
  const issue = issues.find(i => !i.pull_request && i.body?.includes(marker));
  if (!issue) return '';
  const comments = gh('api', `repos/${repo}/issues/${issue.number}/comments?per_page=100`);
  return [issue.body, ...comments.map(c => c.body)].join('\n');
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  const args = process.argv.slice(2);
  const opt = (name, fallback) => { const i = args.indexOf(name); return i >= 0 ? args[i + 1] : fallback; };
  const pkg = opt('--package', 'KuestenLogik.Bowire');
  const days = Number(opt('--days', '21'));
  const repo = opt('--repo', process.env.GITHUB_REPOSITORY);
  const output = opt('--output', process.env.GITHUB_OUTPUT);

  const fresh = unreported(findRefusals(pkg, days), repo ? trackingIssueText(repo) : '');
  const hint = fresh.length ? refusalHint(fresh) : '';
  const version = [...new Set(fresh.map(r => r.version).filter(Boolean))].join(', ');
  const delimiter = `EOF_${Date.now()}`;
  const out = `refused=${fresh.length > 0}\nversion=${version}\nhint<<${delimiter}\n${hint}\n${delimiter}\n`;
  if (output) appendFileSync(output, out);
  console.log(fresh.length
    ? `${fresh.length} refused winget-pkgs PR(s) not reported yet:\n${hint}`
    : 'No refused winget-pkgs PR that is not reported yet.');
}
