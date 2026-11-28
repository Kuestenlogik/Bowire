// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Protocol.Pulsar;
using Xunit;

namespace Kuestenlogik.Bowire.IntegrationTests;

/// <summary>
/// Additional Testcontainers-backed round-trip coverage for the
/// Pulsar plugin's <c>InvokeAsync</c> publish path and the
/// <c>InvokeStreamAsync</c> consume loop. The existing
/// <c>Pulsar/PulsarRoundTripE2ETests</c> suite covers the
/// "single-message produce then subscribe one" smoke path; this
/// file targets the still-uncovered branches:
/// the post-<c>Send</c> metadata envelope (JSON shape with topic,
/// message_id and byte count), the backlog-replay path on
/// <c>Earliest</c> with multiple messages, and discovery against
/// a live broker (<c>BuildPubSubModeAsync</c>-class HTTP admin
/// surface returning a real topic list rather than the in-process
/// fake).
/// </summary>
/// <remarks>
/// <para>
/// One broker serves the whole class, from the shared
/// <c>Pulsar/PulsarContainerFixture</c>: a container per test started three
/// JVM brokers side by side, and a fixed start deadline failed the class
/// whenever the machine was busy. The start now waits for the broker's
/// readiness check alone, which fails on its own if the container dies.
/// </para>
/// <para>
/// All tests carry <c>[Trait("Category","Docker")]</c> so the default
/// CI lane (<c>--filter "Category!=Docker"</c>) skips them; only the
/// Docker-equipped dev box / nightly lane runs the broker round-trip.
/// </para>
/// </remarks>
[Trait("Category", "Docker")]
public sealed class PulsarBrokerRoundTripTests(Pulsar.PulsarContainerFixture pulsar) : IClassFixture<Pulsar.PulsarContainerFixture>
{
    private readonly string _brokerUrl = pulsar.BrokerUrl;
    // The admin REST surface (`/admin/v2/...`) runs on Pulsar's HTTP
    // port 8080 inside the container; Testcontainers maps it onto a
    // RANDOM host port (separate from the random port that proxies
    // 6650). `PulsarConnectionHelper.Resolve` for a `pulsar://...`
    // serverUrl assumes admin is at the default 8080 on the same
    // host — true for real deployments, FALSE for Testcontainers'
    // dynamic-port-mapping setup. Tests that exercise the admin path
    // must pass this URL explicitly as the serverUrl into DiscoverAsync.
    private readonly string _adminUrl = pulsar.AdminUrl;

    [Fact]
    public async Task InvokeAsync_Returns_PostSend_Envelope_With_Topic_MessageId_And_Byte_Count()
    {
        using var plugin = new BowirePulsarProtocol();
        var topic = "persistent://public/default/bowire-envelope-"
            + Guid.NewGuid().ToString("N")[..8];
        const string payload = "hello-envelope";

        var result = await plugin.InvokeAsync(
            serverUrl: _brokerUrl,
            service: "ignored",
            method: "pulsar/topic/" + topic + "/produce",
            jsonMessages: [payload],
            showInternalServices: false,
            metadata: null,
            ct: TestContext.Current.CancellationToken);

        Assert.Equal("OK", result.Status);
        Assert.NotNull(result.Response);

        // The post-Send branch in InvokeAsync serializes
        // { topic, message_id, bytes } back to the caller. Parse +
        // assert against each field rather than substring-matching
        // so a field rename / shape regression actually fails.
        using var doc = JsonDocument.Parse(result.Response!);
        Assert.Equal(topic, doc.RootElement.GetProperty("topic").GetString());

        var msgId = doc.RootElement.GetProperty("message_id").GetString();
        Assert.False(string.IsNullOrEmpty(msgId), "message_id must be non-empty");

        // 14 ASCII chars in "hello-envelope" → 14 bytes UTF-8.
        Assert.Equal(payload.Length, doc.RootElement.GetProperty("bytes").GetInt32());

        // Metadata mirror: topic + message_id must round-trip into the
        // dictionary so downstream loggers can use them without
        // re-parsing the response.
        Assert.Equal(topic, result.Metadata["topic"]);
        Assert.Equal(msgId, result.Metadata["message_id"]);
    }

