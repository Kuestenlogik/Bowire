// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Protocol.SocketIo;

namespace Kuestenlogik.Bowire.Protocol.SocketIo.Tests;

/// <summary>
/// Tests for the Socket.IO protocol plugin's identity, defensive guards on
/// <c>DiscoverAsync</c>, and the private message-schema helpers. The
/// connect-and-listen path needs a live Engine.IO peer (Socket.IO is an
/// HTTP-polling/websocket negotiation protocol, not a fixed wire format) —
/// that path is covered by the integration suite. Everything else is
/// exercised here without binding a port.
/// </summary>
public sealed class BowireSocketIoProtocolTests
{
    [Fact]
    public void Identity_Properties_Are_Stable()
    {
        var protocol = new BowireSocketIoProtocol();

        Assert.Equal("Socket.IO", protocol.Name);
        Assert.Equal("socketio", protocol.Id);
        Assert.NotNull(protocol.IconSvg);
        Assert.Contains("<svg", protocol.IconSvg, StringComparison.Ordinal);
    }

    [Fact]
    public void Implements_IBowireProtocol()
    {
        var protocol = new BowireSocketIoProtocol();

        Assert.IsAssignableFrom<IBowireProtocol>(protocol);
    }

    [Fact]
    public void Initialize_Accepts_Null_Service_Provider()
    {
        var protocol = new BowireSocketIoProtocol();

        protocol.Initialize(null);
    }

    [Fact]
    public async Task DiscoverAsync_Empty_Url_Returns_Empty()
    {
        var protocol = new BowireSocketIoProtocol();

        var services = await protocol.DiscoverAsync(
            "", showInternalServices: false, TestContext.Current.CancellationToken);

        Assert.Empty(services);
    }

    [Fact]
    public async Task DiscoverAsync_Whitespace_Url_Returns_Empty()
    {
        var protocol = new BowireSocketIoProtocol();

        var services = await protocol.DiscoverAsync(
            "   ", showInternalServices: false, TestContext.Current.CancellationToken);

        Assert.Empty(services);
    }

    [Fact]
    public async Task DiscoverAsync_Non_Http_Url_Returns_Empty()
    {
        var protocol = new BowireSocketIoProtocol();

        var services = await protocol.DiscoverAsync(
            "ws://example.com", showInternalServices: false, TestContext.Current.CancellationToken);

        Assert.Empty(services);
    }

    [Fact]
    public async Task DiscoverAsync_Unreachable_Server_Returns_Empty()
    {
        // 127.0.0.2:1 is not bound; SocketIOClient will time out / fail to
        // connect, which the plugin swallows in its catch and returns []. The
        // 5-second ConnectionTimeout in the plugin keeps this snappy.
        var protocol = new BowireSocketIoProtocol();

        var services = await protocol.DiscoverAsync(
            "http://127.0.0.2:1", showInternalServices: false,
            TestContext.Current.CancellationToken);

        Assert.Empty(services);
    }

    [Fact]
    public async Task InvokeAsync_Unreachable_Server_Throws()
    {
        // InvokeAsync has no graceful "return InvokeResult with error" path
        // — the connect failure propagates so the caller surfaces it. Asserting
        // any exception (rather than a specific subclass) keeps the test
        // resilient across SocketIOClient versions.
        var protocol = new BowireSocketIoProtocol();

        await Assert.ThrowsAnyAsync<Exception>(() => protocol.InvokeAsync(
            "http://127.0.0.2:1",
            service: "Socket.IO", method: "socketio/emit",
            jsonMessages: ["{\"event\":\"ping\",\"data\":\"x\"}"],
            showInternalServices: false,
            metadata: null,
            ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InvokeStreamAsync_Unreachable_Server_Throws_When_Iterated()
    {
        // InvokeStreamAsync is an `async IAsyncEnumerable<string>` — the
        // connect step happens on first iteration, so consumption is what
        // surfaces the failure. Bounding to one iteration keeps the test
        // snappy regardless of underlying retry behaviour.
        var protocol = new BowireSocketIoProtocol();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in protocol.InvokeStreamAsync(
                "http://127.0.0.2:1",
                service: "Socket.IO", method: "listen",
                jsonMessages: ["{}"],
                showInternalServices: false,
                metadata: null,
                ct: cts.Token))
            {
                // Should never yield — connect fails first.
                break;
            }
        });
    }

