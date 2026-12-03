// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.App;
using Kuestenlogik.Bowire.Testing;
using MQTTnet;
using MQTTnet.Server;

namespace Kuestenlogik.Bowire.Protocol.Mqtt.Tests;

/// <summary>
/// #1050 — a flow step that expects frames on an MQTT topic, against an
/// in-process broker: the subscription is in place before the step publishes,
/// so the frame the step causes is seen, and a frame that never comes fails
/// the flow saying what arrived.
/// </summary>
public sealed class FlowStreamExpectationTests : IAsyncLifetime
{
    private readonly string _tempDir = SafePath.Combine(Path.GetTempPath(), "bowire-flow-mqtt-" + Guid.NewGuid().ToString("N"));
    private MqttServer? _broker;
    private int _port;

    private string BrokerUrl => $"mqtt://localhost:{_port}";

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        var factory = new MqttServerFactory();
        _port = await LoopbackHost.OnAFreePortAsync(async port =>
        {
            _broker = factory.CreateMqttServer(new MqttServerOptionsBuilder()
                .WithDefaultEndpoint()
                .WithDefaultEndpointPort(port)
                .Build());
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
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { /* best-effort */ }
    }

    [Fact]
    public async Task Subscribe_Returns_Once_The_Broker_Acknowledged_So_The_Next_Publish_Arrives()
    {
        var ct = TestContext.Current.CancellationToken;
        var protocol = new BowireMqttProtocol();
        await using var subscription = await protocol.SubscribeAsync(BrokerUrl, "", "plant/+/state", [], null, ct);

        using var publisher = new MqttClientFactory().CreateMqttClient();
        await publisher.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("localhost", _port).Build(), ct);
        await publisher.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic("plant/7/state").WithPayload(Encoding.UTF8.GetBytes("""{"on":true}""")).Build(), ct);

        await foreach (var frame in subscription.ReadFramesAsync(ct))
        {
            using var doc = JsonDocument.Parse(frame);
            Assert.Equal("plant/7/state", doc.RootElement.GetProperty("topic").GetString());
            using var payload = JsonDocument.Parse(doc.RootElement.GetProperty("payload").GetString()!);
            Assert.True(payload.RootElement.GetProperty("on").GetBoolean());
            break;
        }
    }

    [Fact]
    public async Task Subscribe_To_A_Broker_That_Is_Not_There_Throws()
    {
        var protocol = new BowireMqttProtocol();
        var port = LoopbackHost.ClosedPort();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            protocol.SubscribeAsync($"mqtt://localhost:{port}", "", "t", [], null, TestContext.Current.CancellationToken));
    }

    private async Task<(int Code, string Output)> RunFlowAsync(string streamTopic, string expectedTemp, int timeoutMs)
    {
        var flow = $$"""
        {
          "id":"flow_mqtt_stream",
          "name":"MQTT stream expectation",
          "nodes":[
            {
              "id":"publish",
              "type":"request",
              "protocol":"mqtt",
              "serverUrl":"{{BrokerUrl}}",
              "service":"sensors",
              "method":"sensors/hall/temp",
              "body":"{ \"temp\": 21.5 }",
              "stream":{
                "method":"{{streamTopic}}",
                "match":[ { "kind":"body-path","operator":"equals","target":"payload.temp","expected":"{{expectedTemp}}" } ],
                "count":1,
                "timeoutMs":{{timeoutMs}}
              }
            }
          ]
        }
        """;
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "flow.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var rc = await FlowTestRunner.RunAsync(new FlowTestCliOptions { FlowPath = flowPath }, stdout, stderr, ct);
        return (rc, stdout + stderr.ToString());
    }

    [Fact]
    public async Task A_Step_Sees_The_Frame_It_Causes_On_The_Topic()
    {
        var (code, output) = await RunFlowAsync("sensors/+/temp", "21.5", 30000);

        Assert.True(code == 0, output);
        Assert.Contains("1/1 expectations passed", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Frame_That_Does_Not_Match_Fails_The_Flow_And_Says_What_Arrived()
    {
        var (code, output) = await RunFlowAsync("sensors/#", "30", 300);

        Assert.Equal(1, code);
        Assert.Contains("0/1 expectations passed", output, StringComparison.Ordinal);
        Assert.Contains("0 of 1 matching frame(s) within 0.3 s; 1 frame(s) arrived", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Received_Message_Maps_Back_To_A_Publish_On_Its_Own_Topic()
    {
        var send = new BowireMqttProtocol().SendFor("sensors", "sensors/+",
            """{"topic":"sensors/hall","qos":2,"retain":true,"payload":"{\"temp\":21.5}","bytes":13}""");

        Assert.NotNull(send);
        Assert.Equal("sensors/hall", send.Method);
        Assert.Equal("""{"temp":21.5}""", send.Body);
        Assert.Equal("2", send.Metadata!["qos"]);
        Assert.Equal("true", send.Metadata["retain"]);
        Assert.Null(new BowireMqttProtocol().SendFor("s", "m", """{"no":"topic"}"""));
    }

    // #1051 — a recorded MQTT stream played back by bowire test arrives on the
    // broker, message by message, on the topics it was recorded from.
    [Fact]
    public async Task A_Replay_Step_Publishes_A_Recorded_Stream_Again()
    {
        var ct = TestContext.Current.CancellationToken;
        var received = System.Threading.Channels.Channel.CreateUnbounded<string>();
        using var listener = new MqttClientFactory().CreateMqttClient();
        listener.ApplicationMessageReceivedAsync += e =>
        {
            received.Writer.TryWrite(e.ApplicationMessage.Topic + " " + Encoding.UTF8.GetString(e.ApplicationMessage.Payload));
            return Task.CompletedTask;
        };
        await listener.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("localhost", _port).Build(), ct);
        await listener.SubscribeAsync("replay/#", cancellationToken: ct);

        var flow = $$$"""
        {
          "id":"flow_mqtt_replay",
          "name":"MQTT replay",
          "nodes":[
            {
              "id":"play",
              "type":"replay",
              "replay":{
                "pace":"fast",
                "serverUrl":"{{{BrokerUrl}}}",
                "recording":{
                  "id":"rec","name":"burst",
                  "steps":[{
                    "id":"s1","capturedAt":0,"protocol":"mqtt","service":"replay","method":"replay/+","methodType":"ServerStreaming",
                    "receivedMessages":[
                      { "index":0, "timestampMs":0,  "data":{ "topic":"replay/a","qos":1,"retain":false,"payload":"{\"n\":${first}}" } },
                      { "index":1, "timestampMs":50, "data":{ "topic":"replay/b","qos":1,"retain":false,"payload":"{\"n\":2}" } }
                    ]
                  }]
                }
              }
            }
          ]
        }
        """;
        var flowPath = SafePath.Combine(_tempDir, "replay.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var rc = await FlowTestRunner.RunAsync(new FlowTestCliOptions { FlowPath = flowPath, EnvOverrides = ["first=1"] }, stdout, stderr, ct);
        Assert.True(rc == 0, stdout + stderr.ToString());
        Assert.Contains("2/2 sent", stdout.ToString(), StringComparison.Ordinal);

        Assert.Equal("replay/a {\"n\":1}", await received.Reader.ReadAsync(ct));
        Assert.Equal("replay/b {\"n\":2}", await received.Reader.ReadAsync(ct));
    }
}
