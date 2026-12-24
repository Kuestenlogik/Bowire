// #1245 — the video element: which address it plays (WHEP before HLS), why
// it shows no video, a WHEP session as the browser opens it, and a stream that
// keeps playing while its address stays and starts again when it changes.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { compileFragment } from './_load-fragment.mjs';

const SRC = '../../../src/Kuestenlogik.Bowire.Control.Video/wwwroot/js/video.js';

const tick = () => new Promise((resolve) => setImmediate(resolve));
const settle = async () => { for (let i = 0; i < 8; i++) await tick(); };

function domNode(tag) {
    const node = {
        tag, attrs: {}, children: [], textContent: '', hidden: false, className: '', listeners: {},
        setAttribute(k, v) { this.attrs[k] = String(v); },
        getAttribute(k) { return Object.prototype.hasOwnProperty.call(this.attrs, k) ? this.attrs[k] : null; },
        removeAttribute(k) { delete this.attrs[k]; },
        appendChild(c) { this.children.push(c); return c; },
        removeChild(c) { this.children.splice(this.children.indexOf(c), 1); return c; },
        get firstChild() { return this.children[0] || null; },
        addEventListener(type, fn) { (this.listeners[type] = this.listeners[type] || []).push(fn); },
        isConnected: true,
    };
    if (tag === 'video') {
        Object.assign(node, {
            paused: true, srcObject: null, played: 0, hlsNative: false,
            play() { this.paused = false; this.played++; return Promise.resolve(); },
            pause() { this.paused = true; },
            load() {},
            canPlayType(type) { return this.hlsNative && type === 'application/vnd.apple.mpegurl' ? 'maybe' : ''; },
        });
        Object.defineProperty(node, 'src', { set(v) { this.attrs.src = v; }, get() { return this.attrs.src || ''; } });
    }
    return node;
}

function boot(opts) {
    const o = opts || {};
    const kinds = {};
    const fetches = [];
    const peers = [];
    const videos = [];
    class FakePeer {
        constructor() { this.transceivers = []; this.closed = false; this.iceGatheringState = 'new'; this.listeners = {}; peers.push(this); }
        addTransceiver(kind, init) { this.transceivers.push({ kind, direction: init.direction }); }
        async createOffer() { return { type: 'offer', sdp: 'v=0 offer' }; }
        async setLocalDescription(d) {
            this.localDescription = d;
            // Gathering completes a moment later, as a browser announces it.
            setImmediate(() => { this.iceGatheringState = 'complete'; (this.listeners.icegatheringstatechange || []).forEach((f) => f()); });
        }
        async setRemoteDescription(d) { this.remoteDescription = d; }
        addEventListener(type, fn) { (this.listeners[type] = this.listeners[type] || []).push(fn); }
        removeEventListener(type, fn) { this.listeners[type] = (this.listeners[type] || []).filter((f) => f !== fn); }
        close() { this.closed = true; }
    }
    const window = {
        BowireExtensions: { registerControlElement: (def) => { kinds[def.kind] = def; }, t: (key, p) => 'T:' + key + (p ? JSON.stringify(p) : '') },
        RTCPeerConnection: o.noWebRtc ? undefined : FakePeer,
        MediaStream: class { constructor() { this.tracks = []; } getTracks() { return this.tracks; } addTrack(t) { this.tracks.push(t); } },
        fetch: async (url, init) => {
            fetches.push({ url, init });
            if (init.method === 'DELETE') return { ok: true, status: 200 };
            const answer = o.answer ? o.answer(url) : { status: 201 };
            return {
                ok: answer.status >= 200 && answer.status < 300, status: answer.status,
                headers: { get: (h) => (h === 'Location' ? '/drone1/daylight/whep/session-1' : null) },
                text: async () => 'v=0 answer',
            };
        },
    };
    const document = {
        createElement: (tag) => { const n = domNode(tag); if (tag === 'video') { n.hlsNative = !!o.hls; videos.push(n); } return n; },
    };
    compileFragment(SRC, ['window', 'document'], '')({ window, document });
    return { kind: kinds['kuestenlogik.video'], kinds, fetches, peers, videos };
}

const ctx = (values, extra) => Object.assign({ element: { id: 'cam', label: 'Camera' }, values, feeds: {}, error: '' }, extra || {});
const statusText = (node) => node.children[2].children[0].textContent;

test('the video registers as an element kind with the values its feeds fill', () => {
    const { kind } = boot();
    assert.deepEqual(kind.values, ['whep', 'hls', 'channel', 'channels']);
    assert.equal(kind.takesInput, true, 'it takes input, to switch the channel (#1246)');
    assert.equal(kind.label, 'T:control.instrument.video', 'its name is translated when shown');
});

