// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Plugins;
using Kuestenlogik.Bowire.Protocol.SocketIo;

namespace Kuestenlogik.Bowire.Protocol.SocketIo.Tests;

/// <summary>
/// Drives <see cref="BowireSocketIoProtocol"/>'s DiscoverAsync / InvokeAsync /
/// InvokeStreamAsync paths against a self-hosted, polling-only Socket.IO v4
/// server built directly on <see cref="HttpListener"/>. SocketIOClient 4.0.3
/// defaults to <c>Transport=Polling</c> with <c>AutoUpgrade=true</c>;
/// advertising an empty <c>upgrades</c> array in the engine.io OPEN packet
/// pins the client to polling, sufficient to exercise the plugin's connect /
/// emit / receive surface without bringing in a Socket.IO server library or
/// adding new NuGet references.
/// </summary>
public sealed class BowireSocketIoProtocolIntegrationTests : IAsyncDisposable
{
    private MiniSocketIoServer? _server;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task DiscoverAsync_Lists_Configured_Events_And_Those_A_Listen_Has_Seen()
    {
        var ct = TestContext.Current.CancellationToken;
        _server = MiniSocketIoServer.Start();
        var protocol = new BowireSocketIoProtocol();
        protocol.Initialize(new SettingsProvider(new()
        {
            ["emitEvents"] = "join-dock",
            ["listenEvents"] = "port-call-changed",
        }));

        var before = Assert.Single(await protocol.DiscoverAsync(_server.Url, showInternalServices: false, ct));
        Assert.Equal("Socket.IO", before.Name);
        Assert.Equal("socketio", before.Package);
        Assert.Equal("socketio", before.Source);
        Assert.Equal(_server.Url, before.OriginUrl);
        Assert.Equal(["emit", "listen", "emit:join-dock", "port-call-changed"], before.Methods.Select(m => m.Name));

        // #1148: a listen learns what the server sends.
        await using (var subscription = await protocol.SubscribeAsync(
                         _server.Url, "Socket.IO", "listen", ["{}"], metadata: null, ct))
        {
            _server.QueueServerEvent("tick", JsonDocument.Parse("\"first\"").RootElement);
            await FirstFrameAsync(subscription, ct);
        }

        var after = Assert.Single(await protocol.DiscoverAsync(_server.Url, showInternalServices: false, ct));
        Assert.Contains(after.Methods, m => m.Name == "tick" && m.MethodType == "ServerStreaming");
    }

