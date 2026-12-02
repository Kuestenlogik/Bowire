// The release's package pushes. dotnet nuget push gives up on a package
// after 300 s by default; the dotnet tool package took longer than that on
// nuget.org for v2.12.0, and the push of it and every package after it
// stopped. Every push in release.yml takes its timeout from the workflow.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';

const REPO = resolve(dirname(fileURLToPath(import.meta.url)), '../../..');
const release = readFileSync(resolve(REPO, '.github/workflows/release.yml'), 'utf8');

test('the workflow sets a push timeout well above the 300 s default', () => {
    const match = release.match(/^\s+NUGET_PUSH_TIMEOUT:\s*(\d+)\s*$/m);
    assert.ok(match, 'NUGET_PUSH_TIMEOUT is not set in the workflow env');
    assert.ok(Number(match[1]) > 300, `NUGET_PUSH_TIMEOUT is ${match[1]}`);
});

test('every dotnet nuget push passes the timeout', () => {
    const pushes = release.split('\n').filter((l) => /^\s*run:\s*dotnet nuget push /.test(l));
    assert.ok(pushes.length >= 2, 'expected the GitHub Packages and nuget.org pushes');
    for (const push of pushes) {
        assert.match(push, /--timeout "\$\{NUGET_PUSH_TIMEOUT\}"/, push.trim());
    }
});