test('it tries WHEP before HLS, takes only web addresses, and says why there is nothing to play', () => {
    const { kind } = boot();
    const face = kind.face;
    assert.deepEqual(face(ctx({ hls: 'http://h/index.m3u8', whep: ' http://w/whep ', channel: 'Infrared' })).sources,
        [{ kind: 'whep', url: 'http://w/whep' }, { kind: 'hls', url: 'http://h/index.m3u8' }]);
    assert.equal(face(ctx({ whep: 'rtsp://cam:8554/day' })).sources.length, 0, 'RTSP is no browser address');
    assert.equal(face(ctx({})).reason, 'T:control.video.noAddress');
    assert.equal(face(ctx({ whep: 'http://w/whep' }, { error: 'UNAVAILABLE' })).reason, 'T:control.video.failed{"reason":"UNAVAILABLE"}');
    assert.equal(face(ctx({ channel: 'Daylight' })).channel, 'Daylight');
});

test('a WHEP address opens a receive-only WebRTC session with the offer posted as SDP', async () => {
    const { kind, fetches, peers } = boot();
    const node = kind.render(ctx({ whep: 'http://cam:8889/drone1/daylight/whep', channel: 'Daylight' }));
    await settle();
    assert.equal(peers.length, 1);
    assert.deepEqual(peers[0].transceivers.map((t) => t.direction), ['recvonly', 'recvonly']);
    assert.equal(fetches[0].url, 'http://cam:8889/drone1/daylight/whep');
    assert.equal(fetches[0].init.method, 'POST');
    assert.equal(fetches[0].init.headers['Content-Type'], 'application/sdp');
    assert.equal(fetches[0].init.body, 'v=0 offer', 'the offer is posted once its candidates are gathered');
    assert.deepEqual(peers[0].remoteDescription, { type: 'answer', sdp: 'v=0 answer' });
    assert.equal(node.children[1].textContent, 'Daylight', 'the active channel shows on the frame');
});

// #1247: a server whose answer names no stream for its tracks (no msid),
// or one for the audio only.
test('tracks that arrive without a stream are gathered into one the video plays', async () => {
    const { kind, peers, videos } = boot();
    kind.render(ctx({ whep: 'http://cam:8889/drone1/daylight/whep' }));
    await settle();
    const video = { kind: 'video' }, audio = { kind: 'audio' };
    peers[0].ontrack({ track: video, streams: [] });
    peers[0].ontrack({ track: audio, streams: [] });
    assert.deepEqual(videos[0].srcObject.getTracks(), [video, audio]);
    assert.equal(videos[0].played, 1, 'it plays once');
});

test('a stream the server names for one track only does not drop the others', async () => {
    const { kind, peers, videos } = boot();
    kind.render(ctx({ whep: 'http://cam:8889/drone1/daylight/whep' }));
    await settle();
    const video = { kind: 'video' }, audio = { kind: 'audio' };
    peers[0].ontrack({ track: video, streams: [] });
    peers[0].ontrack({ track: audio, streams: [{ id: 'audio-only' }] });
    assert.deepEqual(videos[0].srcObject.getTracks(), [video, audio]);
});

test('the same address keeps its stream; a new one ends the session and starts again', async () => {
    const { kind, fetches, peers } = boot();
    const node = kind.render(ctx({ whep: 'http://cam:8889/drone1/daylight/whep' }));
    await settle();
    kind.update(node, ctx({ whep: 'http://cam:8889/drone1/daylight/whep', channel: 'Daylight' }));
    assert.equal(kind.render(ctx({ whep: 'http://cam:8889/drone1/daylight/whep' })), node, 'drawing the panel again keeps the player');
    await settle();
    assert.equal(peers.length, 1, 'no second session for the same address');
    kind.update(node, ctx({ whep: 'http://cam:8889/drone1/infrared/whep', channel: 'Infrared' }));
    await settle();
    assert.equal(peers[0].closed, true);
    const ended = fetches.find((f) => f.init.method === 'DELETE');
    assert.equal(ended.url, 'http://cam:8889/drone1/daylight/whep/session-1', 'the WHEP session ends at the server too');
    assert.equal(peers.length, 2);
    assert.equal(fetches[fetches.length - 1].url, 'http://cam:8889/drone1/infrared/whep');
});

test('a WHEP server that refuses falls back to HLS where the browser plays it', async () => {
    const { kind, videos } = boot({ hls: true, answer: () => ({ status: 404 }) });
    kind.render(ctx({ whep: 'http://cam/whep', hls: 'http://cam/index.m3u8' }));
    await settle();
    assert.equal(videos[0].getAttribute('src'), 'http://cam/index.m3u8');
    assert.ok(videos[0].played > 0);
});

test('when nothing can be played the element says why and offers to try again', async () => {
    const { kind, peers } = boot({ answer: () => ({ status: 404 }) });
    const node = kind.render(ctx({ whep: 'http://cam/whep', hls: 'http://cam/index.m3u8' }));
    await settle();
    assert.equal(statusText(node), 'T:control.video.noHls', 'WHEP refused, and this browser plays no HLS');
    const alone = kind.render(Object.assign(ctx({ whep: 'http://cam/whep' }), { element: { id: 'cam2' } }));
    await settle();
    assert.equal(statusText(alone), 'T:control.video.refused{"status":404}', 'a refusal says what the server answered');
    const retry = node.children[2].children[1];
    assert.equal(retry.hidden, false);
    retry.listeners.click[0]();
    await settle();
    assert.equal(peers.length, 3, 'trying again opens a new session (the second element opened one of its own)');
});

