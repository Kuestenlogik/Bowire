// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0
//
// #1245 — a video element for the control panel: it plays the camera stream
// whose browser address its feeds fill and shows the active channel. An
// element kind the panel takes from a UI extension (#1193): this bundle
// registers how to draw it, the package's descriptor declares it to the host.
//
// Values: `whep`, a WebRTC WHEP endpoint, played with the browser's own
// WebRTC and tried first; `hls`, an HLS playlist, played where the browser
// plays HLS itself; `channel`, the active channel's name. A feed's value path
// may read the active channel's address with `{channel}`:
// Settings.AdditionalInfo[Name=WhepUri.{channel}].StrValue.
//
// #1246 — the element takes input: with a binding whose choices are the
// channels, it shows a button per channel, marks the active one and, in
// control, sends the index of the one pressed through the panel's input.
// Watching, the buttons show but send nothing.
//
// #1338 — `channels`, the list of channels the camera reports: a binding whose
// choices feed is the feed of that value (or any other of the element's
// values) offers a button per reported channel, so a camera with a third
// channel shows a third button without a change to the cockpit. Fixed choices
// win where a binding has both.
//
// One player per cockpit element, so the panel drawing again keeps the
// stream. A changed address starts it again; an element that leaves the page
// closes its stream. Without an address, or when nothing can be played, the
// element says why instead of showing a black frame.
(function () {
    'use strict';

    var HLS_TYPE = 'application/vnd.apple.mpegurl';
    var players = {};
    var watching = false;

    function t(key, params) {
        var api = window.BowireExtensions || window.__bowireExtFramework;
        if (api && typeof api.t === 'function') return api.t(key, params);
        return key;
    }

    // ---- what to play: no DOM ---------------------------------------------

    function address(v) {
        return typeof v === 'string' && /^https?:\/\/\S+$/i.test(v.trim()) ? v.trim() : '';
    }

    /**
     * What the element shows for its values: the sources to try in order
     * (WHEP before HLS), the channel's name, and why there is nothing to play.
     */
    function videoFace(ctx) {
        var v = (ctx && ctx.values) || {};
        var channel = v.channel === undefined || v.channel === null ? '' : String(v.channel);
        if (ctx && ctx.error) return { sources: [], channel: channel, reason: t('control.video.failed', { reason: ctx.error }) };
        var sources = [];
        if (address(v.whep)) sources.push({ kind: 'whep', url: address(v.whep) });
        if (address(v.hls)) sources.push({ kind: 'hls', url: address(v.hls) });
        return { sources: sources, channel: channel, reason: sources.length ? '' : t('control.video.noAddress') };
    }

    /**
     * #1246: the channels the element switches between: the choices of its
     * first binding that has some; #1338 else the list its choices feed
     * reported, as the element's value that feed fills.
     */
    function channelChoices(ctx) {
        var bindings = (ctx && ctx.bindings) || [];
        var fixed = bindings.find(function (b) { return Array.isArray(b.choices) && b.choices.length; });
        if (fixed) return fixed.choices.slice();
        var fed = bindings.find(function (b) { return b.choicesFeed; });
        if (!fed) return [];
        var feeds = (ctx && ctx.feeds) || {};
        var name = Object.keys(feeds).find(function (k) { return feeds[k] && feeds[k].id === fed.choicesFeed; });
        var list = name !== undefined && ctx.values ? ctx.values[name] : undefined;
        return Array.isArray(list) ? list.filter(function (c) { return c !== null && c !== undefined; }).map(String) : [];
    }

    function sourcesKey(sources) {
        return sources.map(function (s) { return s.kind + ' ' + s.url; }).join('\n');
    }

    // ---- playing ------------------------------------------------------------

    /** Resolves once the connection has gathered its candidates: the offer then carries them all. */
    function gathered(pc) {
        if (pc.iceGatheringState === 'complete') return Promise.resolve();
        return new Promise(function (resolve) {
            pc.addEventListener('icegatheringstatechange', function check() {
                if (pc.iceGatheringState !== 'complete') return;
                pc.removeEventListener('icegatheringstatechange', check);
                resolve();
            });
        });
    }

    function createPlayer(id) {
        var node = document.createElement('div');
        node.className = 'bowire-cv';
        node.setAttribute('data-element', id);
        var video = document.createElement('video');
        video.className = 'bowire-cv-video';
        video.muted = true;
        video.autoplay = true;
        video.playsInline = true;
        video.setAttribute('muted', '');
        video.setAttribute('playsinline', '');
        var channel = document.createElement('span');
        channel.className = 'bowire-cv-channel';
        var status = document.createElement('div');
        status.className = 'bowire-cv-status';
        status.setAttribute('role', 'status');
        var text = document.createElement('span');
        var retry = document.createElement('button');
        retry.type = 'button';
        retry.className = 'bowire-cv-retry';
        retry.textContent = t('control.video.retry');
        retry.hidden = true;
        status.appendChild(text);
        status.appendChild(retry);
        var bar = document.createElement('div');
        bar.className = 'bowire-cv-channels';
        bar.setAttribute('role', 'group');
        bar.setAttribute('aria-label', t('control.video.channels'));
        bar.hidden = true;
        node.appendChild(video);
        node.appendChild(channel);
        node.appendChild(status);
        node.appendChild(bar);

        var p = { id: id, node: node, video: video, key: null, sources: [], run: 0, pc: null, resource: '', abort: null, playing: false,
            ctx: null, choicesKey: '', buttons: [] };

        /** #1246: a button per channel; the active one pressed, all of them disabled out of control. */
        function showChannels(ctx, active) {
            var choices = channelChoices(ctx);
            var key = choices.join('\n');
            if (key !== p.choicesKey) {
                p.choicesKey = key;
                while (bar.firstChild) bar.removeChild(bar.firstChild);
                p.buttons = choices.map(function (name, index) {
                    var b = document.createElement('button');
                    b.type = 'button';
                    b.className = 'bowire-cv-channel-button';
                    b.textContent = name;
                    b.addEventListener('click', function () {
                        if (p.ctx && p.ctx.inControl && typeof p.ctx.input === 'function') p.ctx.input(index);
                    });
                    bar.appendChild(b);
                    return b;
                });
            }
            bar.hidden = !choices.length;
            channel.hidden = !!choices.length;
            var live = !!(ctx && ctx.inControl);
            p.buttons.forEach(function (b, index) {
                var on = choices[index] === active;
                b.setAttribute('aria-pressed', on ? 'true' : 'false');
                b.className = 'bowire-cv-channel-button' + (on ? ' bowire-cv-channel-on' : '');
                b.disabled = !live;
                b.title = live ? '' : t('control.video.takeControl');
            });
        }

        function say(message, canRetry) {
            text.textContent = message;
            status.hidden = !message;
            retry.hidden = !canRetry;
        }

        function stop() {
            p.run++;
            p.playing = false;
            if (p.abort) { try { p.abort.abort(); } catch (e) { /* already done */ } p.abort = null; }
            if (p.pc) { try { p.pc.close(); } catch (e) { /* already closed */ } p.pc = null; }
            if (p.resource) {
                // The WHEP session ends at the server too; nothing waits for the answer.
                var gone = p.resource;
                p.resource = '';
                try { window.fetch(gone, { method: 'DELETE', keepalive: true }).catch(function () { /* the server ends it on its own */ }); } catch (e) { /* the same */ }
            }
            video.onplaying = null;
            video.onerror = null;
            try { video.pause(); } catch (e) { /* not playing */ }
            video.srcObject = null;
            if (video.getAttribute('src')) { video.removeAttribute('src'); try { video.load(); } catch (e) { /* nothing loaded */ } }
        }

        /** Try the sources from `index` on; the next one when one fails. */
        function start(index, why) {
            var run = ++p.run;
            var source = p.sources[index];
            if (!source) {
                say(why || t('control.video.noAddress'), !!why);
                return;
            }
            var next = function (reason) { if (run === p.run) { cleanup(); start(index + 1, reason); } };
            var cleanup = function () {
                if (p.pc) { try { p.pc.close(); } catch (e) { /* closed */ } p.pc = null; }
                p.resource = '';
            };
            say(t('control.video.connecting'), false);
            video.onplaying = function () { if (run === p.run) { p.playing = true; say('', false); } };
            video.onerror = function () { if (run === p.run) next(t('control.video.cannotPlay')); };
            if (source.kind === 'hls') {
                if (typeof video.canPlayType !== 'function' || !video.canPlayType(HLS_TYPE)) { next(t('control.video.noHls')); return; }
                video.src = source.url;
                playNow();
                return;
            }
            if (typeof window.RTCPeerConnection !== 'function') { next(t('control.video.noWebRtc')); return; }
            var pc = new window.RTCPeerConnection();
            p.pc = pc;
            pc.addTransceiver('video', { direction: 'recvonly' });
            pc.addTransceiver('audio', { direction: 'recvonly' });
            pc.ontrack = function (ev) {
                if (run !== p.run) return;
                // The element gathers the session's tracks into a stream of its
                // own: a server may name no stream for a track (no msid), or
                // name one for the audio only.
                var stream = video.srcObject || (typeof window.MediaStream === 'function' ? new window.MediaStream() : null);
                if (!stream) return;
                if (stream.getTracks().indexOf(ev.track) < 0) stream.addTrack(ev.track);
                if (video.srcObject !== stream) { video.srcObject = stream; playNow(); }
            };
            pc.onconnectionstatechange = function () {
                if (run !== p.run) return;
                if (pc.connectionState === 'failed') next(t('control.video.lost'));
                else if (pc.connectionState === 'disconnected' || pc.connectionState === 'closed') {
                    p.playing = false;
                    say(t('control.video.lost'), true);
                }
            };
            var abort = typeof AbortController === 'function' ? new AbortController() : null;
            p.abort = abort;
            pc.createOffer()
                .then(function (offer) { return pc.setLocalDescription(offer); })
                .then(function () { return gathered(pc); })
                .then(function () {
                    if (run !== p.run) return null;
                    return window.fetch(source.url, {
                        method: 'POST', headers: { 'Content-Type': 'application/sdp' },
                        body: pc.localDescription.sdp, signal: abort ? abort.signal : undefined,
                    });
                })
                .then(function (resp) {
                    if (!resp || run !== p.run) return null;
                    if (!resp.ok) { var refused = new Error(t('control.video.refused', { status: resp.status })); refused.said = true; throw refused; }
                    var location = resp.headers && typeof resp.headers.get === 'function' ? resp.headers.get('Location') : null;
                    if (location) { try { p.resource = new URL(location, source.url).href; } catch (e) { p.resource = ''; } }
                    return resp.text();
                })
                .then(function (sdp) {
                    if (sdp === null || sdp === undefined || run !== p.run) return null;
                    return pc.setRemoteDescription({ type: 'answer', sdp: sdp });
                })
                .catch(function (e) {
                    if (run !== p.run || (e && e.name === 'AbortError')) return;
                    next(e && e.said ? e.message : t('control.video.failed', { reason: (e && e.message) || String(e) }));
                });
        }

        function playNow() {
            var played;
            try { played = video.play(); } catch (e) { played = null; }
            if (played && typeof played.catch === 'function') played.catch(function () { /* resumed once the element is on the page */ });
        }

        retry.addEventListener('click', function () { stop(); start(0); });

        /** Follow the element's values: the same sources keep playing, new ones start again. */
        p.show = function (ctx) {
            var face = videoFace(ctx);
            p.ctx = ctx;
            channel.textContent = face.channel;
            showChannels(ctx, face.channel);
            var key = sourcesKey(face.sources);
            if (key === p.key) return;
            stop();
            p.key = key;
            p.sources = face.sources;
            if (!face.sources.length) { say(face.reason, false); return; }
            start(0);
        };
        p.stop = function () { stop(); p.key = null; };
        /** Moved on the page: the browser pauses a moved media element. */
        p.resume = function () { if (p.key && video.paused && (video.srcObject || video.getAttribute('src'))) playNow(); };
        return p;
    }

    /**
     * The panel draws again by moving the element's node: resume a paused
     * stream once it is back on the page, and close the stream of an element
     * that is gone. Driven by the page's own changes, not a timer.
     */
    function watchPage() {
        if (watching || typeof window.MutationObserver !== 'function' || !document.body) return;
        watching = true;
        new window.MutationObserver(function () {
            Object.keys(players).forEach(function (id) {
                var p = players[id];
                if (p.node.isConnected) { p.resume(); return; }
                p.stop();
                delete players[id];
            });
        }).observe(document.body, { childList: true, subtree: true });
    }

    function render(ctx) {
        if (ctx.preview) {
            var sketch = document.createElement('div');
            sketch.className = 'bowire-cv bowire-cv-preview';
            sketch.setAttribute('role', 'img');
            sketch.setAttribute('aria-label', t('control.instrument.video'));
            return sketch;
        }
        var id = (ctx.element && ctx.element.id) || '';
        var p = players[id];
        if (!p) {
            p = createPlayer(id);
            players[id] = p;
            watchPage();
        }
        p.node.setAttribute('aria-label', (ctx.element && ctx.element.label) || t('control.instrument.video'));
        p.show(ctx);
        return p.node;
    }

    function update(node, ctx) {
        var p = players[(ctx.element && ctx.element.id) || ''];
        if (p && p.node === node) p.show(ctx);
    }

    var api = window.BowireExtensions;
    if (!api || typeof api.registerControlElement !== 'function') return;
    api.registerControlElement({
        kind: 'kuestenlogik.video',
        // Read when the panel shows it, so it follows the language.
        get label() { return t('control.instrument.video'); },
        values: ['whep', 'hls', 'channel', 'channels'],
        takesInput: true,
        // #1290: instruments and controls may lie over the picture.
        hostsOverlays: true,
        face: videoFace,
        channels: channelChoices,
        render: render,
        update: update,
    });
})();
