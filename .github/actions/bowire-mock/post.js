// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1102 — stop the mock main.js started, and show what it logged.
'use strict';

const fs = require('fs');

const pid = Number(process.env.STATE_pid || 0);
const log = process.env.STATE_log || '';

if (pid > 0) {
    try {
        // The mock was started detached: on Linux and macOS it leads its own
        // process group, so the group goes with it.
        if (process.platform === 'win32') process.kill(pid);
        else process.kill(-pid, 'SIGTERM');
        console.log('Stopped bowire mock (pid ' + pid + ').');
    } catch (e) {
        console.log('bowire mock (pid ' + pid + ') had already stopped: ' + e.code);
    }
}

if (log && fs.existsSync(log)) {
    console.log('::group::bowire mock log');
    console.log(fs.readFileSync(log, 'utf8'));
    console.log('::endgroup::');
}
