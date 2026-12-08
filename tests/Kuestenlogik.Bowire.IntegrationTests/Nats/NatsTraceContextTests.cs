// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Protocol.Nats;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Net;

namespace Kuestenlogik.Bowire.IntegrationTests.Nats;

/// <summary>
/// #1125 — the W3C trace context over NATS message headers, against a real
/// <c>nats-server</c>: a publish and a request carry the call's, and a
/// consumed message's lands in its frame as the top-level
/// <c>traceparent</c>.
/// </summary>
public sealed class NatsTraceContextTests : IClassFixture<NatsServerFixture>
{
    private const string TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";

    private static readonly Dictionary<string, string> s_metadata = new()
    {
        ["traceparent"] = TraceParent,
        ["tracestate"] = "vendor=1",
        ["x-other"] = "no",
    };

    private readonly NatsServerFixture _broker;

    public NatsTraceContextTests(NatsServerFixture broker) => _broker = broker;

    /// <summary>Upper bound for a message to reach the subscriber; it arrives in milliseconds.</summary>
    private static readonly TimeSpan s_arrival = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_Publish_Carries_The_Calls_Trace_Context()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var listener = new NatsConnection(new NatsOpts { Url = _broker.ServerUrl });
        await using var sub = await listener.SubscribeCoreAsync<byte[]>("trace.publish", cancellationToken: ct);
        // The server has the subscription once it answers a ping after it.
        await listener.PingAsync(ct);

        var result = await new BowireNatsProtocol().InvokeAsync(
            _broker.ServerUrl, "(root)", "nats/trace.publish/publish", ["""{"order":42}"""], false, s_metadata, ct);
        Assert.True(result.Status == "OK", result.Status);

        // A message that never arrives fails the test instead of hanging the run (#1156).
        var msg = await sub.Msgs.ReadAsync(ct).AsTask().WaitAsync(s_arrival, ct);
        Assert.NotNull(msg.Headers);
        Assert.Equal(TraceParent, msg.Headers["traceparent"].ToString());
        Assert.Equal("vendor=1", msg.Headers["tracestate"].ToString());
        Assert.False(msg.Headers.ContainsKey("x-other")); // only the trace context goes out
    }

    [Fact]
    public async Task A_Request_Carries_The_Calls_Trace_Context()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var replier = new NatsConnection(new NatsOpts { Url = _broker.ServerUrl });
        await using var sub = await replier.SubscribeCoreAsync<byte[]>("trace.request", cancellationToken: ct);
        await replier.PingAsync(ct);
        var replied = Task.Run(async () =>
        {
            var msg = await sub.Msgs.ReadAsync(ct).AsTask().WaitAsync(s_arrival, ct);
            var seen = msg.Headers?["traceparent"].ToString() ?? "none";
            await replier.PublishAsync(msg.ReplyTo!, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(seen)), cancellationToken: ct);
        }, ct);

        var result = await new BowireNatsProtocol().InvokeAsync(
            _broker.ServerUrl, "(root)", "nats/trace.request/request", ["{}"], false, s_metadata, ct);
        await replied;

        Assert.True(result.Status == "OK", result.Status);
        Assert.Contains(TraceParent, result.Response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_JetStream_Message_Names_Its_Trace_Context_In_Its_Frame()
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateStreamAsync("TRACED", "traced.orders", ct);
        var plugin = new BowireNatsProtocol();

        var ack = await plugin.InvokeAsync(
            _broker.ServerUrl, "JetStream:TRACED", "nats/jetstream/TRACED/publish/traced.orders", ["""{"order":42}"""],
            false, s_metadata, ct);
        Assert.True(ack.Status == "OK", ack.Status);

        using var frame = JsonDocument.Parse(await FirstFrameAsync(plugin, "TRACED", ct));
        Assert.Equal(TraceParent, frame.RootElement.GetProperty("traceparent").GetString());
        var headers = frame.RootElement.GetProperty("headers");
        Assert.Equal("vendor=1", headers.GetProperty("tracestate").GetString());
        Assert.False(headers.TryGetProperty("x-other", out _));
    }

    [Fact]
    public async Task A_JetStream_Message_Without_Headers_Keeps_Its_Frame_As_Before()
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateStreamAsync("PLAIN", "plain.orders", ct);
        var plugin = new BowireNatsProtocol();
        var ack = await plugin.InvokeAsync(
            _broker.ServerUrl, "JetStream:PLAIN", "nats/jetstream/PLAIN/publish/plain.orders", ["1"], false, null, ct);
        Assert.True(ack.Status == "OK", ack.Status);

        using var frame = JsonDocument.Parse(await FirstFrameAsync(plugin, "PLAIN", ct));
        Assert.Equal(["subject", "payload", "seq", "reply_to"], frame.RootElement.EnumerateObject().Select(p => p.Name));
    }

    private async Task<string> FirstFrameAsync(BowireNatsProtocol plugin, string stream, CancellationToken ct)
    {
        // The stream keeps the message: the ordered consumer reads it from the start.
        await foreach (var frame in plugin.InvokeStreamAsync(
            _broker.ServerUrl, $"JetStream:{stream}", $"nats/jetstream/{stream}/consume", ["{}"], false, null, ct))
        {
            return frame;
        }
        throw new InvalidOperationException("consume yielded no message");
    }

    private async Task CreateStreamAsync(string name, string subject, CancellationToken ct)
    {
        await using var conn = new NatsConnection(new NatsOpts { Url = _broker.ServerUrl });
        await conn.CreateJetStreamContext().CreateStreamAsync(new StreamConfig(name, [subject]), cancellationToken: ct);
    }
}
