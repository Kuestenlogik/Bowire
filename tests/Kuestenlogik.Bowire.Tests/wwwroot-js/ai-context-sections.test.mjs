// #1240 — the assistant's system prompt carries the sections the modules on
// screen add to its workbench context (the control rail, …), each under its own
// heading, and a context with nothing but a section still gets a prompt.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';

const __dirname = dirname(fileURLToPath(import.meta.url));
const SRC = readFileSync(
    resolve(__dirname, '../../../src/Kuestenlogik.Bowire.Ai/wwwroot/js/ai.js'),
    'utf8'
);

// String / regex / comment-aware brace matcher (ai.js function bodies can
// carry regex + template strings that a naive counter would trip over).
function extractFn(name, keyword = 'function') {
    const needle = `${keyword} ${name}(`;
    const start = SRC.indexOf(needle);
    assert.ok(start >= 0, `${needle} not found`);
    const open = SRC.indexOf('{', start);
    let depth = 0, i = open, prevSig = '';
    for (; i < SRC.length; i++) {
        const c = SRC[i], n = SRC[i + 1];
        if (c === '/' && n === '/') { i = SRC.indexOf('\n', i); if (i < 0) i = SRC.length; continue; }
        if (c === '/' && n === '*') { i = SRC.indexOf('*/', i + 2) + 1; continue; }
        if (c === '"' || c === "'" || c === '`') { i = skipString(SRC, i, c); prevSig = c; continue; }
        if (c === '/' && '=(,:[!&|?{;'.includes(prevSig)) { i = skipRegex(SRC, i); prevSig = '/'; continue; }
        if (c === '{') depth++;
        else if (c === '}') { depth--; if (depth === 0) { i++; break; } }
        if (!/\s/.test(c)) prevSig = c;
    }
    return SRC.slice(start, i);
}
function skipString(s, i, q) {
    for (i++; i < s.length; i++) { if (s[i] === '\\') { i++; continue; } if (s[i] === q) return i; }
    return s.length;
}
function skipRegex(s, i) {
    let inClass = false;
    for (i++; i < s.length; i++) {
        if (s[i] === '\\') { i++; continue; }
        if (s[i] === '[') inClass = true;
        else if (s[i] === ']') inClass = false;
        else if (s[i] === '/' && !inClass) return i;
    }
    return s.length;
}

const buildSystemPrompt = new Function(`${extractFn('buildSystemPrompt')}\nreturn buildSystemPrompt;`)();

const rail = { title: 'Control rail', lines: ['The control rail of this Bowire is open on the preset "onboardapi/drone".', '  - map: latitude 47.02'] };

test('a module section goes into the prompt under its own heading', () => {
    const prompt = buildSystemPrompt({ urls: [{ url: 'onboardapi://twin', status: 'connected' }], sections: [rail] });
    assert.match(prompt, /Connected URLs:\n  - onboardapi:\/\/twin  \(connected\)/);
    assert.match(prompt, /## Control rail\n\nThe control rail of this Bowire is open on the preset "onboardapi\/drone"\.\n  - map: latitude 47\.02\n/);
});

test('a section alone is enough for a prompt; nothing at all still gives none', () => {
    assert.match(buildSystemPrompt({ sections: [rail] }), /## Control rail/);
    assert.equal(buildSystemPrompt({ sections: [] }), null);
    assert.equal(buildSystemPrompt({}), null);
});