    [Fact]
    public async Task OpenChannelAsync_Returns_Null_Because_SocketIo_Uses_The_Stream_API()
    {
        var protocol = new BowireSocketIoProtocol();

        var channel = await protocol.OpenChannelAsync(
            "http://example.com", service: "Socket.IO", method: "socketio/emit",
            showInternalServices: false, metadata: null,
            ct: TestContext.Current.CancellationToken);

        Assert.Null(channel);
    }

    // ---- SocketIoMethods: the service's methods ----

    [Fact]
    public void Methods_Without_Known_Events_Are_Emit_And_Listen()
    {
        var methods = SocketIoMethods.Build([]);

        Assert.Equal(["emit", "listen"], methods.Select(m => m.Name));
        var emit = methods[0];
        Assert.Equal("Unary", emit.MethodType);
        Assert.Equal(["event", "data", "ack"], emit.InputType.Fields.Select(f => f.Name));
        Assert.True(emit.InputType.Fields[0].Required);
        Assert.Equal("bool", emit.InputType.Fields[2].Type);
        Assert.Equal(["event", "status", "ack"], emit.OutputType.Fields.Select(f => f.Name));
        var listen = methods[1];
        Assert.Equal("ServerStreaming", listen.MethodType);
        Assert.Equal("event", Assert.Single(listen.InputType.Fields).Name);
        Assert.Equal(["event", "data", "timestamp"], listen.OutputType.Fields.Select(f => f.Name));
    }

    [Fact]
    public void Methods_Per_Event_Follow_Its_Direction()
    {
        var methods = SocketIoMethods.Build(
        [
            ("radio", SocketIoDirection.Listen),
            ("radio", SocketIoDirection.Emit),
            ("join-dock", SocketIoDirection.Emit),
            ("radio", SocketIoDirection.Listen),
        ]);

        Assert.Equal(["emit", "listen", "emit:join-dock", "emit:radio", "radio"], methods.Select(m => m.Name));
        var joinDock = methods[2];
        Assert.Equal("socketio/join-dock/emit", joinDock.FullName);
        Assert.Equal("Unary", joinDock.MethodType);
        Assert.Equal(["data", "ack"], joinDock.InputType.Fields.Select(f => f.Name));
        var radio = methods[4];
        Assert.Equal("socketio/radio/listen", radio.FullName);
        Assert.Equal("ServerStreaming", radio.MethodType);
        Assert.Empty(radio.InputType.Fields);
    }

    [Theory]
    [InlineData("emit:join-dock", "join-dock")]
    [InlineData("socketio/join-dock/emit", "join-dock")]
    [InlineData("emit", null)]
    [InlineData("socketio/emit", null)]
    [InlineData("emit:", null)]
    [InlineData("radio", null)]
    public void EmitEventOf_Reads_The_Event_Of_A_Per_Event_Method(string method, string? expected)
    {
        Assert.Equal(expected, SocketIoMethods.EmitEventOf(method));
    }

    [Fact]
    public void Configured_Events_Are_Read_From_Both_Settings()
    {
        var events = SocketIoConfiguredEvents.Read("join-dock, radio,\nradio", "port-call-changed\r\n, disconnect").ToList();

        Assert.Equal(
            [("join-dock", SocketIoDirection.Emit), ("radio", SocketIoDirection.Emit), ("port-call-changed", SocketIoDirection.Listen)],
            events);
        Assert.Empty(SocketIoConfiguredEvents.Read(null, "  "));
    }

