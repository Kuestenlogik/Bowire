// #44 — every published Bowire container up to 2.20.0 exited at start.
// The SDK builds the entrypoint by appending the assembly name to
// ContainerWorkingDirectory, so "/app" gave "dotnet /appbowire.dll"; and the
// multi-arch publish release.yml uses cuts an environment value at its first
// ':', so ASPNETCORE_URLS=http://+:5080 arrived as "http".
//
// The container-image workflow starts a real image; these checks keep the
// two shapes out of the project file on every build, Docker or not.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';

const REPO = resolve(dirname(fileURLToPath(import.meta.url)), '../../..');
// Comments may quote the broken values, so only the text outside them counts.
function withoutComments(xml) {
    let kept = '';
    let at = 0;
    for (;;) {
        const open = xml.indexOf('<!--', at);
        if (open < 0) return kept + xml.slice(at);
        kept += xml.slice(at, open);
        const close = xml.indexOf('-->', open + 4);
        if (close < 0) return kept;
        at = close + 3;
    }
}

const csproj = withoutComments(
    readFileSync(resolve(REPO, 'src/Kuestenlogik.Bowire.Tool/Kuestenlogik.Bowire.Tool.csproj'), 'utf8'));

describe('Bowire container image configuration', () => {
    it('ends the working directory with a slash, so the entrypoint path is whole', () => {
        const match = csproj.match(/<ContainerWorkingDirectory>([^<]*)<\/ContainerWorkingDirectory>/);
        assert.ok(match, 'ContainerWorkingDirectory is set');
        assert.ok(match[1].endsWith('/'), `ContainerWorkingDirectory "${match[1]}" must end with "/"`);
    });

    it('sets no environment value with a colon, which the multi-arch publish cuts off', () => {
        const values = [...csproj.matchAll(/<ContainerEnvironmentVariable\s+Include="([^"]+)"\s+Value="([^"]*)"/g)];
        assert.ok(values.length > 0, 'the image sets environment variables');
        for (const [, name, value] of values) {
            assert.ok(!value.includes(':'), `${name}="${value}" contains ':'`);
        }
    });

    it('listens on the port it exposes', () => {
        const port = csproj.match(/<ContainerPort\s+Include="(\d+)"/)?.[1];
        const httpPorts = csproj.match(/<ContainerEnvironmentVariable\s+Include="ASPNETCORE_HTTP_PORTS"\s+Value="(\d+)"/)?.[1];
        assert.equal(httpPorts, port);
    });
});
