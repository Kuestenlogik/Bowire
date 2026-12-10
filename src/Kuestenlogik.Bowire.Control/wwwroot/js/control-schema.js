// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

// #1187 — bindings built from discovery. The service and method fields offer
// what the workbench discovered on the connection; picking a method fills the
// template from its input fields (the workbench's own generator) and picks a
// value field; a value field's type proposes min and max. The protocols say
// nothing about a field's range today, so the proposal comes from the type
// alone: a boolean sends 0 or 1, an unsigned number never goes below 0.
// Anything discovery does not list can still be typed.

var BOWIRE_CONTROL_FLOATS = ['double', 'float', 'number'];
var BOWIRE_CONTROL_UNSIGNED = ['uint32', 'uint64', 'fixed32', 'fixed64'];
var BOWIRE_CONTROL_NUMBERS = BOWIRE_CONTROL_FLOATS.concat(BOWIRE_CONTROL_UNSIGNED,
    ['int32', 'int64', 'sint32', 'sint64', 'sfixed32', 'sfixed64', 'integer']);
var BOWIRE_CONTROL_BOOLEANS = ['bool', 'boolean'];
// Nested messages are followed this deep for value fields, as far as the generator fills them.
var BOWIRE_CONTROL_PATH_DEPTH = 2;

function bowireControlDiscovered() {
    return typeof services !== 'undefined' && Array.isArray(services) ? services : [];
}

function bowireControlServiceChoices() {
    var names = bowireControlDiscovered().map(function (s) { return s.name; });
    return names.filter(function (n, i) { return n && names.indexOf(n) === i; }).sort();
}

function bowireControlMethodChoices(service) {
    var names = [];
    bowireControlDiscovered().forEach(function (s) {
        if (s.name !== service) return;
        (s.methods || []).forEach(function (m) { if (names.indexOf(m.name) < 0) names.push(m.name); });
    });
    return names.sort();
}

function bowireControlFindMethod(service, method) {
    var found = null;
    bowireControlDiscovered().some(function (s) {
        if (s.name !== service) return false;
        found = (s.methods || []).find(function (m) { return m.name === method; }) || null;
        return !!found;
    });
    return found;
}

function bowireControlFieldKey(f) {
    return typeof fieldJsonKey === 'function' ? fieldJsonKey(f) : f.name;
}

// lists: reach into a list at its first entry ('List[0].Field', 'Altitude[0]'), as a report's
// values lie; some protocols carry an optional value as a list of at most one.
function bowireControlLeaves(message, prefix, depth, lists) {
    var out = [];
    ((message && message.fields) || []).forEach(function (f) {
        if (f.isMap) return;
        if (f.isRepeated && !lists) return;
        var path = prefix + bowireControlFieldKey(f) + (f.isRepeated ? '[0]' : '');
        if (f.type === 'message' && f.messageType) {
            if (depth < BOWIRE_CONTROL_PATH_DEPTH) out = out.concat(bowireControlLeaves(f.messageType, path + '.', depth + 1, lists));
        } else if (BOWIRE_CONTROL_NUMBERS.indexOf(f.type) >= 0 || BOWIRE_CONTROL_BOOLEANS.indexOf(f.type) >= 0) {
            out.push({ path: path, type: f.type });
        }
    });
    return out;
}

/** The fields of the bound method a value can go into: {path, type}, nested by dots. */
function bowireControlPathChoices(binding) {
    var m = bowireControlFindMethod(binding.service, binding.method);
    return m ? bowireControlLeaves(m.inputType, '', 0) : [];
}

function bowireControlTemplateFor(method) {
    if (!method || typeof generateDefaultJson !== 'function') return null;
    try {
        return JSON.stringify(JSON.parse(generateDefaultJson(method.inputType, 0)));
    } catch (e) {
        return null;
    }
}

/**
 * Bind a method. A discovered one fills the template, unless the user wrote one of
 * their own, and picks a value field when the current one is not among its fields.
 */
function bowireControlPickMethod(binding, service, method) {
    var before = bowireControlTemplateFor(bowireControlFindMethod(binding.service, binding.method));
    binding.service = service;
    binding.method = method;
    var m = bowireControlFindMethod(service, method);
    if (!m) return;
    var generated = bowireControlTemplateFor(m);
    var current = (binding.template || '').trim();
    if (generated && (!current || current === '{}' || current === before)) binding.template = generated;
    var leaves = bowireControlLeaves(m.inputType, '', 0);
    if (leaves.some(function (l) { return l.path === binding.valuePath; })) return;
    var pick = leaves.find(function (l) { return BOWIRE_CONTROL_FLOATS.indexOf(l.type) >= 0; })
        || leaves.find(function (l) { return BOWIRE_CONTROL_BOOLEANS.indexOf(l.type) < 0; })
        || leaves[0];
    if (pick) bowireControlPickValuePath(binding, pick.path);
}

/** Send into a field; its type proposes the range. */
function bowireControlPickValuePath(binding, path) {
    binding.valuePath = path;
    var leaf = bowireControlPathChoices(binding).find(function (l) { return l.path === path; });
    if (!leaf) return;
    if (BOWIRE_CONTROL_BOOLEANS.indexOf(leaf.type) >= 0) {
        binding.min = 0;
        binding.max = 1;
        binding.neutral = 0;
    } else if (BOWIRE_CONTROL_UNSIGNED.indexOf(leaf.type) >= 0) {
        binding.min = Math.max(0, Number(binding.min) || 0);
        if (Number(binding.max) < binding.min) binding.max = binding.min;
        binding.neutral = Math.min(Math.max(Number(binding.neutral) || 0, binding.min), binding.max);
    }
}

/** #1188 — the server-streaming methods of a service, for a feed. */
function bowireControlStreamChoices(service) {
    var names = [];
    bowireControlDiscovered().forEach(function (s) {
        if (s.name !== service) return;
        (s.methods || []).forEach(function (m) {
            if (m.methodType === 'ServerStreaming' && names.indexOf(m.name) < 0) names.push(m.name);
        });
    });
    return names.sort();
}

/** The fields of a feed's reports a value can come from: {path, type}. */
function bowireControlFeedPaths(feed) {
    var m = bowireControlFindMethod(feed.service, feed.method);
    return m ? bowireControlLeaves(m.outputType, '', 0, true) : [];
}

/** Feed from a streaming method: its request filled as a binding's template is, and a value field picked. */
function bowireControlPickFeedMethod(feed, service, method) {
    var before = bowireControlTemplateFor(bowireControlFindMethod(feed.service, feed.method));
    feed.service = service;
    feed.method = method;
    var m = bowireControlFindMethod(service, method);
    if (!m) return;
    var generated = bowireControlTemplateFor(m);
    var current = (feed.request || '').trim();
    if (generated && (!current || current === '{}' || current === before)) feed.request = generated;
    var leaves = bowireControlFeedPaths(feed);
    if (leaves.some(function (l) { return l.path === feed.valuePath; })) return;
    var pick = leaves.find(function (l) { return BOWIRE_CONTROL_BOOLEANS.indexOf(l.type) < 0; }) || leaves[0];
    if (pick) feed.valuePath = pick.path;
}
