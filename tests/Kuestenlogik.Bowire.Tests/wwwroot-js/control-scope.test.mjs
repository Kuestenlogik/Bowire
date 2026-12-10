// The control module's scripts are spliced into the core bundle: one scope.
// A function declared twice there is not an error but a silent override —
// the later declaration wins for every caller (#1188: the cockpit picker and
// the list-entry picker of a value path shared one name, and every path with
// a [..] read nothing in the workbench while the unit tests passed).

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const controlDir = resolve(here, '../../../src/Kuestenlogik.Bowire.Control/wwwroot/js');
const coreDir = resolve(here, '../../../src/Kuestenlogik.Bowire/wwwroot/js');

// Top-level declarations only: they start a line without indentation.
const declared = (dir) => readdirSync(dir).filter((f) => f.endsWith('.js')).flatMap((file) =>
    [...readFileSync(resolve(dir, file), 'utf8').matchAll(/^(?:async\s+)?function\s*\*?\s*([A-Za-z_$][\w$]*)\s*\(/gm)]
        .map((m) => ({ name: m[1], file })));

test('no function of the control scripts is declared twice in the bundle scope', () => {
    const seen = new Map();
    const clashes = [];
    for (const d of declared(controlDir)) {
        if (seen.has(d.name)) clashes.push(`${d.name}: ${seen.get(d.name)} and ${d.file}`);
        else seen.set(d.name, d.file);
    }
    for (const d of declared(coreDir)) {
        if (seen.has(d.name)) clashes.push(`${d.name}: ${seen.get(d.name)} and core ${d.file}`);
    }
    assert.deepEqual(clashes, []);
});