test('without an address the element says so and opens nothing', async () => {
    const { kind, peers, fetches } = boot();
    const node = kind.render(ctx({ channel: 'Daylight' }));
    await settle();
    assert.equal(statusText(node), 'T:control.video.noAddress');
    assert.equal(peers.length + fetches.length, 0);
});

test('the gallery draws a sketch and connects to nothing', async () => {
    const { kind, peers } = boot();
    const node = kind.render(ctx({ whep: 'http://cam/whep' }, { preview: true }));
    await settle();
    assert.ok(node.className.includes('bowire-cv-preview'));
    assert.equal(peers.length, 0);
});

// #1246 — switching the channel from the element.

const channelBinding = { id: 'channel', input: 'cam', service: 'VideoManager', method: 'ConfigVideoChannel',
    template: '{"VideoChannelName":""}', valuePath: 'VideoChannelName', min: 0, max: 1, neutral: 0, choices: ['Daylight', 'Infrared'] };

test('with a choice binding it shows a button per channel and marks the active one', () => {
    const { kind } = boot();
    const node = kind.render(ctx({ channel: 'Infrared' }, { bindings: [channelBinding], inControl: false }));
    const bar = node.children[3];
    assert.equal(bar.hidden, false);
    assert.deepEqual(bar.children.map((b) => b.textContent), ['Daylight', 'Infrared']);
    assert.deepEqual(bar.children.map((b) => b.attrs['aria-pressed']), ['false', 'true']);
    assert.equal(node.children[1].hidden, true, 'the buttons name the channel; the badge steps back');
});

test('watching, the buttons send nothing; in control a press sends the channel\'s index', () => {
    const { kind } = boot();
    const sent = [];
    const input = (i) => sent.push(i);
    const node = kind.render(ctx({ channel: 'Daylight' }, { bindings: [channelBinding], inControl: false, input }));
    const infrared = node.children[3].children[1];
    assert.equal(infrared.disabled, true);
    assert.equal(infrared.title, 'T:control.video.takeControl');
    infrared.listeners.click[0]();
    assert.deepEqual(sent, [], 'nothing without control');
    kind.update(node, ctx({ channel: 'Daylight' }, { bindings: [channelBinding], inControl: true, input }));
    assert.equal(infrared.disabled, false);
    infrared.listeners.click[0]();
    assert.deepEqual(sent, [1]);
});

// #1338 — the channels the camera reports.

const fedBinding = Object.assign({}, channelBinding, { choices: [], choicesFeed: 'cam-channels', max: 15 });
const channelsFeed = { id: 'cam-channels', element: 'cam', value: 'channels', valuePath: 'Status.AvailableVideoChannels' };

test('with a choices feed it shows a button per reported channel and follows the list', () => {
    const { kind } = boot();
    const sent = [];
    const fed = (list, active) => ctx({ channel: active, channels: list },
        { bindings: [fedBinding], feeds: { channels: channelsFeed }, inControl: true, input: (i) => sent.push(i) });
    const node = kind.render(fed(['Daylight', 'Infrared'], 'Daylight'));
    const bar = node.children[3];
    assert.deepEqual(bar.children.map((b) => b.textContent), ['Daylight', 'Infrared']);
    kind.update(node, fed(['Daylight', 'Infrared', 'NightVision'], 'NightVision'));
    assert.deepEqual(bar.children.map((b) => b.textContent), ['Daylight', 'Infrared', 'NightVision'], 'a third channel, a third button');
    assert.deepEqual(bar.children.map((b) => b.attrs['aria-pressed']), ['false', 'false', 'true']);
    bar.children[2].listeners.click[0]();
    assert.deepEqual(sent, [2], 'the index into the reported list');
});

test('with a choices feed and nothing reported yet there are no channel buttons', () => {
    const { kind } = boot();
    const node = kind.render(ctx({ channel: 'Daylight' }, { bindings: [fedBinding], feeds: { channels: channelsFeed } }));
    assert.equal(node.children[3].hidden, true);
    assert.equal(node.children[1].hidden, false, 'the active channel still shows');
});

test('fixed choices win over a choices feed', () => {
    const { kind } = boot();
    const both = Object.assign({}, fedBinding, { choices: ['Daylight', 'Infrared'] });
    const node = kind.render(ctx({ channel: 'Daylight', channels: ['A', 'B', 'C'] }, { bindings: [both], feeds: { channels: channelsFeed } }));
    assert.deepEqual(node.children[3].children.map((b) => b.textContent), ['Daylight', 'Infrared']);
});

test('without a choice binding there are no channel buttons', () => {
    const { kind } = boot();
    const node = kind.render(ctx({ channel: 'Daylight' }, { bindings: [Object.assign({}, channelBinding, { choices: [] })] }));
    assert.equal(node.children[3].hidden, true);
    assert.equal(node.children[1].hidden, false, 'the active channel still shows');
});