    [Fact]
    public async Task A_Learned_Event_Is_Listed_After_A_Restart_And_Can_Be_Forgotten()
    {
        // #1151: the workspace file, a host restart (new plugin, new store),
        // discovery, and forget.
        var ct = TestContext.Current.CancellationToken;
        _server = MiniSocketIoServer.Start();
        var root = Path.Combine(Path.GetTempPath(), $"socketio-learned-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var scope = BowirePluginSettingsScope.Enter("harbor", root);
            var before = new BowireSocketIoProtocol();
            before.Initialize(new StateProvider(new BowirePluginStateStore()));
            await using (var subscription = await before.SubscribeAsync(
                             _server.Url, "Socket.IO", "listen", ["{}"], metadata: null, ct))
            {
                _server.QueueServerEvent("tick", JsonDocument.Parse("\"first\"").RootElement);
                // The event is learned before its frame is written.
                await FirstFrameAsync(subscription, ct);
            }
            Assert.True(File.Exists(Path.Combine(root, "plugin-state.json")));

            var after = new BowireSocketIoProtocol();
            after.Initialize(new StateProvider(new BowirePluginStateStore()));
            var tick = Assert.Single(Assert.Single(await after.DiscoverAsync(_server.Url, false, ct)).Methods, m => m.Name == "tick");
            Assert.True(tick.Learned);

            Assert.True(await after.ForgetLearnedMethodAsync(_server.Url, "Socket.IO", "tick", ct));
            Assert.DoesNotContain(Assert.Single(await after.DiscoverAsync(_server.Url, false, ct)).Methods, m => m.Name == "tick");

            var restarted = new BowireSocketIoProtocol();
            restarted.Initialize(new StateProvider(new BowirePluginStateStore()));
            Assert.DoesNotContain(Assert.Single(await restarted.DiscoverAsync(_server.Url, false, ct)).Methods, m => m.Name == "tick");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DiscoverAsync_ServerThatNeverResponds_ReturnsEmpty()
    {
        var ct = TestContext.Current.CancellationToken;
        // Bind a TCP listener that accepts connections but never returns a
        // valid engine.io OPEN packet, so SocketIOClient times out and the
        // plugin returns [].
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var protocol = new BowireSocketIoProtocol();
        var services = await protocol.DiscoverAsync(
            $"http://127.0.0.1:{port}", showInternalServices: false, ct);

        Assert.Empty(services);
    }

    [Fact]
    public async Task InvokeAsync_With_Ack_Returns_The_Servers_Acknowledgement()
    {
        var ct = TestContext.Current.CancellationToken;
        _server = MiniSocketIoServer.Start();
        JsonElement? received = null;
        _server.OnClientEvent = (name, payload) =>
        {
            received = payload;
            return name == "join-dock" ? JsonSerializer.SerializeToElement(new { joined = true }) : null;
        };

        var protocol = new BowireSocketIoProtocol();
        var result = await protocol.InvokeAsync(
            _server.Url,
            service: "Socket.IO", method: "emit:join-dock",
            jsonMessages: ["{\"data\":\"3\",\"ack\":true}"],
            showInternalServices: false, metadata: null, ct: ct);

        Assert.Equal("OK", result.Status);
        Assert.Equal("join-dock", result.Metadata["event"]);
        using var doc = JsonDocument.Parse(result.Response!);
        Assert.Equal("acknowledged", doc.RootElement.GetProperty("status").GetString());
        Assert.True(doc.RootElement.GetProperty("ack").GetProperty("joined").GetBoolean());
        // The form's text "3" reached the server as the number 3.
        Assert.Equal(JsonValueKind.Number, received!.Value.ValueKind);
        Assert.Equal(3, received.Value.GetInt32());
    }

    [Fact]
    public async Task InvokeAsync_Without_Ack_Returns_Once_Emitted_And_Learns_The_Event()
    {
        var ct = TestContext.Current.CancellationToken;
        _server = MiniSocketIoServer.Start();
        var emitted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.OnClientEvent = (name, _) =>
        {
            emitted.TrySetResult(name);
            return null;
        };

        var protocol = new BowireSocketIoProtocol();
        var result = await protocol.InvokeAsync(
            _server.Url,
            service: "Socket.IO", method: "emit",
            jsonMessages: ["{\"event\":\"radio\",\"data\":{\"text\":\"hello\"}}"],
            showInternalServices: false, metadata: null, ct: ct);

        Assert.Equal("OK", result.Status);
        using (var doc = JsonDocument.Parse(result.Response!))
        {
            Assert.Equal("radio", doc.RootElement.GetProperty("event").GetString());
            Assert.Equal("emitted", doc.RootElement.GetProperty("status").GetString());
        }
        Assert.Equal("radio", await emitted.Task.WaitAsync(ct));

        var svc = Assert.Single(await protocol.DiscoverAsync(_server.Url, showInternalServices: false, ct));
        Assert.Contains(svc.Methods, m => m.Name == "emit:radio" && m.MethodType == "Unary");
    }

    [Fact]
    public async Task InvokeAsync_MalformedPayload_DefaultsToMessageEvent()
    {
        var ct = TestContext.Current.CancellationToken;
        _server = MiniSocketIoServer.Start();

        // Not JSON: sent as the text argument of the event "message".
        var protocol = new BowireSocketIoProtocol();
        var result = await protocol.InvokeAsync(
            _server.Url,
            service: "Socket.IO", method: "socketio/emit",
            jsonMessages: ["not-json-at-all"],
            showInternalServices: false, metadata: null, ct: ct);

        Assert.Equal("OK", result.Status);
        Assert.Equal("message", result.Metadata["event"]);
    }

    [Fact]
    public async Task Subscribe_ListenForAllEvents_YieldsEverything()
    {
        var ct = TestContext.Current.CancellationToken;
        _server = MiniSocketIoServer.Start();
        var protocol = new BowireSocketIoProtocol();

        // Once SubscribeAsync returns the client is connected and listening.
        await using var subscription = await protocol.SubscribeAsync(
            _server.Url, "Socket.IO", "listen", ["{}"], metadata: null, ct);
        _server.QueueServerEvent("alpha", JsonDocument.Parse("\"one\"").RootElement);
        _server.QueueServerEvent("beta", JsonDocument.Parse("\"two\"").RootElement);

        var names = new List<string?>();
        await foreach (var msg in subscription.ReadFramesAsync(ct))
        {
            using var d = JsonDocument.Parse(msg);
            names.Add(d.RootElement.GetProperty("event").GetString());
            if (names.Count == 2) break;
        }

        Assert.Equal(["alpha", "beta"], names);
    }

    [Fact]
    public async Task Subscribe_PerEventMethod_FiltersToSingleEventName()
    {
        var ct = TestContext.Current.CancellationToken;
        _server = MiniSocketIoServer.Start();
        var protocol = new BowireSocketIoProtocol();

        await using var subscription = await protocol.SubscribeAsync(
            _server.Url, "Socket.IO", "ping", [], metadata: null, ct);
        _server.QueueServerEvent("ping", JsonDocument.Parse("1").RootElement);
        _server.QueueServerEvent("pong", JsonDocument.Parse("2").RootElement);
        _server.QueueServerEvent("ping", JsonDocument.Parse("3").RootElement);

        var data = new List<int>();
        await foreach (var msg in subscription.ReadFramesAsync(ct))
        {
            using var doc = JsonDocument.Parse(msg);
            Assert.Equal("ping", doc.RootElement.GetProperty("event").GetString());
            data.Add(doc.RootElement.GetProperty("data").GetInt32());
            if (data.Count == 2) break;
        }

        Assert.Equal([1, 3], data);
    }

    [Fact]
    public async Task Subscribe_EventFilterFromBody_OverridesGenericListen()
    {
        var ct = TestContext.Current.CancellationToken;
        _server = MiniSocketIoServer.Start();
        var protocol = new BowireSocketIoProtocol();

        await using var subscription = await protocol.SubscribeAsync(
            _server.Url, "Socket.IO", "listen", ["{\"event\":\"targeted\"}"], metadata: null, ct);
        _server.QueueServerEvent("other", JsonDocument.Parse("\"skip\"").RootElement);
        _server.QueueServerEvent("targeted", JsonDocument.Parse("\"keep\"").RootElement);

        using var doc = JsonDocument.Parse(await FirstFrameAsync(subscription, ct));
        Assert.Equal("targeted", doc.RootElement.GetProperty("event").GetString());
    }

    [Fact]
    public async Task InvokeStreamAsync_Yields_The_Subscriptions_Frames_And_Ends_On_Cancel()
    {
        var ct = TestContext.Current.CancellationToken;
        _server = MiniSocketIoServer.Start();
        var protocol = new BowireSocketIoProtocol();
        using var perTest = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _server.QueueServerEvent("tick", JsonDocument.Parse("1").RootElement);

        var count = 0;
        try
        {
            await foreach (var _ in protocol.InvokeStreamAsync(
                               _server.Url, service: "Socket.IO", method: "listen",
                               jsonMessages: [], showInternalServices: false, metadata: null,
                               ct: perTest.Token))
            {
                count++;
                await perTest.CancelAsync();
            }
        }
        catch (OperationCanceledException) when (perTest.IsCancellationRequested)
        {
            // The stream ends with the caller's cancellation.
        }

        Assert.Equal(1, count);
    }

    private static async Task<string> FirstFrameAsync(IBowireStreamSubscription subscription, CancellationToken ct)
    {
        await foreach (var frame in subscription.ReadFramesAsync(ct)) return frame;
        throw new InvalidOperationException("The subscription ended without a frame.");
    }

    private sealed class StateProvider(IBowirePluginState state) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(IBowirePluginState) ? state : null;
    }

    private sealed class SettingsProvider(Dictionary<string, string> values) : IServiceProvider, IBowirePluginSettings
    {
        public object? GetService(Type serviceType) => serviceType == typeof(IBowirePluginSettings) ? this : null;

        public string? GetValue(string pluginId, string key) =>
            pluginId == "socketio" && values.TryGetValue(key, out var v) ? v : null;
    }

    // ---- Mini Socket.IO v4 polling-only server (HttpListener-backed) ----
    //
    // Just enough engine.io / Socket.IO v4 to satisfy SocketIOClient 4.0.3:
    //   - GET /socket.io/?EIO=4&transport=polling (no sid) -> OPEN packet
    //     with upgrades=[] so the client never tries to switch to WS.
    //   - POST .../?sid=...&transport=polling with body "40" (CONNECT) /
    //     "42[...]" (EVENT) -> 200 OK; events fire OnClientEvent.
    //   - GET .../?sid=...&transport=polling (long-poll) -> return queued
    //     server-to-client packets joined by \x1e, or 200 with "6" (NOOP)
    //     when the long-poll window elapses.
    //
    // Built on HttpListener so the test project doesn't need ASP.NET Core
    // framework references just for the integration tests.
    private sealed class MiniSocketIoServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly ConcurrentDictionary<string, ClientSession> _sessions = new();
        private readonly ConcurrentQueue<string> _pendingBroadcasts = new();
        public string Url { get; }
        /// <summary>Called per client event; a non-null result is sent back as the ack when one was asked for.</summary>
        public Func<string, JsonElement?, JsonElement?>? OnClientEvent { get; set; }

        private MiniSocketIoServer(HttpListener listener, int port)
        {
            _listener = listener;
            Url = $"http://127.0.0.1:{port}";
            _loop = Task.Run(AcceptLoopAsync);
        }

        public static MiniSocketIoServer Start()
        {
            // HttpListener doesn't take port-0 directly. Reserve a free
            // ephemeral port by binding a throwaway TCP listener, capturing
            // the kernel-assigned port, and reusing it for the HttpListener
            // prefix. Loopback only, so racing another binder on the same
            // port is exceptionally unlikely in CI.
            for (var attempt = 0; attempt < 8; attempt++)
            {
                int port;
                using (var tcp = new TcpListener(IPAddress.Loopback, 0))
                {
                    tcp.Start();
                    port = ((IPEndPoint)tcp.LocalEndpoint).Port;
                    tcp.Stop();
                }

                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                try
                {
                    listener.Start();
                    return new MiniSocketIoServer(listener, port);
                }
                catch (HttpListenerException) { /* retry on the next free port */ }
            }
            throw new InvalidOperationException("Could not bind a free loopback port.");
        }

        public void QueueServerEvent(string name, JsonElement data)
        {
            var payload = "42" + JsonSerializer.Serialize(new object?[]
            {
                name,
                data.ValueKind == JsonValueKind.Undefined ? null : data.Clone()
            });
            // Push to every live session, and stash a copy for sessions
            // that haven't connected yet so test-setup-before-connect
            // queues still surface to the client once it polls.
            if (_sessions.IsEmpty) _pendingBroadcasts.Enqueue(payload);
            foreach (var session in _sessions.Values)
                session.OutboundQueue.Enqueue(payload);
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            try { _listener.Stop(); } catch { /* best-effort */ }
            try { _listener.Close(); } catch { /* best-effort */ }
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* shutdown */ }
            _cts.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (HttpListenerException) { return; }
                catch (ObjectDisposedException) { return; }
                _ = Task.Run(() => HandleAsync(ctx));
            }
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            try
            {
                if (!ctx.Request.Url!.AbsolutePath.StartsWith("/socket.io", StringComparison.Ordinal))
                {
                    ctx.Response.StatusCode = 404;
                    return;
                }

                var query = ParseQuery(ctx.Request.Url!.Query);
                query.TryGetValue("sid", out var sid);
                query.TryGetValue("transport", out var transport);
                sid ??= "";
                transport ??= "";

                // Reject WebSocket upgrade attempts so the client stays on
                // polling. Empty upgrades[] in the OPEN packet plus a 400
                // here guards against any retry path.
                if (transport == "websocket")
                {
                    ctx.Response.StatusCode = 400;
                    return;
                }

                if (string.IsNullOrEmpty(sid) && ctx.Request.HttpMethod == "GET")
                {
                    await HandleHandshakeAsync(ctx);
                    return;
                }

                if (!_sessions.TryGetValue(sid, out var session))
                {
                    ctx.Response.StatusCode = 400;
                    return;
                }

                if (ctx.Request.HttpMethod == "GET") await HandlePollAsync(ctx, session);
                else if (ctx.Request.HttpMethod == "POST") await HandlePostAsync(ctx, session);
                else ctx.Response.StatusCode = 405;
            }
            catch (Exception ex)
            {
                // Connection died (client hung up, listener stopped, or the
                // response stream was already closed). Nothing the test
                // server can do — surfacing would just spam logs.
                _ = ex;
            }
            finally
            {
                try { ctx.Response.OutputStream.Close(); }
                catch (Exception ex)
                {
                    // Best-effort close on teardown: the stream may already
                    // be disposed or the underlying socket gone.
                    _ = ex;
                }
            }
        }

        private async Task HandleHandshakeAsync(HttpListenerContext ctx)
        {
            var sid = Guid.NewGuid().ToString("N");
            var session = new ClientSession();
            _sessions[sid] = session;

            // Pre-queue the Socket.IO CONNECT ack so the very first poll
            // after the client's POST 40 surfaces it without an extra
            // round-trip. The plugin sets a 10s ConnectionTimeout, so any
            // dragging here costs us real wall-clock time.
            session.OutboundQueue.Enqueue("40{\"sid\":\"" + sid + "\"}");

            // Drain anything the test queued before the client connected
            // so events arrive on the first post-CONNECT poll.
            while (_pendingBroadcasts.TryDequeue(out var pending))
                session.OutboundQueue.Enqueue(pending);

            var openPacket = "0" + JsonSerializer.Serialize(new
            {
                sid,
                upgrades = Array.Empty<string>(),
                pingInterval = 25000,
                pingTimeout = 60000,
                maxPayload = 1_000_000
            });

            await WriteTextAsync(ctx, openPacket);
        }

        private static async Task HandlePollAsync(HttpListenerContext ctx, ClientSession session)
        {
            // Long-poll: wait up to ~3s for a packet. Tests inject events
            // through QueueServerEvent so a tight loop here is fine.
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                if (session.OutboundQueue.TryDequeue(out var first))
                {
                    var packets = new List<string> { first };
                    // Drain back-to-back queued packets so they ride a
                    // single poll response (engine.io v4 joins by \x1e).
                    while (session.OutboundQueue.TryDequeue(out var more))
                        packets.Add(more);
                    await WriteTextAsync(ctx, string.Join('\x1e', packets));
                    return;
                }
                await Task.Delay(25);
            }
            // No traffic this window: NOOP packet ("6") keeps the client
            // polling without it concluding the session has died.
            await WriteTextAsync(ctx, "6");
        }

        private async Task HandlePostAsync(HttpListenerContext ctx, ClientSession session)
        {
            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();

            foreach (var packet in body.Split('\x1e'))
            {
                if (packet.StartsWith("40", StringComparison.Ordinal))
                {
                    // CONNECT: already pre-acked at handshake time.
                    continue;
                }
                if (packet.StartsWith("42", StringComparison.Ordinal))
                {
                    // 42<ack id>[...]: digits before the array ask for an ack.
                    var open = packet.IndexOf('[', StringComparison.Ordinal);
                    if (open < 0) continue;
                    var ackId = packet[2..open];
                    var arrayJson = packet[open..];
                    try
                    {
                        using var doc = JsonDocument.Parse(arrayJson);
                        if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;
                        var name = doc.RootElement[0].GetString() ?? "";
                        JsonElement? payload = doc.RootElement.GetArrayLength() > 1
                            ? doc.RootElement[1].Clone()
                            : null;
                        var ack = OnClientEvent?.Invoke(name, payload);
                        if (ackId.Length > 0)
                        {
                            session.OutboundQueue.Enqueue("43" + ackId + JsonSerializer.Serialize(
                                ack is null ? Array.Empty<object>() : new object[] { ack.Value }));
                        }
                    }
                    catch (JsonException) { /* ignore malformed */ }
                }
            }

            await WriteTextAsync(ctx, "ok");
        }

        private static async Task WriteTextAsync(HttpListenerContext ctx, string body)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/plain; charset=UTF-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(query)) return result;
            var trimmed = query.StartsWith('?') ? query[1..] : query;
            foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq < 0) result[Uri.UnescapeDataString(pair)] = "";
                else result[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
            return result;
        }

        private sealed class ClientSession
        {
            public ConcurrentQueue<string> OutboundQueue { get; } = new();
        }
    }
}
