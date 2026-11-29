#!/usr/bin/env node
// The assemblies docfx documents, each once.
//
// Every project's Release folder carries its own assembly and a copy of each
// one it depends on. Globbing them all (artifacts/bin/Kuestenlogik.Bowire*/
// Release/Kuestenlogik.Bowire*.dll) handed docfx 631 files for 118 assemblies,
// Kuestenlogik.Bowire.dll 68 times, and docfx's metadata step peaked at 16.8 GB:
// beyond a hosted Linux runner, which then stopped with "The runner has
// received a shutdown signal" (the 2.11.0 release, the docs workflow).
//
// This copies each documented project's own assembly and XML docs into
// artifacts/docfx-input/api, and one copy of every other assembly beside them
// into artifacts/docfx-input/refs, which docs/docfx*.json name as references.
//
// Usage: node scripts/ci/docfx-inputs.mjs   (after a Release build)
import { cpSync, existsSync, mkdirSync, readdirSync, rmSync } from 'node:fs';
import { join } from 'node:path';

const bin = 'artifacts/bin';
const out = 'artifacts/docfx-input';
const api = join(out, 'api');
const refs = join(out, 'refs');

// Not documented: tests and their helpers, the bundles, and the tool (an executable, not an API).
const excluded = [
  /\.Tests?(\.|$)/, /^Kuestenlogik\.Bowire\.SidecarFake$/, /^Kuestenlogik\.Bowire\.IntegrationTests$/,
  /^Kuestenlogik\.Bowire\.Testing/, /^Kuestenlogik\.Bowire\.Bundle\./, /^Kuestenlogik\.Bowire\.Tool$/,
];

/** The configuration folder of a project's output, whatever its case on this file system. */
function releaseDir(project) {
  const dir = join(bin, project);
  const name = readdirSync(dir).find(d => d.toLowerCase() === 'release');
  return name ? join(dir, name) : null;
}

rmSync(out, { recursive: true, force: true });
mkdirSync(api, { recursive: true });
mkdirSync(refs, { recursive: true });

const own = new Set();
const projects = readdirSync(bin).filter(p => p.startsWith('Kuestenlogik.Bowire') && !excluded.some(x => x.test(p)));
for (const project of projects) {
  const dir = releaseDir(project);
  if (!dir || !existsSync(join(dir, `${project}.dll`))) continue;
  cpSync(join(dir, `${project}.dll`), join(api, `${project}.dll`));
  if (existsSync(join(dir, `${project}.xml`))) cpSync(join(dir, `${project}.xml`), join(api, `${project}.xml`));
  own.add(`${project}.dll`);
}

// Every other assembly once, from any project's folder: the references docfx resolves types against.
let references = 0;
for (const project of readdirSync(bin)) {
  const dir = releaseDir(project);
  if (!dir) continue;
  for (const file of readdirSync(dir)) {
    if (!file.endsWith('.dll') || own.has(file) || existsSync(join(refs, file))) continue;
    cpSync(join(dir, file), join(refs, file));
    references++;
  }
}

if (own.size === 0) {
  console.error(`No documented assembly under ${bin}: build Release first.`);
  process.exit(1);
}
console.log(`docfx inputs: ${own.size} assemblies to document, ${references} references.`);
