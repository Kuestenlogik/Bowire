#!/usr/bin/env node
// Every URL in the rendered package manifests answers with a 2xx after redirects (#1047).
//
// 2.9.1 and 2.10.0 never reached winget: the manifest's PublisherUrl did not resolve, the
// winget validator refused both PRs minutes after `wingetcreate submit` had reported success,
// and the publish run stayed green. A dead URL is known before the PR is opened, so the
// publish workflow checks the manifests it rendered and fails there instead.
//
// Usage: node scripts/ci/check-manifest-urls.mjs <dir-or-file>... [--timeout <seconds>]
// Exit 1 when a URL does not answer with a 2xx; each one is printed as a ::error:: line.
import { readFileSync, readdirSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

/**
 * The URLs a winget manifest (`…Url: <url>`, YAML) or a nuspec (`<…Url>url</…Url>`) names,
 * each once, in order. Placeholders that were never substituted (`__VERSION__`) are kept, so
 * the check fails on them rather than skipping them.
 */
export function manifestUrls(text) {
  const urls = [];
  const yaml = /^\s*(?:-\s+)?[A-Za-z]*Url:\s*['"]?(https?:\/\/[^\s'"#]+)/gm;
  const xml = /<([A-Za-z]*Url)>\s*(https?:\/\/[^<\s]+)\s*<\/\1>/g;
  for (const m of String(text ?? '').matchAll(yaml)) urls.push(m[1]);
  for (const m of String(text ?? '').matchAll(xml)) urls.push(m[2]);
  return [...new Set(urls)];
}

/** The manifest files under the given paths: *.yaml, *.yml and *.nuspec, recursively. */
export function manifestFiles(paths) {
  const files = [];
  const walk = (p) => {
    if (statSync(p).isDirectory()) {
      for (const name of readdirSync(p).sort()) walk(join(p, name));
    } else if (/\.(ya?ml|nuspec)$/i.test(p)) {
      files.push(p);
    }
  };
  for (const p of paths) walk(p);
  return files;
}

/**
 * Whether the URL answers with a 2xx after redirects. HEAD first; some servers
 * refuse HEAD (405, 403) and answer GET, so a non-2xx HEAD is retried as GET. Resolves to
 * `{ ok, status, error }`.
 */
export async function probe(url, { timeoutMs = 20000, fetchImpl = fetch } = {}) {
  let last = { ok: false, status: 0, error: '' };
  for (const method of ['HEAD', 'GET']) {
    try {
      const res = await fetchImpl(url, { method, redirect: 'follow', signal: AbortSignal.timeout(timeoutMs) });
      if (method === 'GET') await res.body?.cancel?.();
      last = { ok: res.status >= 200 && res.status < 300, status: res.status, error: '' };
      if (last.ok) return last;
    } catch (err) {
      last = { ok: false, status: 0, error: err?.cause?.code || err?.cause?.message || err?.message || String(err) };
    }
  }
  return last;
}

/** Probe every URL of every manifest file; the failures, as `{ file, url, status, error }`. */
export async function checkManifests(paths, options = {}) {
  const failures = [];
  const seen = new Map();
  for (const file of manifestFiles(paths)) {
    for (const url of manifestUrls(readFileSync(file, 'utf8'))) {
      if (!seen.has(url)) seen.set(url, probe(url, options));
      const result = await seen.get(url);
      if (!result.ok) failures.push({ file, url, status: result.status, error: result.error });
    }
  }
  return failures;
}

/** One line per failure, as a GitHub Actions error annotation. */
export function describeFailure(f) {
  const why = f.status ? `answered ${f.status}` : `did not answer (${f.error || 'no response'})`;
  return `::error file=${f.file}::${f.url} ${why} — the package validator refuses a manifest whose URLs do not resolve (#1047).`;
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  const args = process.argv.slice(2);
  const at = args.indexOf('--timeout');
  const timeoutMs = at >= 0 ? Number(args.splice(at, 2)[1]) * 1000 : 20000;
  if (args.length === 0) {
    console.error('usage: check-manifest-urls.mjs <dir-or-file>... [--timeout <seconds>]');
    process.exit(2);
  }
  const files = manifestFiles(args);
  const failures = await checkManifests(args, { timeoutMs });
  for (const f of failures) console.log(describeFailure(f));
  const count = files.reduce((n, f) => n + manifestUrls(readFileSync(f, 'utf8')).length, 0);
  console.log(failures.length === 0
    ? `All ${count} manifest URL(s) in ${files.length} file(s) answer with a 2xx.`
    : `${failures.length} manifest URL(s) do not answer with a 2xx.`);
  process.exit(failures.length === 0 ? 0 : 1);
}
