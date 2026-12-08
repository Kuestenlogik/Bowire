// #1153 — sourceUrlLabel(): the label of a source in the sidebar.
//
// The sidebar parsed every source with new URL() and showed host + path. A
// local Windows path is not a URL: the browser read the drive letter of
// C:/docs/a.yaml as a scheme with no host, and the label came out as
// /C:/docs/a.yaml. A source without a host is now shown as it was given.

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

/** sourceUrlLabel(), by matching braces from its signature. */
function load() {
    const start = SRC.indexOf('function sourceUrlLabel(url)');
    assert.ok(start >= 0, 'sourceUrlLabel() not found in helpers.js');
    const open = SRC.indexOf('{', start);
    let depth = 0, i = open;
    for (; i < SRC.length; i++) {
        if (SRC[i] === '{') depth++;
        else if (SRC[i] === '}') { depth--; if (depth === 0) { i++; break; } }
    }
    return new Function(SRC.slice(start, i) + '\nreturn sourceUrlLabel;')();
}

const sourceUrlLabel = load();

test('a Windows path is shown as given, with either slash', () => {
    assert.equal(sourceUrlLabel('C:/Projekte/docs/harbor.asyncapi.yaml'), 'C:/Projekte/docs/harbor.asyncapi.yaml');
    assert.equal(sourceUrlLabel('C:\\Projekte\\docs\\harbor.yaml'), 'C:\\Projekte\\docs\\harbor.yaml');
    assert.equal(sourceUrlLabel('d:/specs/api.proto'), 'd:/specs/api.proto');
});

test('POSIX and relative paths are shown as given', () => {
    assert.equal(sourceUrlLabel('/home/me/harbor.yaml'), '/home/me/harbor.yaml');
    assert.equal(sourceUrlLabel('./harbor.yaml'), './harbor.yaml');
    assert.equal(sourceUrlLabel('harbor.yaml'), 'harbor.yaml');
});

test('a URL with a host shows host and path', () => {
    assert.equal(sourceUrlLabel('http://localhost:4310/harbor.asyncapi.yaml'), 'localhost:4310/harbor.asyncapi.yaml');
    assert.equal(sourceUrlLabel('https://api.example.com/'), 'api.example.com');
    assert.equal(sourceUrlLabel('socketio@http://localhost:4300/harbor'), 'socketio@http://localhost:4300/harbor');
    assert.equal(sourceUrlLabel('mqtt://broker:1883'), 'broker:1883');
});

test('a URL without a host is shown as given', () => {
    assert.equal(sourceUrlLabel('file:///C:/docs/a.yaml'), 'file:///C:/docs/a.yaml');
    assert.equal(sourceUrlLabel('surgewave://embedded'), 'embedded');
});

test('empty input stays empty', () => {
    assert.equal(sourceUrlLabel(''), '');
    assert.equal(sourceUrlLabel(null), '');
    assert.equal(sourceUrlLabel(undefined), '');
});
