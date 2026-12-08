// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.AsyncApi.Tests;

/// <summary>
/// #1148: an AsyncAPI document for a Socket.IO server lists the events in
/// both directions with their message shapes, and routes them to the
/// Socket.IO plugin: a send emits the event (waiting for the ack where the
/// binding asks for it), a receive listens for it.
/// </summary>
public sealed class SocketIoBindingResolverTests
{
    private static AsyncApiChannelContext Channel(string action, bool ack = false, string server = "socketio://localhost:3000/harbor") => new(
        ServerUrl: server,
        ChannelAddress: "join-dock",
        OperationAction: action,
        BindingFields: ack
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["ack"] = "true" }
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    [Fact]
    public async Task Send_Emits_The_Channel_Event_With_The_Message_As_Its_Argument()
    {
        var socketIo = new CapturingBowireProtocol("socketio");
        var registry = new BowireProtocolRegistry();
        registry.Register(socketIo);

        var result = await new SocketIoBindingResolver(registry).InvokeAsync(
            Channel("send", ack: true), ["""{"dock":3}"""], metadata: null, TestContext.Current.CancellationToken);

        Assert.Equal("OK", result.Status);
        Assert.Equal("http://localhost:3000/harbor", socketIo.LastServerUrl);
        Assert.Equal("emit:join-dock", socketIo.LastMethod);
        using var sent = JsonDocument.Parse(Assert.Single(socketIo.LastJsonMessages!));
        Assert.Equal(3, sent.RootElement.GetProperty("data").GetProperty("dock").GetInt32());
        Assert.True(sent.RootElement.GetProperty("ack").GetBoolean());
    }

    [Fact]
    public async Task Receive_Listens_For_The_Channel_Event()
    {
        var socketIo = new CapturingBowireProtocol("socketio");
        socketIo.StreamFrames.Add("""{"event":"join-dock","data":1}""");
        var registry = new BowireProtocolRegistry();
        registry.Register(socketIo);

        var frames = new List<string>();
        await foreach (var f in new SocketIoBindingResolver(registry).InvokeStreamAsync(
                           Channel("receive", server: "socketio-secure://ships.example/harbor"), [], null,
                           TestContext.Current.CancellationToken))
        {
            frames.Add(f);
        }

        Assert.Single(frames);
        Assert.Equal("join-dock", socketIo.LastMethod);
        Assert.Equal("https://ships.example/harbor", socketIo.LastServerUrl);
    }

    [Fact]
    public async Task Without_The_Plugin_Both_Directions_Say_What_To_Add()
    {
        var resolver = new SocketIoBindingResolver(new BowireProtocolRegistry());
        var ct = TestContext.Current.CancellationToken;

        var result = await resolver.InvokeAsync(Channel("send"), ["{}"], null, ct);
        Assert.Equal("Error", result.Status);
        Assert.Contains("Kuestenlogik.Bowire.Protocol.SocketIo", result.Metadata["error"], StringComparison.Ordinal);

        await foreach (var frame in resolver.InvokeStreamAsync(Channel("receive"), [], null, ct))
            Assert.Contains("Kuestenlogik.Bowire.Protocol.SocketIo", frame, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("socketio://localhost:3000/harbor", "http://localhost:3000/harbor")]
    [InlineData("socketio-secure://ships.example", "https://ships.example")]
    [InlineData("wss://ships.example/ns", "https://ships.example/ns")]
    [InlineData("ws://localhost:3000", "http://localhost:3000")]
    [InlineData("http://localhost:3000", "http://localhost:3000")]
    [InlineData("localhost:3000/harbor", "http://localhost:3000/harbor")]
    public void HttpUrl_Maps_The_Server_To_The_Socket_IO_Endpoint(string server, string expected)
    {
        Assert.Equal(expected, SocketIoBindingResolver.HttpUrl(server));
    }

    [Theory]
    [InlineData("""{"dock":3}""", false, """{"ack":false,"data":{"dock":3}}""")]
    [InlineData("hello", true, """{"ack":true,"data":"hello"}""")]
    [InlineData("", false, """{"ack":false}""")]
    public void EmitMessage_Carries_The_Message_And_The_Ack(string message, bool ack, string expected)
    {
        Assert.Equal(expected, SocketIoBindingResolver.EmitMessage(message, ack));
    }

    [Fact]
    public async Task A_Document_Lists_Both_Directions_And_Routes_Them_To_The_Plugin()
    {
        var ct = TestContext.Current.CancellationToken;
        var socketIo = new CapturingBowireProtocol("socketio");
        var registry = new BowireProtocolRegistry();
        registry.Register(socketIo);
        var services = new ServiceCollection();
        services.AddSingleton(registry);
        using var sp = services.BuildServiceProvider();
        var asyncApi = new BowireAsyncApiProtocol();
        asyncApi.Initialize(sp);

        var docPath = Path.Combine(Path.GetTempPath(), $"asyncapi-socketio-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(docPath, """
            asyncapi: 3.0.0
            info:
              title: Harbor
              version: 1.0.0
            servers:
              harbor:
                host: 'localhost:3000'
                pathname: /harbor
                protocol: socketio
            channels:
              joinDock:
                address: join-dock
                messages:
                  dock:
                    payload:
                      type: integer
                      description: Dock number
              portCallChanged:
                address: port-call-changed
                messages:
                  change:
                    payload:
                      type: object
                      properties:
                        shipId:
                          type: integer
                        status:
                          type: string
            operations:
              joinDock:
                action: send
                channel:
                  $ref: '#/channels/joinDock'
                bindings:
                  socketio:
                    ack: true
              portCallChanged:
                action: receive
                channel:
                  $ref: '#/channels/portCallChanged'
            """, ct);
        try
        {
            var discovered = await asyncApi.DiscoverAsync(docPath, showInternalServices: false, ct);
            var methods = discovered.SelectMany(s => s.Methods).ToList();
            // Both directions: join-dock, which the server only receives,
            // is listed as well as port-call-changed.
            Assert.Contains(methods, m => m.Name == "joinDock" && m.MethodType == "asyncapi-send");
            Assert.Contains(methods, m => m.Name == "portCallChanged" && m.MethodType == "asyncapi-receive");

            var result = await asyncApi.InvokeAsync(docPath, "joinDock", "joinDock", ["3"], false, null, ct);

            Assert.Equal("OK", result.Status);
            Assert.Equal("http://localhost:3000/harbor", socketIo.LastServerUrl);
            Assert.Equal("emit:join-dock", socketIo.LastMethod);
            Assert.Equal("""{"ack":true,"data":3}""", Assert.Single(socketIo.LastJsonMessages!));
        }
        finally
        {
            File.Delete(docPath);
        }
    }
}
