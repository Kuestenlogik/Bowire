// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1193 — what a feed shows of what it reads besides the value itself: its
// rate, or the ground speed and course from successive positions. Times are
// when the host received each message, so the browser's own pace does not
// move a needle. A stream that reports 60 times a second would make a rate
// over two neighbouring messages jitter; each derivation is taken over a
// window of time instead, and shows the last one taken in between.

var BOWIRE_CONTROL_DERIVE_WINDOW_MS = 500;
var BOWIRE_CONTROL_EARTH_RADIUS_M = 6371008.8; // the mean earth radius
var BOWIRE_CONTROL_HOVER_M = 0.05;              // closer than this, a position has not moved

function bowireControlRadians(degrees) {
    return degrees * Math.PI / 180;
}

/** Distance (m) and initial course (degrees from north, clockwise) between two positions, on a sphere. */
function bowireControlLeg(from, to) {
    var p1 = bowireControlRadians(from.lat);
    var p2 = bowireControlRadians(to.lat);
    var dp = p2 - p1;
    var dl = bowireControlRadians(to.lon - from.lon);
    var a = Math.sin(dp / 2) * Math.sin(dp / 2) + Math.cos(p1) * Math.cos(p2) * Math.sin(dl / 2) * Math.sin(dl / 2);
    var distance = 2 * BOWIRE_CONTROL_EARTH_RADIUS_M * Math.atan2(Math.sqrt(a), Math.sqrt(1 - a));
    var y = Math.sin(dl) * Math.cos(p2);
    var x = Math.cos(p1) * Math.sin(p2) - Math.sin(p1) * Math.cos(p2) * Math.cos(dl);
    var course = (Math.atan2(y, x) * 180 / Math.PI + 360) % 360;
    return { distance: distance, course: course };
}

function bowireControlIsNumber(v) {
    return typeof v === 'number' && isFinite(v);
}

/**
 * One sample through a derivation. sample: { at (ms), value } or { at, lat, lon }.
 * Returns the state to keep for the next sample and the value to show;
 * undefined until there is one.
 */
function bowireControlDerive(derive, state, sample) {
    if (!derive) return { state: null, value: sample.value };
    var position = derive === 'ground_speed' || derive === 'course';
    var usable = position
        ? bowireControlIsNumber(sample.lat) && bowireControlIsNumber(sample.lon)
        : bowireControlIsNumber(sample.value);
    var shown = state ? state.value : undefined;
    if (!usable || !bowireControlIsNumber(sample.at)) return { state: state, value: shown };
    if (!state || !state.anchor) return { state: { anchor: sample, value: undefined }, value: undefined };
    var anchor = state.anchor;
    var dt = sample.at - anchor.at;
    if (dt < BOWIRE_CONTROL_DERIVE_WINDOW_MS) return { state: state, value: shown };
    var value;
    if (derive === 'rate') {
        value = (sample.value - anchor.value) / (dt / 1000);
    } else {
        var leg = bowireControlLeg(anchor, sample);
        if (derive === 'ground_speed') value = leg.distance / (dt / 1000);
        else value = leg.distance < BOWIRE_CONTROL_HOVER_M ? shown : leg.course;
    }
    return { state: { anchor: sample, value: value }, value: value };
}
