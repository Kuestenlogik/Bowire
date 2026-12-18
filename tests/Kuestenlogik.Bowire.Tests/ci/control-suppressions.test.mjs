// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0
//
// #1191 — every CA1031 suppression in the control projects says why and links
// to the section of the docs that explains the behaviour it protects, and that
// section exists.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync, statSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join, relative, resolve } from 'node:path';

const repo = resolve(dirname(fileURLToPath(import.meta.url)), '../../..');

function csFiles(dir) {
    return readdirSync(dir).flatMap(name => {
        const path = join(dir, name);
        if (statSync(path).isDirectory()) return name === 'bin' || name === 'obj' ? [] : csFiles(path);
        return name.endsWith('.cs') ? [path] : [];
    });
}

function anchors(markdown) {
    return new Set(markdown.split('\n')
        .filter(line => /^#{1,6} /.test(line))
        .map(line => line.replace(/^#+ /, '').trim().toLowerCase()
            .replace(/[^\p{L}\p{N} -]/gu, '').replace(/ /g, '-')));
}

const controlProjects = readdirSync(join(repo, 'src'))
    .filter(name => name.startsWith('Kuestenlogik.Bowire.Control'))
    .map(name => join(repo, 'src', name));

const suppressions = controlProjects.flatMap(csFiles).flatMap(file =>
    readFileSync(file, 'utf8').split('\n')
        .map((text, index) => ({ file: relative(repo, file), line: index + 1, text }))
        .filter(l => l.text.includes('#pragma warning disable CA1031')));

describe('CA1031 suppressions in the control projects', () => {
    it('exist, so this test checks something', () => {
        assert.ok(suppressions.length > 0);
    });

    for (const s of suppressions) {
        it(`${s.file}:${s.line} gives a reason and a link to an existing docs section`, () => {
            const match = s.text.match(/ — .+ See (docs\/[^#\s]+\.md)#([\w-]+)\.\s*$/);
            assert.ok(match, `no reason and "See docs/<page>.md#<section>." on: ${s.text.trim()}`);
            const [, page, anchor] = match;
            const markdown = readFileSync(join(repo, page), 'utf8');
            assert.ok(anchors(markdown).has(anchor), `${page} has no section #${anchor}`);
        });
    }
});
