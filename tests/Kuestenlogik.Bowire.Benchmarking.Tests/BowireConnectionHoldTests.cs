// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Benchmarking.Tests;

/// <summary>#624 — holding connections open and reporting what became of them.</summary>
public sealed class BowireConnectionHoldTests
{
    private static BowireHoldRequest Hold(int connections = 1, int durationMs = 400) => new()
    {
        ServerUrl = "x",
        Service = "Svc",
        Method = "M",
        Connections = connections,
        Duration = TimeSpan.FromMilliseconds(durationMs),
    };

    [Fact]
    public async Task Each_Connection_Is_Reported_By_How_It_Ended()
    {
        // Connection 1 talks until we close it, 2 is ended by the peer, 3 fails.
        var protocol = new HoldProtocol(call => call switch { 1 => Behaviour.Talk, 2 => Behaviour.PeerCloses, _ => Behaviour.Fails });
        var stats = await BowireConnectionHoldRunner.RunAsync(protocol, Hold(connections: 3) with { Channel = false },
            TestContext.Current.CancellationToken);

        Assert.Equal(3, stats.Connections.Count);
        Assert.Equal(1, stats.Ends[BowireConnectionEnd.ClosedByUs]);
        Assert.Equal(1, stats.Ends[BowireConnectionEnd.ClosedByPeer]);
        Assert.Equal(1, stats.Ends[BowireConnectionEnd.Error]);
        Assert.Equal(1.0 / 3, stats.Survival, 6);
        Assert.Equal((2, 1, 0), (stats.Dropped, stats.UpAtEnd, stats.Reconnects));

        var failed = Assert.Single(stats.Connections, c => c.End == BowireConnectionEnd.Error);
        // #1168 — named as every surface over the invocation pipeline names it.
        Assert.Equal("UPSTREAM_ERROR: connection reset", failed.Error);
        var talked = Assert.Single(stats.Connections, c => c.End == BowireConnectionEnd.ClosedByUs);
        Assert.True(talked.Chunks > 2);
        Assert.Equal(talked.Chunks - 1, talked.GapsMs.Count);
        Assert.NotNull(talked.FirstChunkMs);
        Assert.True(stats.Gaps.Count > 0);
    }

    [Fact]
    public async Task A_Reconnect_Keeps_The_Slot_Open_And_Is_Counted_Without_Hiding_The_Drop()
    {
        var protocol = new HoldProtocol(call => call == 1 ? Behaviour.PeerCloses : Behaviour.Talk);
        var stats = await BowireConnectionHoldRunner.RunAsync(protocol, Hold() with { Channel = false, Reconnect = true },
            TestContext.Current.CancellationToken);

        Assert.Equal(2, stats.Connections.Count);
        Assert.Equal((1, 1, 1), (stats.Reconnects, stats.UpAtEnd, stats.Dropped));
        Assert.Equal(0, stats.Survival);
        Assert.Equal([0, 1], stats.Connections.Select(c => c.Attempt));
    }

    [Fact]
    public async Task Reconnects_Stop_At_The_Limit_When_Every_Connection_Fails()
    {
        var protocol = new HoldProtocol(_ => Behaviour.Fails);
        var stats = await BowireConnectionHoldRunner.RunAsync(protocol,
            Hold(durationMs: 60_000) with { Channel = false, Reconnect = true, MaxReconnects = 3 },
            TestContext.Current.CancellationToken);

        Assert.Equal(4, stats.Connections.Count);
        Assert.Equal(3, stats.Reconnects);
        Assert.All(stats.Connections, c => Assert.Equal(BowireConnectionEnd.Error, c.End));
    }

    [Fact]
    public async Task A_Silent_Connection_Is_Quiet_When_Held_And_A_Timeout_When_A_First_Chunk_Is_Required()
    {
        var quiet = await BowireConnectionHoldRunner.RunAsync(new HoldProtocol(_ => Behaviour.Silent),
            Hold(durationMs: 300) with { Channel = false, QuietAfter = TimeSpan.FromMilliseconds(100) },
            TestContext.Current.CancellationToken);
        var held = Assert.Single(quiet.Connections);
        Assert.Equal(BowireConnectionEnd.ClosedByUs, held.End);
        Assert.True(held.Quiet);
        Assert.Equal((1, 0, 1.0), (quiet.Quiet, quiet.Dropped, quiet.Survival));
        Assert.Null(held.FirstChunkMs);

        var timedOut = await BowireConnectionHoldRunner.RunAsync(new HoldProtocol(_ => Behaviour.Silent),
            Hold(durationMs: 60_000) with { Channel = false, FirstChunkTimeout = TimeSpan.FromMilliseconds(50) },
            TestContext.Current.CancellationToken);
        var gaveUp = Assert.Single(timedOut.Connections);
        Assert.Equal(BowireConnectionEnd.Timeout, gaveUp.End);
        Assert.False(gaveUp.Quiet);
        Assert.Equal((0, 1), (timedOut.Quiet, timedOut.Dropped));
    }

