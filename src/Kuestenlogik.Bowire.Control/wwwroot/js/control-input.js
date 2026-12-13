// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1185 — the control panel's input math. Stitched into the workbench bundle
// like every *.wwwroot.js.*.js resource; plain function declarations so the
// rail and the operation client reach them through the shared scope.

/**
 * Zero inside |value| <= zone; outside, the rest is stretched back onto the
 * full range so a stick still reaches ±1.
 */
function bowireControlDeadZone(value, zone) {
    var z = Math.max(0, Math.min(zone || 0, 0.99));
    var magnitude = Math.abs(value);
    if (magnitude <= z) return 0;
    var out = (Math.min(magnitude, 1) - z) / (1 - z);
    return value < 0 ? -out : out;
}

/** A stick or spring axis: -1..1 onto min..max. */
function bowireControlScale(value, min, max) {
    return min + (value + 1) / 2 * (max - min);
}

/** A slider: 0..1 onto min..max. */
function bowireControlScaleUnit(value, min, max) {
    return min + value * (max - min);
}

/**
 * At most one change per interval. offer(value) returns the value to send
 * now, or null when it is held back (or did not change); flush() returns the
 * held-back value once the interval is over; reset() forgets the last value,
 * as after a release.
 */
function bowireControlLimiter(intervalMs, now) {
    var lastAt = -Infinity;
    var lastValue = null;
    var pending = null;
    return {
        offer: function (value) {
            if (pending === null && value === lastValue) return null;
            if (now() - lastAt >= intervalMs) {
                lastAt = now();
                lastValue = value;
                pending = null;
                return value;
            }
            pending = value === lastValue ? null : value;
            return null;
        },
        flush: function () {
            if (pending === null) return null;
            var value = pending;
            pending = null;
            lastAt = now();
            lastValue = value;
            return value;
        },
        reset: function () {
            lastAt = -Infinity;
            lastValue = null;
            pending = null;
        },
    };
}
