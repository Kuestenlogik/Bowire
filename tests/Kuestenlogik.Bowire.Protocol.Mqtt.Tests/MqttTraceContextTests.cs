// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Testing;
using MQTTnet;
using MQTTnet.Server;

namespace Kuestenlogik.Bowire.Protocol.Mqtt.Tests;

/// <summary>
/// #1052 — the W3C trace context over MQTT 5 user properties: a publish
/// carries the call's, and a received message's lands in its frame as the
/// top-level <c>traceparent</c>.
/// </summary>
public sealed class MqttTraceContextTests : IAsyncLifetime
{
    private const string TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
    private MqttServer? _broker;
    private int _port;

    private string BrokerUrl => $"mqtt://localhost:{_port}";

    public async ValueTask InitializeAsync()
    {
        var factory = new MqttServerFactory();
        _port = await LoopbackHost.OnAFreePortAsync(async port =>
        {
            _broker = factory.CreateMqttServer(new MqttServerOptionsBuilder()
                .WithDefaultEndpoint().WithDefaultEndpointPort(port).Build());
            await _broker.StartAsync();
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_broker is not null)
        {
            await _broker.StopAsync();
            _broker.Dispose();
        }
    }

    [Fact]
    public async Task A_Publish_Carries_The_Calls_Trace_Context_And_A_Received_Frame_Names_It()
    {
        var ct = TestContext.Current.CancellationToken;
        var protocol = new BowireMqttProtocol();
        await using var subscription = await protocol.SubscribeAsync(BrokerUrl, "", "orders/#", [], null, ct);

        var published = await protocol.InvokeAsync(BrokerUrl, "", "orders/created", ["""{"order":42}"""], false,
            new Dictionary<string, string> { ["traceparent"] = TraceParent, ["tracestate"] = "vendor=1", ["x-other"] = "no" }, ct);
        Assert.Equal("OK", published.Status);

        await using var frames = subscription.ReadFramesAsync(ct).GetAsyncEnumerator(ct);
        Assert.True(await frames.MoveNextAsync());
        using var frame = JsonDocument.Parse(frames.Current);
        Assert.Equal(TraceParent, frame.RootElement.GetProperty("traceparent").GetString());
        var properties = frame.RootElement.GetProperty("userProperties");
        Assert.Equal("vendor=1", properties.GetProperty("tracestate").GetString());
        Assert.False(properties.TryGetProperty("x-other", out _)); // only the trace context goes out
    }

    [Fact]
    public async Task A_Message_Without_User_Properties_Keeps_Its_Frame_As_Before()
    {
        var ct = TestContext.Current.CancellationToken;
        var protocol = new BowireMqttProtocol();
        await using var subscription = await protocol.SubscribeAsync(BrokerUrl, "", "plain/#", [], null, ct);

        using var publisher = new MqttClientFactory().CreateMqttClient();
        await publisher.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("localhost", _port).Build(), ct);
        await publisher.PublishAsync(new MqttApplicationMessageBuilder().WithTopic("plain/a").WithPayload(Encoding.UTF8.GetBytes("1")).Build(), ct);

        await using var frames = subscription.ReadFramesAsync(ct).GetAsyncEnumerator(ct);
        Assert.True(await frames.MoveNextAsync());
        using var frame = JsonDocument.Parse(frames.Current);
        Assert.Equal(["topic", "qos", "retain", "payload", "bytes"], frame.RootElement.EnumerateObject().Select(p => p.Name));
    }
}
