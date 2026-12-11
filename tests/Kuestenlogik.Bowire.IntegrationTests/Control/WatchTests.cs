// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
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
    private sealed class StreamingPlugin : IBowireProtocol
    {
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

    private static HttpRequestMessage Watch(params object[] feeds) => new(HttpMethod.Post, new Uri("/bowire/api/v1/control:watch", UriKind.Relative))
    {
        Content = new StringContent(JsonSerializer.Serialize(new { serverUrl = "fake://twin", feeds }), Encoding.UTF8, "application/json"),
    };

    /// <summary>The events of a watch that ends by itself, one JSON object a line.</summary>
    private async Task<List<JsonElement>> ReadAll(params object[] feeds)
    {
        using var request = Watch(feeds);
        using var response = await _host.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, body);
        return [.. body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.Clone())];
    }

    private static string[] FeedIds(JsonElement e, string kind)
        => [.. e.GetProperty(kind).GetProperty("feedIds").EnumerateArray().Select(x => x.GetString()!)];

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

    private BowireInvocationPipeline Pipeline()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(_plugin);
        return new BowireInvocationPipeline(registry, new BowireOptions(), BowireTargetPolicy.Unrestricted,
            new ServiceCollection().BuildServiceProvider());
    }

    private static WatchRequest Request(string method)
    {
        var request = new WatchRequest { ServerUrl = "fake://twin" };
        request.Feeds.Add(new ControlFeed { Id = "alt", Element = "alt", Service = "Frame", Method = method, Request = "{}" });
        return request;
    }

    [Fact]
    public async Task Watch_TheClientLeavesBeforeAnyMessage_EndsQuietly()
    {
        using var leave = new CancellationTokenSource();
        var run = WatchRpc.RunAsync(Request("Silent"), _ => Task.CompletedTask, Pipeline(), null, leave.Token);
        while (_plugin.Opened.IsEmpty) await Task.Yield();

        await leave.CancelAsync();

        await run.WaitAsync(TestContext.Current.CancellationToken);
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

        await WatchRpc.RunAsync(Request("Endless"), Write, Pipeline(), null, leave.Token)
            .WaitAsync(TestContext.Current.CancellationToken);
    }
}
