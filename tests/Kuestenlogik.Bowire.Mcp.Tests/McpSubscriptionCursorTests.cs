// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Kuestenlogik.Bowire.Mcp;
using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Recording;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Kuestenlogik.Bowire.Mcp.Tests;

/// <summary>
/// #1232 — an agent pages a stream up to its head and then follows it with
/// the same cursor: <c>bowire.subscribe</c> (<c>follow: true</c>),
/// <c>bowire.subscription.read</c>, <c>bowire.subscription.close</c>.
/// </summary>
public sealed class McpSubscriptionCursorTests : IAsyncDisposable
{
    private readonly BowireMockHandleRegistry _mocks = new();
    private readonly BowireMcpSubscriptions _subscriptions = new();

    public async ValueTask DisposeAsync()
    {
        await _subscriptions.DisposeAsync();
        await _mocks.DisposeAsync();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A streaming plugin whose frames the test writes, one by one.</summary>
    private sealed class Feed(string id = "grpc") : IBowireProtocol
    {
        public Channel<string> Frames { get; } = Channel.CreateUnbounded<string>();
        public List<Dictionary<string, string>?> Metadata { get; } = [];
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? FailAtEnd { get; init; }

        public string Id => id;
        public string Name => id;
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult(new InvokeResult("{}", 1, "OK", []));

        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Metadata.Add(metadata);
            using var _ = ct.Register(() => Stopped.TrySetResult());
            await foreach (var frame in Frames.Reader.ReadAllAsync(ct)) yield return frame;
            if (FailAtEnd is not null) throw FailAtEnd;
        }

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);

