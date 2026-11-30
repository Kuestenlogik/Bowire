// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0
//
// #1073 — the Linux tray item's icon as StatusNotifierItem pixmaps: raw
// ARGB32 in network byte order (A, R, G, B per pixel), one file per size,
// embedded by Kuestenlogik.Bowire.Desktop. Made from the app icon, so a
// new icon is one run of this script:
//
//   node scripts/desktop/tray-pixmaps.mjs
//
// --check exits 1 when a committed file differs from what the icon gives.

import sharp from 'sharp';
import { readFile, writeFile, mkdir } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
const source = path.join(root, 'images', 'bowire_app_256.png');
const outDir = path.join(root, 'src', 'Kuestenlogik.Bowire.Desktop', 'Resources');
const sizes = [22, 32, 48, 64];
const check = process.argv.includes('--check');

await mkdir(outDir, { recursive: true });
let stale = 0;
for (const size of sizes) {
  const { data } = await sharp(source)
    .resize(size, size, { fit: 'contain', background: { r: 0, g: 0, b: 0, alpha: 0 } })
    .ensureAlpha()
    .raw()
    .toBuffer({ resolveWithObject: true });
  const argb = Buffer.alloc(size * size * 4);
  for (let i = 0; i < size * size; i++) {
    argb[i * 4] = data[i * 4 + 3];
    argb[i * 4 + 1] = data[i * 4];
    argb[i * 4 + 2] = data[i * 4 + 1];
    argb[i * 4 + 3] = data[i * 4 + 2];
  }
  const file = path.join(outDir, `tray-${size}.argb`);
  if (check) {
    const current = await readFile(file).catch(() => null);
    if (!current || !current.equals(argb)) { console.error(`stale: ${path.relative(root, file)}`); stale++; }
  } else {
    await writeFile(file, argb);
    console.log(`${path.relative(root, file)} (${size}x${size})`);
  }
}
if (stale) process.exit(1);
