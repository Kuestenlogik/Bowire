// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;
using Microsoft.Extensions.DependencyInjection;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;

namespace Kuestenlogik.Bowire.IntegrationTests.Control;

/// <summary>
/// #1188: bowire.control.v1 Watch — every feed of a panel over one stream, as
/// the workbench reads it through the REST form. A browser holds six HTTP/1.1
/// connections per host; a stream per instrument would use them up.
/// </summary>
public sealed class WatchTests : IAsyncLifetime
{
    private readonly StreamingPlugin _plugin = new();
    private InvokeServiceTests.Host _host = null!;

    public async ValueTask InitializeAsync()
    {
        _ = typeof(BowireControlServiceContribution).Assembly;
        _host = await InvokeServiceTests.StartAsync(_plugin);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    /// <summary>
    /// Streams "Positions" as many messages as its request asks for, then ends;
    /// "Broken" fails at once; "Endless" sends one message, then waits until it is cancelled;
    /// "Silent" sends nothing and waits until it is cancelled.
    /// </summary>
    private sealed class StreamingPlugin : IBowireProtocol, IBowireReachability
    {
        /// <summary>#1215: the reachability changes the plugin reports, written by the test.</summary>
        public Channel<BowireReachability> Reachability { get; } = Channel.CreateUnbounded<BowireReachability>();

        public Task<BowireReachability> GetReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
            => throw new NotSupportedException();

        public IAsyncEnumerable<BowireReachability> WatchReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
            => Reachability.Reader.ReadAllAsync(ct);

        public ConcurrentQueue<string> Opened { get; } = new();
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "fake";
        public string Name => "fake";
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Opened.Enqueue(method + " " + jsonMessages.FirstOrDefault());
            if (method == "Broken") throw new InvalidOperationException("the target refused");
            if (method == "Silent")
            {
                await Task.Delay(Timeout.Infinite, ct);
                yield break;
            }
            if (method == "Endless")
            {
                yield return """{"Altitude":[1]}""";
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                finally
                {
                    Cancelled.TrySetResult();
                }
            }
            var count = JsonDocument.Parse(jsonMessages.FirstOrDefault() ?? "{}").RootElement.TryGetProperty("Count", out var c) ? c.GetInt32() : 1;
            for (var i = 0; i < count; i++)
            {
                await Task.Yield();
                yield return $$"""{"Altitude":[{{i}}]}""";
            }
        }

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }

    private static object Feed(string id, string method, string request = """{"Count":2}""") => new
    {
        id, element = id, service = "Frame", method, request, valuePath = "Altitude[0]",
    };

    private static HttpRequestMessage Watch(params object[] feeds) => Watch(feeds, []);

    private static HttpRequestMessage Watch(object[] feeds, string[] services) => new(HttpMethod.Post, new Uri("/bowire/api/v1/control:watch", UriKind.Relative))
    {
        Content = new StringContent(JsonSerializer.Serialize(new { serverUrl = "fake://twin", feeds, services }), Encoding.UTF8, "application/json"),
    };

    /// <summary>The events of a watch that ends by itself, one JSON object a line.</summary>
    private Task<List<JsonElement>> ReadAll(params object[] feeds) => ReadAll(feeds, []);

