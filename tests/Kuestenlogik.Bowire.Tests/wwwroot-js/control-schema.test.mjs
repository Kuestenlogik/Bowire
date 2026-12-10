// #1187 — bindings built from discovery: the services and methods the
// workbench discovered, a template generated from the method's input
// fields, and value fields chosen (with min/max proposed) from their types.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const load = compileFragment(
    '../../../src/Kuestenlogik.Bowire.Control/wwwroot/js/control-schema.js',
    ['services', 'generateDefaultJson', 'fieldJsonKey'],
    `
    return {
        serviceChoices: bowireControlServiceChoices,
        methodChoices: bowireControlMethodChoices,
        pathChoices: bowireControlPathChoices,
        pickMethod: bowireControlPickMethod,
        pickValuePath: bowireControlPickValuePath,
        streamChoices: bowireControlStreamChoices,
        feedPaths: bowireControlFeedPaths,
        pickFeedMethod: bowireControlPickFeedMethod,
    };
`);

const field = (name, type, extra) => Object.assign({ name, type, isRepeated: false, isMap: false }, extra || {});
const reportAxis = { name: 'ReportAxis', inputType: { fields: [field('KeyAxisIndex', 'uint32'), field('Value', 'double'), field('IsRemoved', 'bool')] } };
const setZoom = { name: 'SetZoomLevel', inputType: { fields: [field('Camera', 'message', { messageType: { fields: [field('Id', 'string'), field('Level', 'int32')] } }), field('Tags', 'string', { isRepeated: true })] } };
const position = field('PositionList', 'message', { isRepeated: true, messageType: { fields: [field('Altitude', 'double'), field('Name', 'string'), field('Height', 'double', { isRepeated: true })] } });
const reportPositions = { name: 'ReportPositions', methodType: 'ServerStreaming',
    inputType: { fields: [field('KeyId', 'string')] },
    outputType: { fields: [field('KeyId', 'string'), position, field('IsRemoved', 'bool')] } };
const discovered = [
    { name: 'CoordinateFrame', methods: [reportPositions, { name: 'Configure', methodType: 'Unary', inputType: { fields: [] } }] },
    { name: 'HidJoystick', methods: [reportAxis] },
    { name: 'Camera', methods: [setZoom] },
];

// A stand-in for the workbench's generator: every field at its type's zero.
function generate(message) {
    const out = {};
    for (const f of message.fields) {
        out[f.name] = f.isRepeated ? [] : f.type === 'message' ? JSON.parse(generate(f.messageType)) : f.type === 'bool' ? false : f.type === 'string' ? '' : 0;
    }
    return JSON.stringify(out, null, 2);
}

const api = load({ services: discovered, generateDefaultJson: generate, fieldJsonKey: (f) => f.name });
const binding = (extra) => Object.assign({ id: 'b', service: '', method: '', template: '{}', valuePath: 'value', min: -1, max: 1, neutral: 0 }, extra || {});

test('the service and method fields offer what was discovered', () => {
    assert.deepEqual(api.serviceChoices(), ['Camera', 'CoordinateFrame', 'HidJoystick']);
    assert.deepEqual(api.methodChoices('HidJoystick'), ['ReportAxis']);
    assert.deepEqual(api.methodChoices('Nothing'), []);
});

test('picking a discovered method fills the template from its fields and picks the value field', () => {
    const b = binding();
    api.pickMethod(b, 'HidJoystick', 'ReportAxis');
    assert.deepEqual([b.service, b.method], ['HidJoystick', 'ReportAxis']);
    assert.equal(b.template, '{"KeyAxisIndex":0,"Value":0,"IsRemoved":false}');
    assert.equal(b.valuePath, 'Value');
});

test('a template the user wrote stays when the method changes', () => {
    const b = binding({ template: '{"KeyAxisIndex":3,"Value":0}' });
    api.pickMethod(b, 'HidJoystick', 'ReportAxis');
    assert.equal(b.template, '{"KeyAxisIndex":3,"Value":0}');
});

test('a template generated for the previous method is replaced by the new one', () => {
    const b = binding();
    api.pickMethod(b, 'HidJoystick', 'ReportAxis');
    api.pickMethod(b, 'Camera', 'SetZoomLevel');
    assert.equal(b.template, '{"Camera":{"Id":"","Level":0},"Tags":[]}');
    assert.equal(b.valuePath, 'Camera.Level');
});

test('the value field choices are the numeric and boolean fields, nested by dots, never lists', () => {
    assert.deepEqual(api.pathChoices(binding({ service: 'Camera', method: 'SetZoomLevel' })).map(p => p.path), ['Camera.Level']);
    assert.deepEqual(api.pathChoices(binding({ service: 'HidJoystick', method: 'ReportAxis' })).map(p => p.path), ['KeyAxisIndex', 'Value', 'IsRemoved']);
});

test('a boolean value field sends 0 or 1; an unsigned one never goes below 0', () => {
    const b = binding({ service: 'HidJoystick', method: 'ReportAxis' });
    api.pickValuePath(b, 'IsRemoved');
    assert.deepEqual([b.min, b.max, b.neutral], [0, 1, 0]);
    const c = binding({ service: 'HidJoystick', method: 'ReportAxis', min: -1, max: 7, neutral: -1 });
    api.pickValuePath(c, 'KeyAxisIndex');
    assert.deepEqual([c.min, c.max, c.neutral], [0, 7, 0]);
    const d = binding({ service: 'HidJoystick', method: 'ReportAxis' });
    api.pickValuePath(d, 'Value');
    assert.deepEqual([d.min, d.max, d.neutral], [-1, 1, 0]);
});

test('a method discovery does not list can still be typed', () => {
    const b = binding({ template: '{"A":1}', valuePath: 'A' });
    api.pickMethod(b, 'Other', 'Thing');
    assert.deepEqual([b.service, b.method, b.template, b.valuePath], ['Other', 'Thing', '{"A":1}', 'A']);
});

test('a feed offers the streaming methods, and its value fields reach into lists at their first entry', () => {
    assert.deepEqual(api.streamChoices('CoordinateFrame'), ['ReportPositions']);
    const feed = { service: 'CoordinateFrame', method: 'ReportPositions', request: '{}', valuePath: '' };
    assert.deepEqual(api.feedPaths(feed).map(p => p.path), ['PositionList[0].Altitude', 'PositionList[0].Height[0]', 'IsRemoved']);
});

test('picking a streaming method fills the request and the value field', () => {
    const feed = { service: '', method: '', request: '{}', valuePath: '' };
    api.pickFeedMethod(feed, 'CoordinateFrame', 'ReportPositions');
    assert.equal(feed.request, '{"KeyId":""}');
    assert.equal(feed.valuePath, 'PositionList[0].Altitude');
});