    [Fact]
    public async Task A_Talking_Connection_Is_Not_Quiet()
    {
        var stats = await BowireConnectionHoldRunner.RunAsync(new HoldProtocol(_ => Behaviour.Talk),
            Hold(durationMs: 300) with { Channel = false, QuietAfter = TimeSpan.FromMilliseconds(200) },
            TestContext.Current.CancellationToken);
        Assert.False(Assert.Single(stats.Connections).Quiet);
    }

    [Fact]
    public async Task A_Method_Discovery_Lists_As_Client_Streaming_Is_Held_As_A_Channel_And_Spoken_To_First()
    {
        var protocol = new HoldProtocol(_ => Behaviour.Talk) { ClientStreaming = true };
        var stats = await BowireConnectionHoldRunner.RunAsync(protocol, Hold(durationMs: 200) with { Body = "\"hello\"" },
            TestContext.Current.CancellationToken);

        Assert.True(stats.Channel);
        Assert.Equal(["\"hello\""], protocol.Sent);
        Assert.Equal(0, protocol.StreamCalls);
        Assert.Equal(1, protocol.ChannelsClosed);
        Assert.Equal(BowireConnectionEnd.ClosedByUs, Assert.Single(stats.Connections).End);
    }

    [Fact]
    public async Task Without_Discovery_A_Plugin_That_Opens_No_Channel_Is_Held_As_A_Stream()
    {
        var protocol = new HoldProtocol(_ => Behaviour.Talk) { Discovers = false, OffersChannels = false };
        var stats = await BowireConnectionHoldRunner.RunAsync(protocol, Hold(durationMs: 200), TestContext.Current.CancellationToken);
        Assert.False(stats.Channel);
        Assert.Equal(1, protocol.StreamCalls);

        var websocket = new HoldProtocol(_ => Behaviour.Talk) { Discovers = false, OffersChannels = true };
        var held = await BowireConnectionHoldRunner.RunAsync(websocket, Hold(durationMs: 200), TestContext.Current.CancellationToken);
        Assert.True(held.Channel);
        Assert.Equal(0, websocket.StreamCalls);
    }

    [Theory]
    [InlineData("survival > 0.95", BowireBenchmarkMetric.Survival)]
    [InlineData("lifetime-p50 > 300", BowireBenchmarkMetric.LifetimeP50)]
    [InlineData("lifetime > 300", BowireBenchmarkMetric.LifetimeP50)]
    [InlineData("lifetime-min >= 60", BowireBenchmarkMetric.LifetimeMin)]
    [InlineData("reconnects < 3", BowireBenchmarkMetric.Reconnects)]
    [InlineData("dropped < 1", BowireBenchmarkMetric.Dropped)]
    [InlineData("quiet < 1", BowireBenchmarkMetric.Quiet)]
    [InlineData("gap-p95 < 2000", BowireBenchmarkMetric.GapP95)]
    [InlineData("gap_max < 5000", BowireBenchmarkMetric.GapMax)]
    public void Hold_Thresholds_Use_The_Existing_Grammar(string spec, BowireBenchmarkMetric metric)
    {
        Assert.True(BowireBenchmarkThreshold.TryParse(spec, out var threshold, out var error), error);
        Assert.Equal(metric, threshold!.Metric);
        Assert.True(threshold.AppliesToHold);
        Assert.True(BowireBenchmarkThreshold.IsHold(metric));
    }

