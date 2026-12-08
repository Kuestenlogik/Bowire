// #1149 — serviceDisplayName(): a service's short name in the sidebar, the
// main pane's breadcrumb, favourites and history.
//
// The sidebar used to take the text after the last dot, so the Socket.IO
// plugin's service `Socket.IO` showed as `IO`. Only a package prefix may go;
// a name a plugin gave as a whole stays.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';

const __dirname = dirname(fileURLToPath(import.meta.url));
const SRC = readFileSync(
    resolve(__dirname, '../../../src/Kuestenlogik.Bowire/wwwroot/js/helpers.js'),
    'utf8'
);

/** serviceDisplayName(), by matching braces from its signature. */
function load() {
    const start = SRC.indexOf('function serviceDisplayName(name, pkg)');
    assert.ok(start >= 0, 'serviceDisplayName() not found in helpers.js');
    const open = SRC.indexOf('{', start);
    let depth = 0, i = open;
    for (; i < SRC.length; i++) {
        if (SRC[i] === '{') depth++;
        else if (SRC[i] === '}') { depth--; if (depth === 0) { i++; break; } }
    }
    return new Function(SRC.slice(start, i) + '\nreturn serviceDisplayName;')();
}

const serviceDisplayName = load();

test('a proto-style full name drops its package', () => {
    assert.equal(serviceDisplayName('harbor.HarborService', 'harbor'), 'HarborService');
    assert.equal(serviceDisplayName('harbor.v1.HarborService', 'harbor.v1'), 'HarborService');
});

test('a name the plugin gave as a whole stays whole', () => {
    assert.equal(serviceDisplayName('Socket.IO', 'socketio'), 'Socket.IO');
    assert.equal(serviceDisplayName('harbor.events', 'nats'), 'harbor.events');
});

test('a short last token is not dropped when there is no package to go by', () => {
    // Favourites and history store only the service name.
    assert.equal(serviceDisplayName('Socket.IO'), 'Socket.IO');
    assert.equal(serviceDisplayName('Akka.Actor.Tap'), 'Akka.Actor.Tap');
    assert.equal(serviceDisplayName('harbor.HarborService'), 'HarborService');
});

test('names without a dot and missing names pass through', () => {
    assert.equal(serviceDisplayName('Tools', 'mcp'), 'Tools');
    assert.equal(serviceDisplayName('HarborService', ''), 'HarborService');
    assert.equal(serviceDisplayName(undefined), '');
});
