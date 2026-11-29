// #1092 — the stream list of a tab in the second pane of a split work area
// carries the pane's suffix on its ids. Every lookup of a per-tab stream
// element has to go through that suffix: a bare id found the first pane's
// list, or none, and the second pane's list neither followed new messages
// nor noticed being scrolled.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const SRC = fileURLToPath(new URL('../../../src/Kuestenlogik.Bowire/wwwroot/js/render-main.js', import.meta.url));

describe('stream list ids (#1092)', () => {
    it('looks up no per-tab stream element by its bare id', () => {
        const source = readFileSync(SRC, 'utf8');
        const bare = [...source.matchAll(/getElementById\(\s*['"](bowire-stream-[\w-]+)['"]\s*\)/g)].map(m => m[1]);
        assert.deepEqual(bare, []);
    });

    it('finds the viewer host of its own pane, not by a bare-id selector', () => {
        // A viewer beside the stream (split) or in a tab next to it mounts
        // into the live host; in the second pane a bare `#…-host` selector
        // found nothing, and the viewer stayed empty.
        const source = readFileSync(SRC, 'utf8');
        assert.doesNotMatch(source, /querySelector\(\s*['"]#bowire-response-widget-host/);
        assert.doesNotMatch(source, /document\.querySelector\('\.bowire-widget-pane'\)/);
    });

    it('follows and hears the stream that received the message, not only the focused one', () => {
        const source = readFileSync(SRC, 'utf8');
        assert.match(source, /function scrollStreamListToBottom\(S\)/);
        assert.match(source, /function attachStreamScrollListener\(S\)/);
        assert.match(source, /updateStreamDetail\(S\);\s*updateStreamSelection\(S\);\s*scrollStreamListToBottom\(S\);/);
    });
});