    [Fact]
    public void Catalog_Learns_Per_Url_And_Ignores_Reserved_Events()
    {
        var catalog = new SocketIoEventCatalog();
        catalog.Learn("http://localhost:3000/harbor/", "port-call-changed", SocketIoDirection.Listen);
        catalog.Learn("http://localhost:3000/harbor", "port-call-changed", SocketIoDirection.Listen);
        catalog.Learn("http://localhost:3000/harbor", "join-dock", SocketIoDirection.Emit);
        catalog.Learn("http://localhost:3000/harbor", "disconnect", SocketIoDirection.Listen);
        catalog.Learn("http://localhost:3000", "tick", SocketIoDirection.Listen);

        Assert.Equal(
            [("join-dock", SocketIoDirection.Emit), ("port-call-changed", SocketIoDirection.Listen)],
            catalog.Known("http://localhost:3000/harbor"));
        Assert.Equal([("tick", SocketIoDirection.Listen)], catalog.Known("http://localhost:3000"));
        Assert.Empty(catalog.Known("http://localhost:4000"));
    }

    [Fact]
    public void ExtractAck_Unwraps_One_Argument_And_Keeps_More_As_An_Array()
    {
        Assert.Null(BowireSocketIoProtocol.ExtractAck("[]"));
        Assert.Equal("{\"ok\":true}", BowireSocketIoProtocol.ExtractAck("[{\"ok\":true}]")!.Value.GetRawText());
        Assert.Equal("[1,\"two\"]", BowireSocketIoProtocol.ExtractAck("[1,\"two\"]")!.Value.GetRawText());
        Assert.Null(BowireSocketIoProtocol.ExtractAck(null));
    }

    [Fact]
    public void Settings_Declare_The_Two_Event_Lists()
    {
        var settings = new BowireSocketIoProtocol().Settings;

        Assert.Equal(["emitEvents", "listenEvents"], settings.Select(s => s.Key));
        Assert.All(settings, s => Assert.NotNull(s.LabelKey));
    }

    // ---- ResolveUrl: namespace metadata header ----

    [Fact]
    public void ResolveUrl_Returns_Trimmed_Url_When_No_Metadata()
    {
        Assert.Equal("http://localhost:3000",
            InvokeResolveUrl("http://localhost:3000/", null));
        Assert.Equal("http://localhost:3000",
            InvokeResolveUrl("http://localhost:3000", null));
    }

    [Fact]
    public void ResolveUrl_Appends_Namespace_From_Metadata()
    {
        var meta = new Dictionary<string, string>
        {
            [BowireSocketIoProtocol.NamespaceMetadataKey] = "/harbor"
        };
        Assert.Equal("http://localhost:3000/harbor",
            InvokeResolveUrl("http://localhost:3000", meta));
    }

    [Fact]
    public void ResolveUrl_Adds_Leading_Slash_To_Namespace()
    {
        // The user wrote `harbor` (no leading slash) — the helper still
        // produces a valid /-prefixed namespace path.
        var meta = new Dictionary<string, string>
        {
            [BowireSocketIoProtocol.NamespaceMetadataKey] = "harbor"
        };
        Assert.Equal("http://localhost:3000/harbor",
            InvokeResolveUrl("http://localhost:3000", meta));
    }

    [Fact]
    public void ResolveUrl_Url_Path_Beats_Metadata_When_Both_Present()
    {
        // Explicit URL path should win over the metadata fallback so the
        // user can override per-method without unsetting the header.
        var meta = new Dictionary<string, string>
        {
            [BowireSocketIoProtocol.NamespaceMetadataKey] = "/harbor"
        };
        Assert.Equal("http://localhost:3000/admin",
            InvokeResolveUrl("http://localhost:3000/admin", meta));
    }

    [Fact]
    public void ResolveUrl_Ignores_Empty_Namespace_Header()
    {
        var meta = new Dictionary<string, string>
        {
            [BowireSocketIoProtocol.NamespaceMetadataKey] = ""
        };
        Assert.Equal("http://localhost:3000",
            InvokeResolveUrl("http://localhost:3000", meta));
    }

    private static string InvokeResolveUrl(string serverUrl, Dictionary<string, string>? metadata)
    {
        var method = typeof(BowireSocketIoProtocol).GetMethod(
            "ResolveUrl",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var result = method!.Invoke(null, [serverUrl, metadata]);
        Assert.NotNull(result);
        return (string)result!;
    }
}
