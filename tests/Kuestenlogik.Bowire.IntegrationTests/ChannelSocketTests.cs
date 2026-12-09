// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Kuestenlogik.Bowire.Invoke.V1;
using Kuestenlogik.Bowire.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.IntegrationTests;

/// <summary>
/// The WebSocket form of <c>bowire.invoke.v1.Invoke/Channel</c> at
/// <c>{basePath}/api/v1/channel</c>: one proto-JSON message per text frame,
/// the open as the first message, and the outcome as the close code (1000 on
/// OK, otherwise 4000 + the gRPC status code). Every host here is a plain
/// <c>AddBowire</c> + <c>MapBowire</c> host that never calls
/// <c>UseWebSockets</c> itself.
/// </summary>
public sealed class ChannelSocketTests
{
    /// <summary>
    /// A duplex plugin whose channel echoes every message it is sent. Its
    /// constructor takes an argument so plugin discovery, which scans loaded
    /// assemblies for parameterless plugins, never picks it up in other hosts.
    /// </summary>
    private sealed class EchoPlugin(string id = "grpc") : IBowireProtocol
    {
        public string Id => id;
        public string Name => "echo";
        public string IconSvg => "<svg/>";
        public EchoChannel? Last { get; private set; }
        public bool ThrowOnClose { get; init; }

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            Last = new EchoChannel { ThrowOnClose = ThrowOnClose };
            return Task.FromResult<IBowireChannel?>(Last);
        }
    }

    private sealed class EchoChannel : IBowireChannel
    {
        private readonly Channel<string> _echo = Channel.CreateUnbounded<string>();
        private int _sent;

        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Id => "echo-1";
        public bool IsClientStreaming => true;
        public bool IsServerStreaming => true;
        public int SentCount => _sent;
        public bool IsClosed { get; private set; }
        public long ElapsedMs => 1;
        public bool ThrowOnClose { get; init; }

        public Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default)
        {
            // A message the plugin cannot read, as a gRPC channel refuses JSON
            // that does not fit the input type.
            if (jsonMessage.StartsWith("{ not", StringComparison.Ordinal))
                throw new JsonException("'n' is an invalid start of a property name.");
            Interlocked.Increment(ref _sent);
            _echo.Writer.TryWrite(jsonMessage);
            FirstSend.TrySetResult();
            return Task.FromResult(true);
        }

        public Task CloseAsync(CancellationToken ct = default)
        {
            // A sidecar whose process died: its pipe is gone.
            if (ThrowOnClose) throw new IOException("The pipe has been ended.");
            IsClosed = true;
            _echo.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<string> ReadResponsesAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var message in _echo.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return message;
        }

        public ValueTask DisposeAsync()
        {
            Disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<ClientWebSocket> Connect(InvokeServiceTests.Host host)
    {
        var socket = new ClientWebSocket();
        var uri = new UriBuilder(host.Http.BaseAddress!) { Scheme = "ws", Path = "/bowire/api/v1/channel" }.Uri;
        await socket.ConnectAsync(uri, TestContext.Current.CancellationToken);
        return socket;
    }

    private static Task Send(ClientWebSocket socket, string json)
        => socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);

    /// <summary>Every message the server sends until it closes, then the close status.</summary>
    private static async Task<(List<JsonElement> Messages, int? Status)> ReadToClose(ClientWebSocket socket)
    {
        var messages = new List<JsonElement>();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            using var text = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken);
                await text.WriteAsync(buffer.AsMemory(0, result.Count), TestContext.Current.CancellationToken);
            }
            while (!result.EndOfMessage);
            if (result.MessageType == WebSocketMessageType.Close)
                return (messages, (int?)socket.CloseStatus);
            messages.Add(JsonDocument.Parse(text.ToArray()).RootElement.Clone());
        }
    }

    private const string Open = """{ "open": { "call": { "serverUrl": "http://allowed.example", "service": "echo.Echo", "method": "Chat" }, "methodType": "Duplex" } }""";

    [Fact]
    public async Task Channel_OpenSendClose_EchoesAndEndsWithDone()
    {
        await using var host = await InvokeServiceTests.StartAsync(new EchoPlugin());
        using var socket = await Connect(host);

        await Send(socket, Open);
        await Send(socket, """{ "send": "{\"text\":\"hi\"}" }""");
        await Send(socket, """{ "close": true }""");
        var (messages, status) = await ReadToClose(socket);

        Assert.Equal(1000, status);
        Assert.Equal(4, messages.Count);
        Assert.True(messages[0].GetProperty("opened").GetProperty("clientStreaming").GetBoolean());
        // The sent ack and the echoed frame race each other; both arrive before done.
        Assert.Contains(messages, m => m.TryGetProperty("sent", out var s) && s.GetProperty("sequence").GetInt32() == 1);
        Assert.Contains(messages, m => m.TryGetProperty("frame", out var f) && f.GetProperty("data").GetString() == "{\"text\":\"hi\"}");
        Assert.Equal(1, messages[3].GetProperty("done").GetProperty("sentCount").GetInt32());
    }

    // #1127 — a frame received on a channel reaches the detectors like a
    // server stream's, under the service and method the channel was opened
    // for, so the viewer it calls for (here the topology) is known.
    [Fact]
    public async Task Channel_ReceivedFrame_IsProbedUnderTheMethodTheChannelWasOpenedFor()
    {
        await using var host = await InvokeServiceTests.StartAsync(new EchoPlugin());
        var effective = new Uri("/bowire/api/semantics/effective?service=WebSocket&method=%2Fws%2Fjson", UriKind.Relative);
        using (var before = await host.Http.GetAsync(effective, TestContext.Current.CancellationToken))
            Assert.DoesNotContain("topology", await before.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);

        using var socket = await Connect(host);
        await Send(socket, """{ "open": { "call": { "serverUrl": "http://allowed.example", "service": "WebSocket", "method": "/ws/json" }, "methodType": "Duplex" } }""");
        await Send(socket, """{ "send": "{\"topology\":{\"nodes\":[{\"id\":\"a\"}]}}" }""");
        await Send(socket, """{ "close": true }""");
        // Reading the channel to its close is the handshake that the frame
        // went through the pipeline.
        var (_, status) = await ReadToClose(socket);
        Assert.Equal(1000, status);

        using var after = await host.Http.GetAsync(effective, TestContext.Current.CancellationToken);
        after.EnsureSuccessStatusCode();
        Assert.Contains("topology", await after.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Channel_FirstMessageNotOpen_ClosesWith4003()
    {
        await using var host = await InvokeServiceTests.StartAsync(new EchoPlugin());
        using var socket = await Connect(host);

        await Send(socket, """{ "send": "{}" }""");
        var (messages, status) = await ReadToClose(socket);

        Assert.Equal(4003, status); // InvalidArgument
        var error = Assert.Single(messages);
        Assert.Equal(3, error.GetProperty("code").GetInt32());
        Assert.Equal("INVALID_INPUT", error.GetProperty("details")[0].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Channel_OpenWithoutAMethod_ClosesWith4003()
    {
        await using var host = await InvokeServiceTests.StartAsync(new EchoPlugin());
        using var socket = await Connect(host);

        await Send(socket, """{ "open": { "call": { "serverUrl": "http://allowed.example", "service": "echo.Echo" }, "methodType": "Duplex" } }""");
        var (messages, status) = await ReadToClose(socket);

        Assert.Equal(4003, status);
        var error = Assert.Single(messages);
        Assert.Equal("INVALID_INPUT", error.GetProperty("details")[0].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Channel_RefusedTarget_ClosesWith4007()
    {
        await using var host = await InvokeServiceTests.StartAsync(new EchoPlugin(), o => o.AllowedServerUrls.Add("http://allowed.example"));
        using var socket = await Connect(host);

        await Send(socket, Open.Replace("allowed.example", "blocked.example", StringComparison.Ordinal));
        var (messages, status) = await ReadToClose(socket);

        Assert.Equal(4007, status); // PermissionDenied
        // The close reason is truncated; the full status is the last frame.
        var error = Assert.Single(messages);
        Assert.Equal("TARGET_NOT_ALLOWED", error.GetProperty("details")[0].GetProperty("reason").GetString());
        Assert.Contains("--allowed-server-url", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(socket.CloseStatusDescription));
    }

    [Fact]
    public async Task Channel_ClientDisconnects_DisposesPluginChannel()
    {
        var plugin = new EchoPlugin();
        await using var host = await InvokeServiceTests.StartAsync(plugin);
        var socket = await Connect(host);

        await Send(socket, Open);
        // The channel is open and the first send reached the plugin before the tab goes away.
        var buffer = new byte[4096];
        var opened = await socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken);
        Assert.Contains("opened", Encoding.UTF8.GetString(buffer, 0, opened.Count), StringComparison.Ordinal);
        await Send(socket, """{ "send": "{}" }""");
        await plugin.Last!.FirstSend.Task.WaitAsync(TestContext.Current.CancellationToken);
        socket.Abort();
        socket.Dispose();

        await plugin.Last.Disposed.Task.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Channel_PlainHost_UpgradesWithoutItsOwnUseWebSockets()
    {
        await using var host = await InvokeServiceTests.StartAsync(new EchoPlugin());

        using var socket = await Connect(host);

        Assert.Equal(WebSocketState.Open, socket.State);
    }

    // A browser sends an Origin with every WebSocket upgrade and, unlike a
    // cross-origin POST, lets the page read what comes back. A page on
    // another site must not get a channel through the operator's Bowire.
    [Fact]
    public async Task Channel_ForeignOrigin_IsRefusedBeforeAnythingIsDialled()
    {
        var plugin = new EchoPlugin();
        await using var host = await InvokeServiceTests.StartAsync(plugin);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", "http://evil.example");
        var uri = new UriBuilder(host.Http.BaseAddress!) { Scheme = "ws", Path = "/bowire/api/v1/channel" }.Uri;

        var refused = await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(uri, TestContext.Current.CancellationToken));

        Assert.Contains("403", refused.Message, StringComparison.Ordinal);
        Assert.Null(plugin.Last);
    }

    [Fact]
    public async Task Channel_SameOrigin_IsAccepted()
    {
        await using var host = await InvokeServiceTests.StartAsync(new EchoPlugin());
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", host.Http.BaseAddress!.GetLeftPart(UriPartial.Authority));
        var uri = new UriBuilder(host.Http.BaseAddress!) { Scheme = "ws", Path = "/bowire/api/v1/channel" }.Uri;

        await socket.ConnectAsync(uri, TestContext.Current.CancellationToken);

        Assert.Equal(WebSocketState.Open, socket.State);
    }

    [Fact]
    public async Task Channel_AnOriginFromConfiguration_IsAccepted()
    {
        await using var host = await InvokeServiceTests.StartAsync(new EchoPlugin(), o => o.AllowedChannelOrigins.Add("https://app.example"));
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", "https://app.example");
        var uri = new UriBuilder(host.Http.BaseAddress!) { Scheme = "ws", Path = "/bowire/api/v1/channel" }.Uri;

        await socket.ConnectAsync(uri, TestContext.Current.CancellationToken);

        Assert.Equal(WebSocketState.Open, socket.State);
    }

    // Bowire's WebSocket middleware serves its own route only: a host that
    // restricts origins on its own sockets keeps that restriction.
    [Fact]
    public async Task HostWebSockets_KeepTheHostsOwnOriginRestriction()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(System.Net.IPAddress.Loopback, 0));
        builder.Services.AddBowire();
        await using var app = builder.Build();
        var options = new WebSocketOptions();
        options.AllowedOrigins.Add("https://app.example");
        app.UseWebSockets(options);
        app.Map("/own-socket", async (HttpContext ctx) =>
        {
            using var own = await ctx.WebSockets.AcceptWebSocketAsync();
            await own.CloseAsync(WebSocketCloseStatus.NormalClosure, "", ctx.RequestAborted);
        });
        app.MapBowire("/bowire");
        await app.StartAsync(TestContext.Current.CancellationToken);

        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", "http://evil.example");
        var uri = new UriBuilder(app.Urls.First()) { Scheme = "ws", Path = "/own-socket" }.Uri;

        var refused = await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(uri, TestContext.Current.CancellationToken));
        Assert.Contains("403", refused.Message, StringComparison.Ordinal);
    }

    // A typo in one message is the user's input, not a broken upstream: the
    // send is rejected with the reason and the session goes on.
    [Fact]
    public async Task Channel_AMessageThePluginCannotRead_IsRejectedAndTheChannelStaysOpen()
    {
        await using var host = await InvokeServiceTests.StartAsync(new EchoPlugin());
        using var socket = await Connect(host);

        await Send(socket, Open);
        await Send(socket, """{ "send": "{ not json" }""");
        await Send(socket, """{ "send": "{\"text\":\"after\"}" }""");
        await Send(socket, """{ "close": true }""");
        var (messages, status) = await ReadToClose(socket);

        Assert.Equal(1000, status);
        var rejected = Assert.Single(messages, m => m.TryGetProperty("sendRejected", out _)).GetProperty("sendRejected");
        Assert.Equal("INVALID_INPUT", rejected.GetProperty("reason").GetString());
        Assert.Equal(3, rejected.GetProperty("code").GetInt32());
        Assert.Contains("invalid start", rejected.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Contains(messages, m => m.TryGetProperty("frame", out var f) && f.GetProperty("data").GetString() == "{\"text\":\"after\"}");
        Assert.Equal(1, messages[^1].GetProperty("done").GetProperty("sentCount").GetInt32());
    }

    // A plugin whose close throws (a sidecar that died) ends the call with
    // its status; the client is told instead of waiting for done forever.
    [Fact]
    public async Task Channel_APluginWhoseCloseThrows_EndsWithAStatusInsteadOfHanging()
    {
        await using var host = await InvokeServiceTests.StartAsync(new EchoPlugin { ThrowOnClose = true });
        using var socket = await Connect(host);

        await Send(socket, Open);
        await Send(socket, """{ "close": true }""");
        var (messages, status) = await ReadToClose(socket);

        Assert.Equal(4014, status); // Unavailable
        Assert.Equal("UPSTREAM_ERROR", messages[^1].GetProperty("details")[0].GetProperty("reason").GetString());
        Assert.Contains("pipe has been ended", messages[^1].GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Channel_PlainHttpGet_IsRefusedWithoutUpgrade()
    {
        await using var host = await InvokeServiceTests.StartAsync(new EchoPlugin());

        using var response = await host.Http.GetAsync(new Uri("/bowire/api/v1/channel", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>The base path in front of every gRPC path, as Bowire maps its services under it.</summary>
    private sealed class BasePathHandler(string basePath) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new UriBuilder(request.RequestUri!) { Path = basePath + request.RequestUri!.AbsolutePath }.Uri;
            return base.SendAsync(request, cancellationToken);
        }
    }

    private static readonly Method<ChannelClientMessage, ChannelServerMessage> s_channel = new(
        MethodType.DuplexStreaming, "bowire.invoke.v1.Invoke", "Channel",
        Marshallers.Create(m => m.ToByteArray(), ChannelClientMessage.Parser.ParseFrom),
        Marshallers.Create(m => m.ToByteArray(), ChannelServerMessage.Parser.ParseFrom));

    [Fact]
    public async Task Channel_OverNativeGrpc_EchoesAndEndsWithDone()
    {
        await using var host = await InvokeServiceTests.StartAsync(new EchoPlugin(), h2c: true);
        using var grpc = GrpcChannel.ForAddress(host.Http.BaseAddress!, new GrpcChannelOptions { HttpHandler = new BasePathHandler("/bowire") { InnerHandler = new SocketsHttpHandler() } });
        using var call = grpc.CreateCallInvoker().AsyncDuplexStreamingCall(s_channel, null, new CallOptions(cancellationToken: TestContext.Current.CancellationToken));

        await call.RequestStream.WriteAsync(new ChannelClientMessage
        {
            Open = new ChannelOpen
            {
                Call = new InvokeRequest { ServerUrl = "http://allowed.example", Service = "echo.Echo", Method = "Chat" },
                MethodType = "Duplex",
            },
        }, TestContext.Current.CancellationToken);
        await call.RequestStream.WriteAsync(new ChannelClientMessage { Send = "{\"text\":\"hi\"}" }, TestContext.Current.CancellationToken);
        await call.RequestStream.CompleteAsync().WaitAsync(TestContext.Current.CancellationToken); // the end of input closes the plugin side

        var received = new List<ChannelServerMessage>();
        await foreach (var message in call.ResponseStream.ReadAllAsync(TestContext.Current.CancellationToken))
            received.Add(message);

        Assert.Equal(StatusCode.OK, call.GetStatus().StatusCode);
        Assert.Equal(ChannelServerMessage.MessageOneofCase.Opened, received[0].MessageCase);
        Assert.Contains(received, m => m.MessageCase == ChannelServerMessage.MessageOneofCase.Sent && m.Sent.Sequence == 1);
        Assert.Contains(received, m => m.MessageCase == ChannelServerMessage.MessageOneofCase.Frame && m.Frame.Data == "{\"text\":\"hi\"}");
        Assert.Equal(1, received[^1].Done.SentCount);
    }
}