    private async Task<List<JsonElement>> ReadAll(object[] feeds, string[] services)
    {
        using var request = Watch(feeds, services);
        using var response = await _host.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, body);
        return [.. body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone())];
    }

    private static string[] FeedIds(JsonElement e, string kind)
        => [.. e.GetProperty(kind).GetProperty("feedIds").EnumerateArray().Select(x => x.GetString()!)];

    private static BowireReachability Twin(BowireReachabilityState state, string reason = "") => new(state, reason,
        [new BowireServiceReachability("HidJoystick", state, reason)]);

    [Fact]
    public async Task Watch_WithServices_SendsTheReachability_AndEachChange()
    {
        _plugin.Reachability.Writer.TryWrite(Twin(BowireReachabilityState.Unreachable, "no participant"));
        _plugin.Reachability.Writer.TryWrite(Twin(BowireReachabilityState.Reachable));
        _plugin.Reachability.Writer.Complete();

        var events = await ReadAll([Feed("alt", "Positions")], ["HidJoystick"]);

        var reach = events.Where(e => e.TryGetProperty("reachability", out _)).Select(e => e.GetProperty("reachability")).ToList();
        Assert.Equal(["unreachable", "reachable"], reach.Select(r => r.GetProperty("target").GetString()));
        Assert.Equal("no participant", reach[0].GetProperty("reason").GetString());
        Assert.Equal("HidJoystick", reach[0].GetProperty("services")[0].GetProperty("service").GetString());
        Assert.Equal(2, events.Count(e => e.TryGetProperty("message", out _)));
    }

    [Fact]
    public async Task Watch_ServicesWithoutFeeds_StillRuns_ForTheReachability()
    {
        _plugin.Reachability.Writer.TryWrite(Twin(BowireReachabilityState.Reachable));
        _plugin.Reachability.Writer.Complete();

        var events = await ReadAll([], ["HidJoystick"]);

        var only = Assert.Single(events);
        Assert.Equal("reachable", only.GetProperty("reachability").GetProperty("target").GetString());
        Assert.Empty(_plugin.Opened);
    }

    [Fact]
    public async Task Watch_TheReachabilityStreamEnds_TheFeedsGoOn()
    {
        _plugin.Reachability.Writer.Complete();

        var events = await ReadAll([Feed("alt", "Positions", """{"Count":3}""")], ["HidJoystick"]);

        Assert.Equal(3, events.Count(e => e.TryGetProperty("message", out _)));
        Assert.Single(events, e => e.TryGetProperty("ended", out _));
        Assert.DoesNotContain(events, e => e.TryGetProperty("reachability", out _));
    }

    [Fact]
    public async Task Watch_FeedsOnTheSameCall_ShareOneStream_AndEachMessageNamesThemAll()
    {
        var events = await ReadAll(Feed("alt", "Positions"), Feed("lamp", "Positions"), Feed("other", "Positions", """{"Count":1}"""));

        Assert.Equal(2, _plugin.Opened.Count);
        var shared = events.Where(e => e.TryGetProperty("message", out _) && FeedIds(e, "message").Length == 2).ToList();
        Assert.Equal(2, shared.Count);
        Assert.Equal(["alt", "lamp"], FeedIds(shared[0], "message"));
        Assert.Equal("""{"Altitude":[0]}""", shared[0].GetProperty("message").GetProperty("data").GetString());
        Assert.Single(events, e => e.TryGetProperty("message", out _) && FeedIds(e, "message") is ["other"]);
    }

    [Fact]
    public async Task Watch_EachMessageSaysWhenTheHostReceivedIt()
    {
        var before = DateTimeOffset.UtcNow;
        var events = await ReadAll(Feed("alt", "Positions"));

        var stamps = events.Where(e => e.TryGetProperty("message", out _))
            .Select(e => DateTimeOffset.Parse(e.GetProperty("message").GetProperty("receivedAt").GetString()!, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
        Assert.NotEmpty(stamps);
        Assert.All(stamps, t => Assert.InRange(t, before.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1)));
    }

    [Fact]
    public async Task Watch_AStreamThatEnds_SaysSoForItsFeeds()
    {
        var events = await ReadAll(Feed("alt", "Positions"));

        var ended = Assert.Single(events, e => e.TryGetProperty("ended", out _));
        Assert.Equal(["alt"], FeedIds(ended, "ended"));
        Assert.False(ended.GetProperty("ended").TryGetProperty("message", out var m) && m.GetString() is { Length: > 0 });
    }

    [Fact]
    public async Task Watch_AStreamThatFails_EndsOnlyItsOwnFeeds_WithTheReason()
    {
        var events = await ReadAll(Feed("broken", "Broken"), Feed("alt", "Positions"));

        var failed = Assert.Single(events, e => e.TryGetProperty("ended", out _) && FeedIds(e, "ended") is ["broken"]);
        Assert.Contains("the target refused", failed.GetProperty("ended").GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, events.Count(e => e.TryGetProperty("message", out _) && FeedIds(e, "message") is ["alt"]));
    }

    [Fact]
    public async Task Watch_TheClientLeaves_CancelsThePluginStreams()
    {
        using var request = Watch(Feed("alt", "Endless"));
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var response = await _host.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, leave.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(leave.Token));
        Assert.Contains("\"message\"", await reader.ReadLineAsync(leave.Token), StringComparison.Ordinal);

        await leave.CancelAsync();
        response.Dispose();

        await _plugin.Cancelled.Task.WaitAsync(TestContext.Current.CancellationToken);
    }

    private BowireInvocationPipeline Pipeline(IServiceProvider? services = null)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(_plugin);
        return new BowireInvocationPipeline(registry, new BowireOptions(), BowireTargetPolicy.Unrestricted,
            services ?? new ServiceCollection().BuildServiceProvider());
    }

    /// <summary>#1191: a frame prober that fails — a failure in the core, after the plugin delivered the frame.</summary>
    private sealed class FailingProber : Kuestenlogik.Bowire.Semantics.Detectors.IFrameProber
    {
        public void ObserveFrame(in Kuestenlogik.Bowire.Semantics.Detectors.DetectionContext ctx)
            => throw new InvalidOperationException("the frame prober broke");
    }

    private static WatchRequest Request(string method)
    {
        var request = new WatchRequest { ServerUrl = "fake://twin" };
        request.Feeds.Add(new ControlFeed { Id = "alt", Element = "alt", Service = "Frame", Method = method, Request = "{}" });
        return request;
    }

    // #1211: who is in control of the watched target, now and at each change.
    [Fact]
    public async Task Watch_WithOperators_ReportsTheSessionsInControl_AndEachChange()
    {
        var sessions = new OperateSessions();
        var events = Channel.CreateUnbounded<WatchEvent>();
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var run = WatchRpc.RunAsync(new WatchRequest { ServerUrl = "fake://twin", Operators = true },
            e => events.Writer.WriteAsync(e).AsTask(), Pipeline(), null, new WatchOperators(sessions, "bob"), leave.Token);
        async Task<List<(string, bool)>> Next()
        {
            var e = await events.Reader.ReadAsync(TestContext.Current.CancellationToken);
            return [.. e.Operators.Operators.Select(o => (o.SessionId, o.SameUser))];
        }
        OperateSession Session(string subject) => new(
            [new BowireControlBinding("zoom", "zoom", "Camera", "ConfigZoomLevel", """{"Level":0}""", "Level", 0, 7, 0, DeadMan: false, TargetKeyPath: null)],
            "fake://twin", (_, _, _) => throw new NotSupportedException(), new ControlOptions(), TimeProvider.System, _ => { }, sessions,
            new OperateOwner(subject, subject, null, false));
        await using var bobs = Session("bob");
        await using var alices = Session("alice");

        Assert.Empty(await Next());
        await bobs.TakeAsync(() => Task.FromResult(BowireReachability.Unknown([])));
        Assert.Equal([(bobs.Id, true)], await Next());
        await bobs.NeutraliseAsync("dead_man");
        Assert.Empty(await Next());
        await alices.TakeAsync(() => Task.FromResult(BowireReachability.Unknown([])));
        Assert.Equal([(alices.Id, false)], await Next());

        await leave.CancelAsync();
        await run.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Watch_TheClientLeavesBeforeAnyMessage_EndsQuietly()
    {
        using var leave = new CancellationTokenSource();
        var run = WatchRpc.RunAsync(Request("Silent"), _ => Task.CompletedTask, Pipeline(), null, null, leave.Token);
        while (_plugin.Opened.IsEmpty) await Task.Yield();

        await leave.CancelAsync();

        await run.WaitAsync(TestContext.Current.CancellationToken);
    }

    // #1191: an exception from the core, not the plugin, still ends the stream's feeds.
    [Fact]
    public async Task Watch_AnExceptionFromTheCore_StillEndsItsFeeds_WithTheReason()
    {
        var events = new List<WatchEvent>();
        var services = new ServiceCollection()
            .AddSingleton<Kuestenlogik.Bowire.Semantics.Detectors.IFrameProber, FailingProber>()
            .BuildServiceProvider();

        await WatchRpc.RunAsync(Request("Positions"), e => { lock (events) events.Add(e); return Task.CompletedTask; },
            Pipeline(services), null, null, TestContext.Current.CancellationToken).WaitAsync(TestContext.Current.CancellationToken);

        WatchEvent ended;
        lock (events) ended = Assert.Single(events, e => e.KindCase == WatchEvent.KindOneofCase.Ended);
        Assert.Equal(["alt"], ended.Ended.FeedIds);
        Assert.Contains("the frame prober broke", ended.Ended.Message, StringComparison.Ordinal);
    }

    // #1191: a write that fails while the client is still there stops the plugin streams at once.
    [Fact]
    public async Task Watch_AFailedWrite_StopsThePluginStreams()
    {
        static Task Write(WatchEvent e) => throw new IOException("the response stream broke");

        await Assert.ThrowsAsync<IOException>(() => WatchRpc.RunAsync(Request("Endless"), Write, Pipeline(), null, null,
            TestContext.Current.CancellationToken));

        await _plugin.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Watch_AWriteAfterTheClientLeft_EndsQuietly()
    {
        using var leave = new CancellationTokenSource();
        async Task Write(WatchEvent e)
        {
            await leave.CancelAsync();
            throw new InvalidOperationException("Can't write the message because the request is complete.");
        }

        await WatchRpc.RunAsync(Request("Endless"), Write, Pipeline(), null, null, leave.Token)
            .WaitAsync(TestContext.Current.CancellationToken);
    }
}
