// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1102 — start `bowire mock` for the rest of the job. The mock writes to a
// log file, not to a pipe of this step, so it outlives the step; the step
// waits for the mock's ready line in that file (or its exit) and hands the URL
// on. post.js stops it when the job ends.
'use strict';

const fs = require('fs');
const path = require('path');
const { spawn, spawnSync } = require('child_process');
const lib = require('./lib.js');

function appendFile(variable, line) {
    const file = process.env[variable];
    if (file) fs.appendFileSync(file, line + '\n');
}

function fail(message) {
    console.log('::error title=bowire-mock::' + message);
    process.exit(1);
}

function install(env) {
    if ((lib.input(env, 'install') || 'true') !== 'true') return;
    const args = ['tool', 'update', '-g', 'Kuestenlogik.Bowire.Tool'];
    const version = lib.input(env, 'tool-version');
    if (version) args.push('--version', version);
    const source = lib.input(env, 'tool-source');
    if (source) args.push('--add-source', source);
    console.log('dotnet ' + args.join(' '));
    const r = spawnSync('dotnet', args, { stdio: 'inherit' });
    if (r.error) fail('dotnet is not on PATH; run actions/setup-dotnet (10.0.x) before this action. ' + r.error.message);
    if (r.status !== 0) fail('Installing Kuestenlogik.Bowire.Tool failed (exit ' + r.status + ').');
    const tools = path.join(require('os').homedir(), '.dotnet', 'tools');
    process.env.PATH = tools + path.delimiter + process.env.PATH;
    appendFile('GITHUB_PATH', tools);
}

function main() {
    const env = process.env;
    let args, timeout;
    try {
        args = lib.buildArgs(env);
        timeout = lib.timeoutSeconds(env);
    } catch (e) {
        fail(e.message);
    }
    install(env);

    const logFile = path.resolve(lib.input(env, 'log-file') || 'bowire-mock.log');
    const out = fs.openSync(logFile, 'w');
    console.log('bowire ' + args.map((a) => (/\s/.test(a) ? JSON.stringify(a) : a)).join(' '));
    const child = spawn('bowire', args, { detached: true, stdio: ['ignore', out, out], windowsHide: true });
    fs.closeSync(out);

    let done = false;
    const finish = (ok, message, url) => {
        if (done) return;
        done = true;
        clearTimeout(timer);
        watcher.close();
        if (!ok) {
            try { console.log(fs.readFileSync(logFile, 'utf8')); } catch { /* nothing logged */ }
            try { process.kill(child.pid); } catch { /* gone already */ }
            fail(message);
        }
        const port = new URL(url).port;
        appendFile('GITHUB_STATE', 'pid=' + child.pid);
        appendFile('GITHUB_STATE', 'log=' + logFile);
        appendFile('GITHUB_OUTPUT', 'url=' + url);
        appendFile('GITHUB_OUTPUT', 'port=' + port);
        appendFile('GITHUB_OUTPUT', 'pid=' + child.pid);
        console.log('bowire mock answers on ' + url + ' (pid ' + child.pid + ', log ' + logFile + ')');
        child.unref();
        process.exit(0);
    };

    // The handshake: the mock's own ready line, or its exit. Every change
    // to the log is a reason to look; nothing is polled on a timer.
    const look = () => {
        let text = '';
        try { text = fs.readFileSync(logFile, 'utf8'); } catch { return; }
        const url = lib.readyUrl(text);
        if (url) finish(true, null, url);
    };
    const watcher = fs.watch(logFile, look);
    child.on('error', (e) => finish(false, 'bowire did not start: ' + e.message));
    child.on('exit', (code) => { look(); finish(false, 'bowire mock exited with code ' + code + ' before it answered.'); });
    const timer = setTimeout(() => {
        look();
        finish(false, 'bowire mock did not answer within ' + timeout + ' s.');
    }, timeout * 1000);
    look();
}

main();
