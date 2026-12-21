// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text.Json;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Flows.Tests;

/// <summary>
/// #1051 — a recording played back: which sends it makes of recorded calls and
/// recorded streams, at what pace, and how a refused send stops it.
/// </summary>
public sealed class FlowReplayTests
{
    internal static BowireRecording Recording() => new()
    {
        Id = "rec1",
        Name = "sensor burst",
        Steps =
        {
            new BowireRecordingStep { Id = "call", CapturedAt = 1_000, Protocol = "send", Service = "svc", Method = "Start", Body = """{"run":"${run}"}""" },
            new BowireRecordingStep
            {
                Id = "stream", CapturedAt = 1_100, Protocol = "send", Service = "svc", Method = "sensors/+", MethodType = "ServerStreaming",
                ReceivedMessages =
                [
                    new BowireRecordingFrame { Index = 0, TimestampMs = 0, Data = Json("""{"to":"sensors/a","v":1}""") },
                    new BowireRecordingFrame { Index = 1, TimestampMs = 200, Data = Json("""{"to":"sensors/b","v":2}""") },
                    new BowireRecordingFrame { Index = 2, TimestampMs = 300, Data = Json("""{"unmapped":true}""") },
                ],
            },
            new BowireRecordingStep { Id = "chat", CapturedAt = 1_500, Protocol = "send", Service = "svc", Method = "Chat", MethodType = "Duplex" },
        },
    };

    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static (BowireProtocolRegistry Registry, SendProtocol Protocol) Registry()
    {
        var protocol = new SendProtocol();
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);
        return (registry, protocol);
    }

    [Fact]
    public void Calls_Become_Sends_And_Streams_One_Send_Per_Frame_In_Recorded_Order()
    {
        var (registry, _) = Registry();
        var sends = FlowReplay.SendsOf(Recording(), registry, new FlowReplaySpec(), out var skipped);

        Assert.Equal(["Start", "sensors/a", "sensors/b"], sends.Select(s => s.Method));
        Assert.Equal([0L, 100L, 300L], sends.Select(s => s.OffsetMs));
        Assert.Equal("""{"v":2}""", sends[2].Body);
        Assert.Equal(2, skipped); // the unmapped frame and the duplex channel
    }

    [Fact]
    public void Steps_And_A_Frame_Range_Narrow_What_Plays()
    {
        var (registry, _) = Registry();
        var sends = FlowReplay.SendsOf(Recording(), registry, new FlowReplaySpec { Steps = ["stream"], From = 1, To = 1 }, out _);

        var only = Assert.Single(sends);
        Assert.Equal("sensors/b", only.Method);
        Assert.Equal(200L, only.OffsetMs);
    }

    [Fact]
    public async Task Plays_Back_To_Back_With_Variables_Substituted()
    {
        var (registry, protocol) = Registry();
        var sends = FlowReplay.SendsOf(Recording(), registry, new FlowReplaySpec(), out var skipped);

        var outcome = await FlowReplay.PlayAsync(sends, registry, originalPace: false, "fake://override",
            s => s.Replace("${run}", "42", StringComparison.Ordinal), null, skipped, TestContext.Current.CancellationToken);

        Assert.True(outcome.Completed, outcome.Error);
        Assert.Equal(3, outcome.Sent);
        Assert.Equal(["Start {\"run\":\"42\"} fake://override", "sensors/a {\"v\":1} fake://override", "sensors/b {\"v\":2} fake://override"],
            protocol.Received);
    }

    [Fact]
    public async Task The_Original_Pace_Keeps_The_Recorded_Spacing()
    {
        var (registry, _) = Registry();
        var sends = FlowReplay.SendsOf(Recording(), registry, new FlowReplaySpec(), out var skipped);

        var clock = Stopwatch.StartNew();
        var outcome = await FlowReplay.PlayAsync(sends, registry, originalPace: true, null, null, null, skipped, TestContext.Current.CancellationToken);

        Assert.True(outcome.Completed, outcome.Error);
        Assert.True(clock.ElapsedMilliseconds >= 300, $"played in {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task A_Refused_Send_Stops_The_Playback_And_Says_Which_And_Why()
    {
        var (registry, protocol) = Registry();
        protocol.Refuse = "sensors/a";
        var sends = FlowReplay.SendsOf(Recording(), registry, new FlowReplaySpec(), out var skipped);

        var outcome = await FlowReplay.PlayAsync(sends, registry, false, null, null, null, skipped, TestContext.Current.CancellationToken);

        Assert.False(outcome.Completed);
        Assert.Equal(1, outcome.Sent);
        Assert.Equal("send 2 of 3 (send sensors/a) was refused: PermissionDenied: the Tell policy does not allow sensors/a; the playback stopped there", outcome.Error);
        Assert.Equal(2, protocol.Received.Count); // the refused one reached the plugin, the third did not
    }

    [Fact]
    public async Task A_Target_The_Host_May_Not_Dial_Stops_It_Before_Sending()
    {
        var (registry, protocol) = Registry();
        var sends = FlowReplay.SendsOf(Recording(), registry, new FlowReplaySpec(), out var skipped);

        var outcome = await FlowReplay.PlayAsync(sends, registry, false, "fake://elsewhere", null,
            url => url == "fake://elsewhere" ? "not allowed" : null, skipped, TestContext.Current.CancellationToken);

        Assert.Equal(0, outcome.Sent);
        Assert.Contains("send 1 of 3 (send Start): not allowed", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(protocol.Received);
    }

    private static BowireInvocationPipeline Locked(BowireProtocolRegistry registry, string allowed)
    {
        var options = new BowireOptions { LockServerUrl = true, ServerUrl = allowed };
        return new BowireInvocationPipeline(registry, options, BowireTargetPolicy.For(options), new ServiceCollection().BuildServiceProvider());
    }

    [Fact]
    public async Task A_Target_The_Pipeline_Refuses_Stops_It_With_TargetNotAllowed_Before_Sending_1168()
    {
        var (registry, protocol) = Registry();
        var sends = FlowReplay.SendsOf(Recording(), registry, new FlowReplaySpec(), out var skipped);

        var outcome = await FlowReplay.PlayAsync(sends, Locked(registry, "http://allowed"), false, "http://169.254.169.254",
            null, skipped, TestContext.Current.CancellationToken);

        Assert.Equal(0, outcome.Sent);
        Assert.StartsWith("send 1 of 3 (send Start): TARGET_NOT_ALLOWED: ", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(protocol.Received);
    }

    [Fact]
    public async Task An_Allowed_Target_Plays_Through_The_Pipeline_1168()
    {
        var (registry, protocol) = Registry();
        var sends = FlowReplay.SendsOf(Recording(), registry, new FlowReplaySpec(), out var skipped);

        var outcome = await FlowReplay.PlayAsync(sends, Locked(registry, "http://allowed"), false, "http://allowed",
            null, skipped, TestContext.Current.CancellationToken);

        Assert.True(outcome.Completed, outcome.Error);
        Assert.Equal(3, protocol.Received.Count);
    }

    [Fact]
    public async Task A_Send_That_Throws_Is_Named_As_The_Other_Surfaces_Name_It_1168()
    {
        var (registry, protocol) = Registry();
        protocol.Throw = "sensors/a";
        var sends = FlowReplay.SendsOf(Recording(), registry, new FlowReplaySpec(), out var skipped);

        var outcome = await FlowReplay.PlayAsync(sends, registry, false, null, null, null, skipped, TestContext.Current.CancellationToken);

        Assert.Equal(1, outcome.Sent);
        Assert.Equal("send 2 of 3 (send sensors/a) failed: UPSTREAM_ERROR: connection reset; the playback stopped there", outcome.Error);
    }

    [Fact]
    public void A_Store_Needs_A_Selection_When_It_Holds_Several()
    {
        const string store = """{"recordings":[{"id":"a","name":"first","steps":[]},{"id":"b","name":"second","steps":[]}]}""";

        Assert.Equal("b", FlowReplay.ParseRecording(store, "second", "store.json").Id);
        var ex = Assert.Throws<InvalidDataException>(() => FlowReplay.ParseRecording(store, null, "store.json"));
        Assert.Contains("'first' (a), 'second' (b)", ex.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => FlowReplay.ParseRecording(store, "third", "store.json"));
        Assert.Equal("x", FlowReplay.ParseRecording("""{"id":"x","steps":[]}""", null, "one.json").Id);
    }

    /// <summary>A protocol that records its sends and maps <c>{"to":…}</c> frames back to sends.</summary>
    internal sealed class SendProtocol : IBowireProtocol, IBowireFrameSend
    {
        public List<string> Received { get; } = [];
        public string? Refuse { get; set; }
        public string? Throw { get; set; }
        public string Name => "Send";
        public string Id => "send";
        public string IconSvg => "";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            Received.Add($"{method} {jsonMessages[0]} {serverUrl}".TrimEnd());
            if (method == Throw) throw new IOException("connection reset");
            return Task.FromResult(method == Refuse
                ? new InvokeResult($"the Tell policy does not allow {method}", 0, "PermissionDenied", [])
                : new InvokeResult("{}", 0, "OK", []));
        }

        public IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);

        public BowireFrameSend? SendFor(string service, string method, string frameJson)
        {
            using var doc = JsonDocument.Parse(frameJson);
            if (!doc.RootElement.TryGetProperty("to", out var to)) return null;
            return new BowireFrameSend(service, to.GetString()!, $$"""{"v":{{doc.RootElement.GetProperty("v").GetRawText()}}}""");
        }
    }
}
