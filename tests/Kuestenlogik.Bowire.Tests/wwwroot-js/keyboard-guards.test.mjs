// Keyboard guards: single-key shortcuts and the execute chord.
//
// Two bugs lived in the same few lines of key handling.
//
// 1. The single-key shortcuts ('r' repeat last call, 'f' Form/JSON, 't'
//    theme, 'j'/'k' method list) checked the key and where focus was, but
//    not the modifiers. Ctrl+R - reload - therefore re-sent the last
//    request, a POST or DELETE as readily as a GET, and Ctrl+F flipped the
//    body mode instead of opening the browser's find bar.
//
// 2. Each request editor ran handleExecute() on Ctrl+Enter and only
//    preventDefault()ed the event, so it bubbled to the document listener,
//    which ran handleExecute() again: two requests, two history rows.
//
// There is no DOM under `node --test`. The guards are small pure functions
// in helpers.js, so they are extracted and called directly; the wiring is
// then pinned against the source of the handlers that use them, and a tiny
// event-dispatch model proves the chord reaches exactly one caller.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';

const __dirname = dirname(fileURLToPath(import.meta.url));
const JS = resolve(__dirname, '../../../src/Kuestenlogik.Bowire/wwwroot/js');
const read = (name) => readFileSync(resolve(JS, name), 'utf8');

const HELPERS = read('helpers.js');
const INIT = read('init.js');
const RENDER_MAIN = read('render-main.js');
const REQUEST_BUILDER = read('request-builder.js');

/** A named function from helpers.js, by matching braces from its signature. */
function extract(name) {
    const start = HELPERS.indexOf(`function ${name}(`);
    assert.ok(start >= 0, `${name}() not found in helpers.js`);
    let depth = 0;
    for (let i = HELPERS.indexOf('{', start); i < HELPERS.length; i++) {
        if (HELPERS[i] === '{') depth++;
        else if (HELPERS[i] === '}' && --depth === 0) return HELPERS.slice(start, i + 1);
    }
    assert.fail(`${name}() is not closed`);
}

const guards = new Function(
    ['isPlainKeypress', 'isExecuteChord', 'claimExecuteChord'].map(extract).join('\n')
    + '\nreturn { isPlainKeypress, isExecuteChord, claimExecuteChord };'
)();

/** A keydown as the handlers see it, recording what was done to it. */
function key(k, mods = {}) {
    return {
        key: k,
        ctrlKey: !!mods.ctrl, metaKey: !!mods.meta, altKey: !!mods.alt, shiftKey: !!mods.shift,
        defaultPrevented: false, propagationStopped: false,
        preventDefault() { this.defaultPrevented = true; },
        stopPropagation() { this.propagationStopped = true; },
    };
}

test('a bare key and a shifted key are plain keypresses', () => {
    assert.equal(guards.isPlainKeypress(key('r')), true);
    assert.equal(guards.isPlainKeypress(key('?', { shift: true })), true);
    assert.equal(guards.isPlainKeypress(key('J', { shift: true })), true);
});

test('Ctrl, Cmd and Alt chords are not plain keypresses', () => {
    for (const k of ['r', 'f', 't', 'j', 'k', '/']) {
        assert.equal(guards.isPlainKeypress(key(k, { ctrl: true })), false, `Ctrl+${k}`);
        assert.equal(guards.isPlainKeypress(key(k, { meta: true })), false, `Cmd+${k}`);
        assert.equal(guards.isPlainKeypress(key(k, { alt: true })), false, `Alt+${k}`);
    }
    assert.equal(guards.isPlainKeypress(key('r', { ctrl: true, shift: true })), false);
});

test('the execute chord is Ctrl+Enter or Cmd+Enter, nothing else', () => {
    assert.equal(guards.isExecuteChord(key('Enter', { ctrl: true })), true);
    assert.equal(guards.isExecuteChord(key('Enter', { meta: true })), true);
    assert.equal(guards.isExecuteChord(key('Enter')), false);
    assert.equal(guards.isExecuteChord(key('Enter', { shift: true })), false);
    assert.equal(guards.isExecuteChord(key('e', { ctrl: true })), false);
});

test('claiming the chord stops the event; any other key passes untouched', () => {
    const chord = key('Enter', { ctrl: true });
    assert.equal(guards.claimExecuteChord(chord), true);
    assert.equal(chord.defaultPrevented, true);
    assert.equal(chord.propagationStopped, true);

    const tab = key('Tab');
    assert.equal(guards.claimExecuteChord(tab), false);
    assert.equal(tab.defaultPrevented, false);
    assert.equal(tab.propagationStopped, false);
});

test('Ctrl+Enter in an editor executes once, not once per listener', () => {
    // The two listeners as they are wired: the editor's own, then the
    // document's, which only runs if the event was allowed to bubble.
    let executed = 0;
    const editorListener = (e) => { if (guards.claimExecuteChord(e)) executed++; };
    const documentListener = (e) => { if (guards.isExecuteChord(e)) { e.preventDefault(); executed++; } };
    const dispatch = (e) => { editorListener(e); if (!e.propagationStopped) documentListener(e); };

    dispatch(key('Enter', { ctrl: true }));
    assert.equal(executed, 1);

    // Outside an editor only the document listener exists.
    executed = 0;
    documentListener(key('Enter', { meta: true }));
    assert.equal(executed, 1);
});

test('the document handler checks modifiers before any single-key shortcut', () => {
    const guard = INIT.indexOf('if (!isPlainKeypress(e)) return;');
    assert.ok(guard >= 0, 'init.js no longer guards its single-key shortcuts');
    // '/' also appears earlier as the Ctrl+/ chord, so look from the guard on.
    for (const branch of ["e.key === '?'", "e.key === '/'", "e.key === 't'", "e.key === 'f'", "e.key === 'r'", "e.key === 'j'", "e.key === 'k'"]) {
        assert.ok(INIT.indexOf(branch, guard) > guard, `${branch} branch not found after the modifier guard`);
    }
    // The bare-key branches - the ones that re-send, flip, cycle and walk
    // - have no copy above it. (Chords such as Ctrl+K sit higher up, and
    // test the modifier themselves.)
    for (const branch of ["if (e.key === 't')", "if (e.key === 'f')", "if (e.key === 'r')", "if (e.key === 'j' ||", "if (e.key === 'k' ||"]) {
        const first = INIT.indexOf(branch);
        assert.ok(first > guard, `${branch} runs before the modifier guard`);
    }
});

test('no editor runs the request on a chord it leaves bubbling', () => {
    // Every Ctrl+Enter handler below the document goes through
    // claimExecuteChord; a hand-rolled check is how the double send began.
    const handRolled = /e\.key === 'Enter' && \(e\.ctrlKey \|\| e\.metaKey\)/;
    assert.equal(handRolled.test(RENDER_MAIN), false, 'render-main.js has a hand-rolled Ctrl+Enter check');
    assert.equal(handRolled.test(REQUEST_BUILDER), false, 'request-builder.js has a hand-rolled Ctrl+Enter check');
    assert.equal(RENDER_MAIN.split('claimExecuteChord(e)').length - 1, 3);
    assert.equal(REQUEST_BUILDER.split('claimExecuteChord(e)').length - 1, 1);
});