        public void Write(params string[] frames)
        {
            foreach (var f in frames) Assert.True(Frames.Writer.TryWrite(f));
        }
    }

    private BowireMcpTools Tools(Feed feed, Action<BowireMcpOptions>? configure = null, bool arbitraryUrls = true)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(feed);
        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            RequireConfirmationForMutations = false,
            AllowArbitraryUrls = arbitraryUrls,
        };
        configure?.Invoke(options);
        var services = new ServiceCollection()
            .AddSingleton(_subscriptions)
            .BuildServiceProvider();
        return new BowireMcpTools(registry, _mocks, new BowireMcpConfirmationStore(), new BowireRecordingSession(),
            Options.Create(options), NullLogger<BowireMcpTools>.Instance, flowCapturer: null, services: services);
    }

    private static async Task<string> Open(BowireMcpTools tools)
    {
        using var json = JsonDocument.Parse(await tools.Subscribe("http://localhost:5000", "S", "M", follow: true, ct: Ct));
        Assert.Equal(0, json.RootElement.GetProperty("cursor").GetInt64());
        return json.RootElement.GetProperty("subscriptionId").GetString()!;
    }

    private static async Task<JsonElement> Read(BowireMcpTools tools, string id, long cursor, int pageSize = 100, int waitMs = 0)
    {
        using var json = JsonDocument.Parse(await tools.SubscriptionRead(id, cursor, pageSize, waitMs, Ct));
        return json.RootElement.Clone();
    }

    private static long[] Seqs(JsonElement page)
        => [.. page.GetProperty("frames").EnumerateArray().Select(f => f.GetProperty("seq").GetInt64())];

    private static string[] Data(JsonElement page)
        => [.. page.GetProperty("frames").EnumerateArray().Select(f => f.GetProperty("data").GetString()!)];

    // The pump reads the stream in the background: wait until it holds frame n.
    private static async Task UntilHolds(BowireMcpTools tools, string id, long n)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var page = await Read(tools, id, n - 1, pageSize: 1, waitMs: 200);
            if (Seqs(page) is [var seq] && seq == n) return;
        }
        Assert.Fail($"The subscription never held frame {n}.");
    }

    [Fact]
    public async Task Follow_PagesUpToTheHead_ThenAWaitingReadGetsTheNextFrame_NoneTwiceNoneSkipped()
    {
        var feed = new Feed();
        var tools = Tools(feed);
        var id = await Open(tools);
        feed.Write("a", "b", "c", "d", "e");
        await UntilHolds(tools, id, 5);

        var seen = new List<string>();
        long cursor = 0;
        var pages = 0;
        while (true)
        {
            var page = await Read(tools, id, cursor, pageSize: 2);
            seen.AddRange(Data(page));
            cursor = page.GetProperty("cursor").GetInt64();
            pages++;
            Assert.Equal(0, page.GetProperty("missed").GetInt64());
            if (page.GetProperty("atHead").GetBoolean()) break;
        }
        Assert.Equal(["a", "b", "c", "d", "e"], seen);
        Assert.Equal(3, pages);
        Assert.Equal(5, cursor);

        // At the head, a read with a wait returns the next frame as it arrives.
        var waiting = Read(tools, id, cursor, waitMs: 15_000);
        await Task.Delay(100, Ct);
        Assert.False(waiting.IsCompleted);
        feed.Write("f");
        var next = await waiting;
        Assert.Equal([6L], Seqs(next));
        Assert.Equal(["f"], Data(next));
        Assert.Equal(6, next.GetProperty("cursor").GetInt64());
        Assert.True(next.GetProperty("atHead").GetBoolean());
    }

    [Fact]
    public async Task Read_AtTheHeadWithoutWait_ReturnsAnEmptyPageAndTheSameCursor()
    {
        var feed = new Feed();
        var tools = Tools(feed);
        var id = await Open(tools);
        feed.Write("a");
        await UntilHolds(tools, id, 1);

        var page = await Read(tools, id, 1);

        Assert.Empty(Seqs(page));
        Assert.Equal(1, page.GetProperty("cursor").GetInt64());
        Assert.True(page.GetProperty("atHead").GetBoolean());
        Assert.False(page.GetProperty("ended").GetBoolean());
    }

    [Fact]
    public async Task Read_UnknownSubscription_SaysNoneIsOpen()
    {
        var tools = Tools(new Feed());

        var page = await Read(tools, "sub_nope", 0);

        Assert.Contains("No subscription 'sub_nope' is open", page.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Close_StopsTheStream_AndAReadAfterSaysItWasClosed()
    {
        var feed = new Feed();
        var tools = Tools(feed);
        var id = await Open(tools);

        using (var closed = JsonDocument.Parse(await tools.SubscriptionClose(id)))
            Assert.True(closed.RootElement.GetProperty("closed").GetBoolean());

        await feed.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var page = await Read(tools, id, 0);
        Assert.Contains("is gone: closed", page.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, _subscriptions.Count);
    }

    [Fact]
    public async Task EndedStream_GivesItsLastFramesWithEnded_ThenTheSubscriptionIsGone()
    {
        var feed = new Feed();
        var tools = Tools(feed);
        var id = await Open(tools);
        feed.Write("last");
        feed.Frames.Writer.Complete();

        JsonElement page;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        do page = await Read(tools, id, 0, waitMs: 200);
        while (!page.GetProperty("ended").GetBoolean() && DateTime.UtcNow < deadline);

        Assert.Equal(["last"], Data(page));
        Assert.Equal("the stream ended", page.GetProperty("endReason").GetString());
        var after = await Read(tools, id, 1);
        Assert.Contains("is gone: the stream ended", after.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailingStream_EndsWithItsMessage()
    {
        var feed = new Feed { FailAtEnd = new InvalidOperationException("broker went away") };
        var tools = Tools(feed);
        var id = await Open(tools);
        feed.Frames.Writer.Complete();

        JsonElement page;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        do page = await Read(tools, id, 0, waitMs: 200);
        while (!page.GetProperty("ended").GetBoolean() && DateTime.UtcNow < deadline);

        Assert.Contains("broker went away", page.GetProperty("endReason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FullBuffer_LetsTheOldestGo_AndTheReadCountsWhatItMissed()
    {
        var feed = new Feed();
        var tools = Tools(feed, o => o.SubscriptionMaxFrames = 3);
        var id = await Open(tools);
        feed.Write("1", "2", "3", "4", "5");
        await UntilHolds(tools, id, 5);

        var page = await Read(tools, id, 0);

        Assert.Equal([3L, 4L, 5L], Seqs(page));
        Assert.Equal(2, page.GetProperty("missed").GetInt64());
        Assert.Equal(5, page.GetProperty("cursor").GetInt64());
    }

    [Fact]
    public async Task Follow_IsHeldToTheAllowlist()
    {
        var feed = new Feed();
        var tools = Tools(feed, arbitraryUrls: false);

        var result = await tools.Subscribe("http://elsewhere:1", "S", "M", follow: true, ct: Ct);

        Assert.DoesNotContain("subscriptionId", result, StringComparison.Ordinal);
        Assert.Equal(0, _subscriptions.Count);
        Assert.Empty(feed.Metadata);
    }

    [Fact]
    public async Task Follow_GoesThroughThePipeline_AndStampsTraceparent()
    {
        var feed = new Feed();
        var tools = Tools(feed);
        var id = await Open(tools);
        feed.Write("a");
        await UntilHolds(tools, id, 1);

        Assert.Contains("traceparent", Assert.Single(feed.Metadata)!.Keys);
    }

    [Fact]
    public async Task Follow_PastMaxSubscriptions_IsRefused()
    {
        var tools = Tools(new Feed(), o => o.MaxSubscriptions = 1);
        _ = await Open(tools);

        var second = await tools.Subscribe("http://localhost:5000", "S", "M", follow: true, ct: Ct);

        Assert.Contains("subscriptions are open already", second, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-1, 10, 0, "cursor must not be negative")]
    [InlineData(0, 0, 0, "pageSize must be at least 1")]
    [InlineData(0, 10, -5, "waitMs must not be negative")]
    public async Task Read_RefusesBadArguments(long cursor, int pageSize, int waitMs, string error)
    {
        var tools = Tools(new Feed());
        var id = await Open(tools);

        var page = await Read(tools, id, cursor, pageSize, waitMs);

        Assert.Contains(error, page.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    // ---- the store on a fake clock: ages and idle ends ----

    private static readonly SubscriptionTarget Target = new("http://localhost:5000", "grpc", "S", "M");

    private static async IAsyncEnumerable<string> FromChannel(Channel<string> channel, TaskCompletionSource stopped,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var _ = ct.Register(() => stopped.TrySetResult());
        await foreach (var frame in channel.Reader.ReadAllAsync(ct)) yield return frame;
    }

    private static async Task<SubscriptionPage> HoldsAsync(BowireMcpSubscriptions store, string id, long n)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var page = (await store.ReadAsync(id, 0, 100, TimeSpan.Zero, Ct))!;
            if (page.Frames.Count > 0 && page.Frames[^1].Seq >= n) return page;
            await Task.Delay(10, Ct);
        }
        throw new TimeoutException($"never held frame {n}");
    }

    [Fact]
    public async Task Store_AnUnreadSubscriptionEndsAfterTheIdleTimeout_AndStopsItsStream()
    {
        var time = new FakeTimeProvider();
        await using var store = new BowireMcpSubscriptions(time);
        var channel = Channel.CreateUnbounded<string>();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = store.Open(ct => FromChannel(channel, stopped, ct),
            new SubscriptionLimits(100, TimeSpan.FromHours(1), TimeSpan.FromMinutes(2), 4), Target)!;

        time.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal(1, store.Count);

        // The store's sweep ends it with no tool call at all.
        time.Advance(TimeSpan.FromSeconds(2));
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(0, store.Count);
        Assert.Null(await store.ReadAsync(id, 0, 10, TimeSpan.Zero, Ct));
        Assert.Contains("without a read", store.WhyGone(id), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Store_AReadKeepsTheSubscriptionAlive()
    {
        var time = new FakeTimeProvider();
        await using var store = new BowireMcpSubscriptions(time);
        var channel = Channel.CreateUnbounded<string>();
        var id = store.Open(ct => FromChannel(channel, new TaskCompletionSource(), ct),
            new SubscriptionLimits(100, TimeSpan.FromHours(1), TimeSpan.FromMinutes(2), 4), Target)!;

        time.Advance(TimeSpan.FromSeconds(90));
        Assert.NotNull(await store.ReadAsync(id, 0, 10, TimeSpan.Zero, Ct));
        time.Advance(TimeSpan.FromSeconds(90));

        Assert.Equal(1, store.Count);
    }

    [Fact]
    public async Task Store_FramesOlderThanMaxAgeAreLetGo_AndCountedAsMissed()
    {
        var time = new FakeTimeProvider();
        await using var store = new BowireMcpSubscriptions(time);
        var channel = Channel.CreateUnbounded<string>();
        var id = store.Open(ct => FromChannel(channel, new TaskCompletionSource(), ct),
            new SubscriptionLimits(100, TimeSpan.FromMinutes(5), TimeSpan.FromHours(1), 4), Target)!;
        Assert.True(channel.Writer.TryWrite("old"));
        await HoldsAsync(store, id, 1);

        time.Advance(TimeSpan.FromMinutes(4));
        Assert.True(channel.Writer.TryWrite("young"));
        await HoldsAsync(store, id, 2);
        time.Advance(TimeSpan.FromMinutes(2));

        var page = (await store.ReadAsync(id, 0, 100, TimeSpan.Zero, Ct))!;
        Assert.Equal(["young"], page.Frames.Select(f => f.Data));
        Assert.Equal(1, page.Missed);
        Assert.Equal(2, page.Cursor);
    }

    [Fact]
    public async Task Store_AWaitThatPassesWithoutAFrame_ReturnsAnEmptyPage()
    {
        var time = new FakeTimeProvider();
        await using var store = new BowireMcpSubscriptions(time);
        var channel = Channel.CreateUnbounded<string>();
        var id = store.Open(ct => FromChannel(channel, new TaskCompletionSource(), ct),
            new SubscriptionLimits(100, TimeSpan.FromHours(1), TimeSpan.FromHours(1), 4), Target)!;

        var read = store.ReadAsync(id, 0, 10, TimeSpan.FromSeconds(30), Ct);
        Assert.False(read.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(30));
        var page = (await read.WaitAsync(TimeSpan.FromSeconds(10), Ct))!;

        Assert.Empty(page.Frames);
        Assert.Equal(0, page.Cursor);
        Assert.True(page.AtHead);
    }
}