    [Fact]
    public void A_Hold_Threshold_Reads_The_Hold_And_A_Run_Metric_Does_Not_Apply()
    {
        var stats = BowireHoldStats.From(2,
        [
            new BowireHeldConnection(1, 0, 0, 90_000, 12, 10, [1000, 1200], BowireConnectionEnd.ClosedByUs, null, 400, false),
            new BowireHeldConnection(2, 0, 0, 30_000, 15, 3, [900], BowireConnectionEnd.ClosedByPeer, null, 0, false),
        ]);
        Assert.True(BowireBenchmarkThreshold.TryParse("survival > 0.95", out var survival, out _));
        var result = survival!.Evaluate(stats);
        Assert.False(result.Ok);
        Assert.Equal(0.5, result.Actual);

        Assert.True(BowireBenchmarkThreshold.TryParse("lifetime-p50 > 20", out var lifetime, out _));
        Assert.Equal(30, lifetime!.Evaluate(stats).Actual);
        Assert.True(BowireBenchmarkThreshold.TryParse("ttfc-p95 < 100", out var ttfc, out _));
        Assert.True(ttfc!.AppliesToHold);
        Assert.Equal(15, ttfc.Evaluate(stats).Actual);

        // A latency percentile is a run's number, not a hold's.
        Assert.True(BowireBenchmarkThreshold.TryParse("p95 < 100", out var p95, out _));
        Assert.False(p95!.AppliesToHold);
        Assert.False(p95.Evaluate(stats).Ok);
        // And a hold's number is not a run's.
        Assert.False(survival.Evaluate(BowireBenchmarkStats.From([5.0], 0, 1)).Ok);
    }

    [Fact]
    public void The_K6_Export_Lists_Every_Connection_And_Attaches_Thresholds_To_Their_Metric()
    {
        var stats = BowireHoldStats.From(1,
        [
            new BowireHeldConnection(1, 0, 0, 2_000, 12, 4, [1000, 1200, 800], BowireConnectionEnd.ClosedByPeer, null, 0, false),
            new BowireHeldConnection(1, 1, 2_000, 8_000, 10, 1, [], BowireConnectionEnd.ClosedByUs, null, 7_900, true),
        ]);
        Assert.True(BowireBenchmarkThreshold.TryParse("survival > 0.95", out var survival, out _));
        Assert.True(BowireBenchmarkThreshold.TryParse("lifetime-min > 5", out var lifetime, out _));
        using var doc = JsonDocument.Parse(BowireK6Summary.RenderHold(stats, [survival!.Evaluate(stats), lifetime!.Evaluate(stats)]));

        var metrics = doc.RootElement.GetProperty("metrics");
        Assert.Equal(0, metrics.GetProperty("bowire_connection_survival").GetProperty("values").GetProperty("rate").GetDouble());
        Assert.False(metrics.GetProperty("bowire_connection_survival").GetProperty("thresholds").GetProperty("survival>0.95").GetProperty("ok").GetBoolean());
        Assert.Equal(2, metrics.GetProperty("bowire_connection_lifetime").GetProperty("values").GetProperty("min").GetDouble());
        Assert.False(metrics.GetProperty("bowire_connection_lifetime").GetProperty("thresholds").GetProperty("lifetime-min>5").GetProperty("ok").GetBoolean());
        Assert.Equal(1, metrics.GetProperty("bowire_connection_reconnects").GetProperty("values").GetProperty("count").GetInt32());
        Assert.Equal(1, metrics.GetProperty("bowire_connection_quiet").GetProperty("values").GetProperty("count").GetInt32());

        var connections = doc.RootElement.GetProperty("bowire").GetProperty("connections");
        Assert.Equal(2, connections.GetArrayLength());
        Assert.Equal("closed-by-peer", connections[0].GetProperty("end").GetString());
        Assert.Equal(1200, connections[0].GetProperty("gapMaxMs").GetDouble());
        Assert.True(connections[1].GetProperty("quiet").GetBoolean());
        Assert.Equal(JsonValueKind.Null, connections[1].GetProperty("gapP95Ms").ValueKind);
    }

    [Fact]
    public async Task A_Plugin_That_Ends_Quietly_On_Cancel_Is_Still_Timed_Out_Or_Closed_By_Us()
    {
        // Like the SSE plugin: cancelled, it hands over one late chunk and
        // ends without throwing. That is neither the peer closing nor a chunk.
        var timedOut = await BowireConnectionHoldRunner.RunAsync(new HoldProtocol(_ => Behaviour.EndsQuietlyOnCancel),
            Hold(durationMs: 60_000) with { Channel = false, FirstChunkTimeout = TimeSpan.FromMilliseconds(50) },
            TestContext.Current.CancellationToken);
        var gaveUp = Assert.Single(timedOut.Connections);
        Assert.Equal((BowireConnectionEnd.Timeout, 0), (gaveUp.End, gaveUp.Chunks));

        var held = await BowireConnectionHoldRunner.RunAsync(new HoldProtocol(_ => Behaviour.EndsQuietlyOnCancel),
            Hold(durationMs: 100) with { Channel = false },
            TestContext.Current.CancellationToken);
        var closed = Assert.Single(held.Connections);
        Assert.Equal((BowireConnectionEnd.ClosedByUs, 0), (closed.End, closed.Chunks));
    }

