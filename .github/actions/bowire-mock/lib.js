// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1102 — the pure parts of the bowire-mock action: inputs to a command line,
// and the mock's ready line to its URL. Kept free of I/O so they are tested
// without a runner.
'use strict';

/** Read an action input the way the runner passes it (INPUT_<NAME>). */
function input(env, name) {
    const v = env['INPUT_' + name.replace(/ /g, '_').toUpperCase()];
    return v == null ? '' : String(v).trim();
}

/**
 * Split the `args` input into words: whitespace separates, single or double
 * quotes keep a word together. No other shell syntax.
 */
function splitArgs(text) {
    const out = [];
    let cur = '', quote = null, has = false;
    for (const ch of String(text || '')) {
        if (quote) {
            if (ch === quote) quote = null; else cur += ch;
        } else if (ch === '"' || ch === "'") {
            quote = ch; has = true;
        } else if (/\s/.test(ch)) {
            if (has || cur) out.push(cur);
            cur = ''; has = false;
        } else {
            cur += ch; has = true;
        }
    }
    if (quote) throw new Error('args: an opening ' + quote + ' is not closed.');
    if (has || cur) out.push(cur);
    return out;
}

/**
 * The `bowire mock` arguments the inputs ask for. Throws when they name no
 * source, or something that is not a number where one is due.
 */
function buildArgs(env) {
    const args = ['mock'];
    const sources = [
        ['recording', '--recording'],
        ['schema', '--schema'],
        ['grpc-schema', '--grpc-schema'],
        ['graphql-schema', '--graphql-schema'],
        ['mock-config', '--mock-config'],
    ];
    let any = false;
    for (const [name, flag] of sources) {
        const v = input(env, name);
        if (v) { args.push(flag, v); any = true; }
    }
    if (!any) throw new Error('Give recording, schema, grpc-schema, graphql-schema or mock-config.');

    const host = input(env, 'host');
    if (host) args.push('--host', host);
    const port = input(env, 'port');
    if (port) {
        if (!/^\d+$/.test(port) || Number(port) < 1 || Number(port) > 65535) throw new Error(`port: '${port}' is not a port number (1-65535).`);
        args.push('--port', port);
    }

    const seed = input(env, 'seed');
    if (seed) {
        if (!/^-?\d+$/.test(seed)) throw new Error(`seed: '${seed}' is not a whole number.`);
        args.push('--seed', seed);
    }
    const token = input(env, 'control-token');
    if (token) args.push('--control-token', token);
    return args.concat(splitArgs(input(env, 'args')));
}

/**
 * The URL in the mock's ready line (`Bowire mock listening on http://…:port (…)`),
 * or null while the text holds none.
 */
function readyUrl(text) {
    const m = /Bowire mock listening on (https?:\/\/[^\s(]+)/.exec(String(text || ''));
    return m ? m[1].replace(/\/$/, '') : null;
}

/** The seconds the action waits for the ready line; 60 by default. */
function timeoutSeconds(env) {
    const v = input(env, 'timeout-seconds') || '60';
    if (!/^\d+$/.test(v) || Number(v) < 1) throw new Error(`timeout-seconds: '${v}' is not a positive number.`);
    return Number(v);
}

module.exports = { input, splitArgs, buildArgs, readyUrl, timeoutSeconds };
