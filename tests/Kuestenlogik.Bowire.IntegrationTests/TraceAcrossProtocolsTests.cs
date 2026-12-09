// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Server;

namespace Kuestenlogik.Bowire.IntegrationTests;

/// <summary>
/// #1052 — one request followed across protocols by its trace id. Bowire
/// calls an HTTP service; the service, as an instrumented one would, publishes
/// an MQTT message carrying the same trace context; Bowire's subscription
/// receives it. Both land in the trace log under one trace id, and the trace's
/// timeline draws them on two lanes.
/// </summary>
[Collection("BowireProtocolRegistry")]
public sealed class TraceAcrossProtocolsTests : IAsyncLifetime
{
    private static readonly string[] EmptyMessage = ["{}"];
    private MqttServer? _broker;
    private int _brokerPort;

    public async ValueTask InitializeAsync()
    {
        var factory = new MqttServerFactory();
        _brokerPort = await LoopbackHost.OnAFreePortAsync(async port =>
        {
            _broker = factory.CreateMqttServer(new MqttServerOptionsBuilder()
                .WithDefaultEndpoint().WithDefaultEndpointPort(port).Build());
            await _broker.StartAsync();
        });
    }

    public async ValueTask DisposeAsync()
    {
        BowireEndpointHelpers.ResetRegistry();
        if (_broker is not null)
        {
            await _broker.StopAsync();
            _broker.Dispose();
        }
    }

    [Fact]
    public async Task A_Call_And_The_Message_It_Causes_Share_One_Trace()
    {
        var ct = TestContext.Current.CancellationToken;
        LoadPlugins();

        // The service: takes an order over HTTP and announces it over MQTT,
        // passing the trace context on as a W3C instrumentation library would.
        var service = WebApplication.CreateBuilder();
        service.WebHost.UseUrls(LoopbackHost.AnyPort);
        service.Logging.ClearProviders();
        await using var orders = service.Build();
        orders.MapPost("/orders", async (HttpContext ctx) =>
        {
            var incoming = ctx.Request.Headers["traceparent"].ToString();
            var parts = incoming.Split('-');
            var outgoing = parts.Length == 4 ? $"00-{parts[1]}-00f067aa0ba902b7-01" : null;
            using var client = new MqttClientFactory().CreateMqttClient();
            await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", _brokerPort)
                .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500).Build(), ctx.RequestAborted);
            var message = new MqttApplicationMessageBuilder()
                .WithTopic("orders/created")
                .WithPayload("""{"order":42}""")
                .WithRetainFlag();
            if (outgoing is not null) message = message.WithUserProperty("traceparent", Encoding.UTF8.GetBytes(outgoing));
            await client.PublishAsync(message.Build(), ctx.RequestAborted);
            await client.DisconnectAsync(cancellationToken: ctx.RequestAborted);
            return Results.Json(new { order = 42 });
        });
        await orders.StartAsync(ct);
        var ordersUrl = LoopbackHost.BaseAddress(orders.Services);

        var bowire = WebApplication.CreateBuilder();
        bowire.WebHost.UseTestServer();
        bowire.Logging.ClearProviders();
        bowire.Services.AddBowire();
        await using var host = bowire.Build();
        host.MapBowire("/bowire");
        await host.StartAsync(ct);
        using var http = host.GetTestClient();

        // 1. The HTTP call: Bowire stamps a traceparent and names the trace.
        using var invoke = await http.PostAsJsonAsync(new Uri("/bowire/api/v1/invoke", UriKind.Relative), new
        {
            serverUrl = ordersUrl,
            service = "Orders",
            method = "Create",
            protocol = "rest",
            messages = EmptyMessage,
            transcodedMethod = new { httpMethod = "POST", httpPath = "/orders" },
        }, ct);
        using var invoked = JsonDocument.Parse(await invoke.Content.ReadAsStringAsync(ct));
        Assert.True(invoked.RootElement.GetProperty("status").GetString() == "OK", invoked.RootElement.GetRawText());
        var traceId = invoked.RootElement.GetProperty("traceId").GetString();
        Assert.Matches("^[0-9a-f]{32}$", traceId);

        // 2. The MQTT subscription: the retained message arrives with the
        //    trace context in a user property, and its frame names the trace.
        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var subscribe = new HttpRequestMessage(HttpMethod.Post, new Uri("/bowire/api/v1/invoke:stream", UriKind.Relative))
        {
            Content = JsonContent.Create(new
            {
                serverUrl = $"mqtt://127.0.0.1:{_brokerPort}",
                protocol = "mqtt",
                service = "orders",
                method = "orders/created",
            }),
        };
        using var stream = await http.SendAsync(subscribe, HttpCompletionOption.ResponseHeadersRead, streamCts.Token);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(streamCts.Token));
        string? frameTraceId = null;
        while (frameTraceId is null && await reader.ReadLineAsync(streamCts.Token) is { } line)
        {
            // One JSON object per line; a frame line names the trace it carries.
            if (line.Trim().Length == 0) continue;
            using var envelope = JsonDocument.Parse(line);
            if (envelope.RootElement.TryGetProperty("frame", out var frame)
                && frame.TryGetProperty("traceId", out var id) && id.GetString() is { Length: > 0 } frameTrace)
            {
                frameTraceId = frameTrace;
            }
        }
        await streamCts.CancelAsync();
        Assert.Equal(traceId, frameTraceId);

        // 3. The trace: both, paged in the order they happened...
        using var page = JsonDocument.Parse(await http.GetStringAsync(new Uri($"/bowire/api/traces/{traceId}?pageSize=1", UriKind.Relative), ct));
        var first = Assert.Single(page.RootElement.GetProperty("entries").EnumerateArray());
        Assert.Equal("rest", first.GetProperty("protocol").GetString());
        var token = page.RootElement.GetProperty("nextPageToken").GetString();
        using var next = JsonDocument.Parse(await http.GetStringAsync(new Uri($"/bowire/api/traces/{traceId}?pageSize=10&pageToken={token}", UriKind.Relative), ct));
        Assert.Contains(next.RootElement.GetProperty("entries").EnumerateArray(),
            e => e.GetProperty("protocol").GetString() == "mqtt" && e.GetProperty("kind").GetString() == "frame");

        // ...and on one timeline, a lane per protocol, every event in the trace.
        using var timeline = JsonDocument.Parse(await http.GetStringAsync(new Uri($"/bowire/api/traces/{traceId}/timeline", UriKind.Relative), ct));
        var model = timeline.RootElement.GetProperty("timeline");
        var lanes = model.GetProperty("lanes").EnumerateArray().Select(l => l.GetProperty("protocol").GetString()).ToList();
        Assert.Contains("rest", lanes);
        Assert.Contains("mqtt", lanes);
        Assert.All(model.GetProperty("events").EnumerateArray(),
            e => Assert.Equal("strong", e.GetProperty("match").GetString()));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LoadPlugins()
    {
        BowireEndpointHelpers.ResetRegistry();
        _ = typeof(Kuestenlogik.Bowire.Protocol.Mqtt.BowireMqttProtocol).Assembly;
        _ = typeof(Kuestenlogik.Bowire.Protocol.Rest.BowireRestProtocol).Assembly;
        _ = typeof(Kuestenlogik.Bowire.Recordings.BowireRecordingsEndpointContribution).Assembly;
    }
}