    [Fact]
    public async Task A_Target_The_Policy_Refuses_Is_Refused_With_TargetNotAllowed_Before_Any_Connection_1168()
    {
        var protocol = new HoldProtocol(_ => Behaviour.Talk);
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);
        var options = new BowireOptions { LockServerUrl = true, ServerUrl = "http://allowed" };
        var pipeline = new BowireInvocationPipeline(registry, options, BowireTargetPolicy.For(options),
            new ServiceCollection().BuildServiceProvider());

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(() => BowireConnectionHoldRunner.RunAsync(
            pipeline, protocol, Hold() with { ServerUrl = "http://169.254.169.254" }, TestContext.Current.CancellationToken));

        Assert.Equal("TARGET_NOT_ALLOWED", ex.Reason);
        Assert.Equal(0, protocol.StreamCalls);
    }

    private enum Behaviour { Talk, PeerCloses, Fails, Silent, EndsQuietlyOnCancel }

    /// <summary>
    /// A stream or channel per call: talking every 20 ms until cancelled,
    /// ending after two chunks, failing after one, or saying nothing.
    /// </summary>
    private sealed class HoldProtocol(Func<int, Behaviour> behaviourFor) : IBowireProtocol
    {
        private int _calls;
        private int _streamCalls;
        private int _closed;

        public bool ClientStreaming { get; init; }
        public bool Discovers { get; init; } = true;
        public bool OffersChannels { get; init; } = true;
        public List<string> Sent { get; } = [];
        public int StreamCalls => _streamCalls;
        public int ChannelsClosed => _closed;

        public string Id => "hold";
        public string Name => "hold";
        public string IconSvg => "";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default) =>
            Task.FromResult(Discovers
                ? new List<BowireServiceInfo> { new("Svc", "pkg", [new BowireMethodInfo("M", "Svc/M", ClientStreaming, true, Message("In"), Message("Out"), ClientStreaming ? "Duplex" : "ServerStreaming")]) }
                : []);

        private static BowireMessageInfo Message(string name) => new(name, name, []);

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _streamCalls);
            return Play(behaviourFor(Interlocked.Increment(ref _calls)), ct);
        }

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            if (!OffersChannels) return Task.FromResult<IBowireChannel?>(null);
            return Task.FromResult<IBowireChannel?>(new HoldChannel(this, behaviourFor(Interlocked.Increment(ref _calls))));
        }

        internal static async IAsyncEnumerable<string> Play(Behaviour behaviour, [EnumeratorCancellation] CancellationToken ct)
        {
            switch (behaviour)
            {
                case Behaviour.Talk:
                    for (var i = 0; ; i++)
                    {
                        yield return $"{{\"tick\":{i}}}";
                        await Task.Delay(20, ct).ConfigureAwait(false);
                    }
                case Behaviour.PeerCloses:
                    yield return "{\"tick\":0}";
                    yield return "{\"tick\":1}";
                    yield break;
                case Behaviour.Fails:
                    yield return "{\"tick\":0}";
                    throw new IOException("connection reset");
                case Behaviour.EndsQuietlyOnCancel:
                    var cancelled = new TaskCompletionSource();
                    await using (ct.Register(() => cancelled.TrySetResult()))
                    {
                        await cancelled.Task.ConfigureAwait(false);
                    }
                    yield return "{\"late\":true}";
                    yield break;
                default:
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                    yield break;
            }
        }

        private sealed class HoldChannel(HoldProtocol owner, Behaviour behaviour) : IBowireChannel
        {
            public string Id => "c";
            public bool IsClientStreaming => true;
            public bool IsServerStreaming => true;
            public bool IsClosed { get; private set; }
            public int SentCount => owner.Sent.Count;
            public long ElapsedMs => 0;

            public Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default)
            {
                lock (owner.Sent) owner.Sent.Add(jsonMessage);
                return Task.FromResult(true);
            }

            public Task CloseAsync(CancellationToken ct = default)
            {
                IsClosed = true;
                return Task.CompletedTask;
            }

            public IAsyncEnumerable<string> ReadResponsesAsync(CancellationToken ct = default) => Play(behaviour, ct);

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref owner._closed);
                return ValueTask.CompletedTask;
            }
        }
    }
}