    [Fact]
    public async Task InvokeStreamAsync_Replays_Backlog_From_Earliest_In_Production_Order()
    {
        using var plugin = new BowirePulsarProtocol();
        var topic = "persistent://public/default/bowire-backlog-"
            + Guid.NewGuid().ToString("N")[..8];

        // Produce three messages before any subscriber exists. From
        // Latest these'd be lost; from Earliest the cursor replays
        // them — which is the only path that exercises the
        // consume-loop's "drain pre-existing backlog" branch.
        var payloads = new[] { "first", "second", "third" };
        foreach (var p in payloads)
        {
            var ack = await plugin.InvokeAsync(
                serverUrl: _brokerUrl,
                service: "ignored",
                method: "pulsar/topic/" + topic + "/produce",
                jsonMessages: [p],
                showInternalServices: false,
                metadata: null,
                ct: TestContext.Current.CancellationToken);
            Assert.Equal("OK", ack.Status);
        }

        // Now subscribe with from_latest=false (Earliest position) and
        // collect exactly N messages. The consume loop also has to
        // acknowledge each one for the cursor to advance, so the
        // counter / break combo also exercises the post-yield Ack
        // branch.
        using var streamCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            streamCts.Token, TestContext.Current.CancellationToken);

        var received = new List<string>();
        await foreach (var envelope in plugin.InvokeStreamAsync(
            serverUrl: _brokerUrl,
            service: "ignored",
            method: "pulsar/topic/" + topic + "/subscribe",
            jsonMessages: [],
            showInternalServices: false,
            metadata: new Dictionary<string, string>
            {
                ["subscription_name"] = "backlog-" + Guid.NewGuid().ToString("N")[..6],
                ["from_latest"] = "false",
            },
            ct: linkedCts.Token))
        {
            received.Add(envelope);
            if (received.Count >= payloads.Length) break;
        }

        Assert.Equal(payloads.Length, received.Count);

        // Each envelope is JSON { topic, message_id, payload,
        // publish_time }. Pull the payloads back out and check they
        // arrived in the order they were produced — Pulsar's
        // exclusive subscription guarantees per-topic ordering.
        var payloadsBack = received
            .Select(e => JsonDocument.Parse(e).RootElement.GetProperty("payload").GetString())
            .ToList();
        Assert.Equal(payloads, payloadsBack);

        // Every envelope must carry the same topic and a non-empty
        // message_id.
        Assert.All(received, env =>
        {
            using var d = JsonDocument.Parse(env);
            Assert.Equal(topic, d.RootElement.GetProperty("topic").GetString());
            Assert.False(string.IsNullOrEmpty(
                d.RootElement.GetProperty("message_id").GetString()));
        });
    }

    [Fact]
    public async Task DiscoverAsync_Hits_Live_Admin_Surface_And_Surfaces_Produced_Topic()
    {
        using var plugin = new BowirePulsarProtocol();
        // Use a deterministic leaf name so we can find it in the
        // service list without grep-by-prefix.
        var leaf = "bowire-discover-" + Guid.NewGuid().ToString("N")[..8];
        var topic = "persistent://public/default/" + leaf;

        // Produce one message so the broker registers the topic in
        // its persistent-topic catalogue — pulsar-standalone
        // auto-creates on produce, which is what the workbench
        // discovery would walk into.
        var ack = await plugin.InvokeAsync(
            serverUrl: _brokerUrl,
            service: "ignored",
            method: "pulsar/topic/" + topic + "/produce",
            jsonMessages: ["x"],
            showInternalServices: false,
            metadata: null,
            ct: TestContext.Current.CancellationToken);
        Assert.Equal("OK", ack.Status);

        // DiscoverAsync hits the HTTP admin surface
        // (/admin/v2/persistent/public/default) — the same code path
        // the in-process fake covers, but here against a real broker
        // so PulsarConnectionHelper.Resolve, the HttpClient timeout
        // path, and the JSON parser all run end-to-end.
        //
        // We pass `_adminUrl` (not `_brokerUrl`) because Testcontainers'
        // dynamic port mapping breaks the "binary 6650 + admin 8080 on
        // the same host" convention that the broker-URL → admin-URL
        // resolver assumes. Real Pulsar deployments don't have this
        // problem — but tests do.
        var services = await plugin.DiscoverAsync(
            serverUrl: _adminUrl,
            showInternalServices: false,
            ct: TestContext.Current.CancellationToken);

        Assert.NotEmpty(services);
        var produced = Assert.Single(services, s => s.Name == leaf);
        Assert.Equal("pulsar", produced.Source);
        Assert.Equal(2, produced.Methods.Count);
        Assert.Contains(produced.Methods, m => m.FullName.EndsWith("/produce", StringComparison.Ordinal));
        Assert.Contains(produced.Methods, m => m.FullName.EndsWith("/subscribe", StringComparison.Ordinal));
    }
}
