// Colours from stored or imported data must not reach markup unfiltered.
//
// A workspace, environment or preset colour comes from localStorage, a disk
// workspace or an imported .bww file. It was concatenated into `style`
// attributes and SVG `fill="…"` markup as it stood, so a crafted value could
// add declarations or close the attribute. safeColor() lets only plain
// colour values through; the render code is pinned to use it.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';

const __dirname = dirname(fileURLToPath(import.meta.url));
const JS = resolve(__dirname, '../../../src/Kuestenlogik.Bowire/wwwroot/js');
const read = (name) => readFileSync(resolve(JS, name), 'utf8');

const HELPERS = read('helpers.js');

function extract(source, name) {
    const start = source.indexOf(`function ${name}(`);
    assert.ok(start >= 0, `${name}() not found`);
    let depth = 0;
    for (let i = source.indexOf('{', start); i < source.length; i++) {
        if (source[i] === '{') depth++;
        else if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1);
    }
    assert.fail(`${name}() is not closed`);
}

const safeColor = new Function(extract(HELPERS, 'safeColor') + '\nreturn safeColor;')();

test('plain colour values pass unchanged', () => {
    for (const ok of ['#abc', '#abcd', '#6366f1', '#6366F1cc', 'red', 'rebeccapurple',
        'var(--bowire-accent)', 'var(--bowire-text-tertiary)', '  #22c55e  ']) {
        assert.equal(safeColor(ok, 'FALLBACK'), ok.trim(), ok);
    }
});

test('anything that could add CSS or close an attribute becomes the fallback', () => {
    for (const bad of [
        'red; background-image:url(https://evil.example/x.png)',
        '#fff" onload="alert(1)',
        "#fff' x='",
        '#fff"/><image href="https://evil.example/x.png"/>',
        'url(https://evil.example/x.png)',
        'expression(alert(1))',
        'var(--bowire-accent); position:fixed',
        'var(--other)',
        '#12345',
        '',
        null,
        undefined,
        42,
        { toString: () => 'red' },
    ]) {
        assert.equal(safeColor(bad, 'FALLBACK'), 'FALLBACK', String(bad));
    }
});

test('no render fragment concatenates a stored colour without safeColor', () => {
    for (const file of ['render-env-auth.js', 'render-main.js', 'render-sidebar.js', 'settings.js', 'prologue.js']) {
        const src = read(file);
        // `x.color || fallback` was the shape of every unfiltered sink.
        assert.doesNotMatch(src, /[\w$\]]\.color \|\| /, `${file} still reads a colour without safeColor`);
    }
    assert.match(extract(read('render-env-auth.js'), '_envGlyph'), /fill="' \+ safeColor\(color,/);
    assert.match(HELPERS, /style: 'background:' \+ safeColor\(opts\.accent,/);
    assert.match(read('render-env-auth.js'), /'background:' \+ safeColor\(_identityWs\.color,/);
    assert.match(read('render-sidebar.js'), /var awColor = aw && safeColor\(aw\.color, null\);/);
});
