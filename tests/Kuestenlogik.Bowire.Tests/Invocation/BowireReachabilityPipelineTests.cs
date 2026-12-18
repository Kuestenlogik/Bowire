// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Tests.Invocation;

/// <summary>
/// #1215: whether a target and its services are there, asked through the
/// pipeline like any call — target policy and protocol pick included.
/// </summary>
public sealed class BowireReachabilityPipelineTests
{
    private class PlainProtocol(string id) : IBowireProtocol
    {
        public string Id => id;
        public string Name => id;
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }

    private sealed class ReachableProtocol(string id) : PlainProtocol(id), IBowireReachability
    {
        public BowireReachability Answer { get; init; } = BowireReachability.Unknown([]);
        public IReadOnlyList<BowireReachability> Changes { get; init; } = [];
        public Exception? Throw { get; init; }
        public int Calls { get; private set; }

        public Task<BowireReachability> GetReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
        {
            Calls++;
            return Throw is { } ex ? Task.FromException<BowireReachability>(ex) : Task.FromResult(Answer);
        }

        public async IAsyncEnumerable<BowireReachability> WatchReachabilityAsync(string serverUrl, IReadOnlyList<string> services,
            [EnumeratorCancellation] CancellationToken ct)
        {
            Calls++;
            foreach (var change in Changes)
            {
                await Task.Yield();
                yield return change;
            }
        }
    }

    /// <summary>A watch that fails where an async iterator never does: creating or disposing its enumerator.</summary>
    private sealed class BrokenWatchProtocol(string id, bool onCreate) : PlainProtocol(id), IBowireReachability
    {
        public Task<BowireReachability> GetReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
            => Task.FromResult(BowireReachability.Unknown(services));

        public IAsyncEnumerable<BowireReachability> WatchReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
            => new Broken(onCreate);

        private sealed class Broken(bool onCreate) : IAsyncEnumerable<BowireReachability>, IAsyncEnumerator<BowireReachability>
        {
            private bool _done;
            public BowireReachability Current { get; } = new(BowireReachabilityState.Reachable, "", []);

            public IAsyncEnumerator<BowireReachability> GetAsyncEnumerator(CancellationToken ct = default)
                => onCreate ? throw new InvalidOperationException("the session is gone") : this;

            public ValueTask<bool> MoveNextAsync()
            {
                var first = !_done;
                _done = true;
                return ValueTask.FromResult(first);
            }

            public ValueTask DisposeAsync() => throw new InvalidOperationException("dispose failed");
        }
    }

    // #1217: a plugin's watch that throws on creating or disposing its
    // enumerator ends as unknown or quietly; no fault escapes to a caller
    // that runs the watch fire-and-forget.
    [Fact]
    public async Task WatchReachability_ThePluginThrowsCreatingTheEnumerator_YieldsUnknownWithTheReason()
    {
        var pipeline = Pipeline(null, new BrokenWatchProtocol("broken", onCreate: true));

        var seen = new List<BowireReachability>();
        await foreach (var r in pipeline.WatchReachabilityAsync("http://twin", "broken", ["HidJoystick"], TestContext.Current.CancellationToken))
            seen.Add(r);

        var only = Assert.Single(seen);
        Assert.Equal((BowireReachabilityState.Unknown, "the session is gone"), (only.Target, only.Reason));
    }

    [Fact]
    public async Task WatchReachability_ThePluginThrowsDisposingTheEnumerator_EndsQuietly()
    {
        var pipeline = Pipeline(null, new BrokenWatchProtocol("broken", onCreate: false));

        var seen = new List<BowireReachability>();
        await foreach (var r in pipeline.WatchReachabilityAsync("http://twin", "broken", ["HidJoystick"], TestContext.Current.CancellationToken))
            seen.Add(r);

        Assert.Equal(BowireReachabilityState.Reachable, Assert.Single(seen).Target);
    }

    private static BowireInvocationPipeline Pipeline(BowireTargetPolicy? policy, IBowireProtocol protocol)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);
        return new BowireInvocationPipeline(registry, new BowireOptions(), policy ?? BowireTargetPolicy.Unrestricted,
            new ServiceCollection().BuildServiceProvider());
    }

    private static BowireReachability TwinGone() => new(BowireReachabilityState.Unreachable, "no participant",
        [new BowireServiceReachability("HidJoystick", BowireReachabilityState.Unreachable, "no participant")]);

    [Fact]
    public async Task GetReachability_APluginWithTheCapability_ReportsWhatItSays()
    {
        var answer = TwinGone();
        var pipeline = Pipeline(null, new ReachableProtocol("dds") { Answer = answer });

        var got = await pipeline.GetReachabilityAsync("dds://twin", "dds", ["HidJoystick"], TestContext.Current.CancellationToken);

        Assert.Equal(BowireReachabilityState.Unreachable, got.Target);
        Assert.Equal("no participant", got.Reason);
        var service = Assert.Single(got.Services);
        Assert.Equal(("HidJoystick", BowireReachabilityState.Unreachable), (service.Service, service.State));
    }

    [Fact]
    public async Task GetReachability_APluginWithoutIt_IsUnknown_ForTheTargetAndEveryService()
    {
        var pipeline = Pipeline(null, new PlainProtocol("dds"));

        var got = await pipeline.GetReachabilityAsync("dds://twin", "dds", ["HidJoystick", "Camera"], TestContext.Current.CancellationToken);

        Assert.Equal(BowireReachabilityState.Unknown, got.Target);
        Assert.Equal(["HidJoystick", "Camera"], got.Services.Select(s => s.Service));
        Assert.All(got.Services, s => Assert.Equal(BowireReachabilityState.Unknown, s.State));
    }

    [Fact]
    public async Task GetReachability_ALockedOutUrl_IsRefused_AndNeverAsksThePlugin()
    {
        var options = new BowireOptions();
        options.AllowedServerUrls.Add("dds://twin");
        var plugin = new ReachableProtocol("dds");
        var pipeline = Pipeline(BowireTargetPolicy.For(options), plugin);

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(() =>
            pipeline.GetReachabilityAsync("dds://elsewhere", "dds", [], TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.TargetNotAllowed, ex.Failure);
        Assert.Equal(0, plugin.Calls);
    }

    [Fact]
    public async Task GetReachability_APluginThatThrows_IsUnknown_WithTheErrorAsReason()
    {
        var pipeline = Pipeline(null, new ReachableProtocol("dds") { Throw = new InvalidOperationException("runtime gone") });

        var got = await pipeline.GetReachabilityAsync("dds://twin", "dds", ["HidJoystick"], TestContext.Current.CancellationToken);

        Assert.Equal(BowireReachabilityState.Unknown, got.Target);
        Assert.Contains("runtime gone", got.Reason, StringComparison.Ordinal);
        Assert.Equal(BowireReachabilityState.Unknown, Assert.Single(got.Services).State);
    }

    [Fact]
    public async Task WatchReachability_PassesThePluginsChanges_InOrder()
    {
        var back = new BowireReachability(BowireReachabilityState.Reachable, "", []);
        var pipeline = Pipeline(null, new ReachableProtocol("dds") { Changes = [TwinGone(), back] });

        var seen = new List<BowireReachabilityState>();
        await foreach (var r in pipeline.WatchReachabilityAsync("dds://twin", "dds", ["HidJoystick"], TestContext.Current.CancellationToken))
            seen.Add(r.Target);

        Assert.Equal([BowireReachabilityState.Unreachable, BowireReachabilityState.Reachable], seen);
    }

    [Fact]
    public async Task WatchReachability_APluginWithoutIt_YieldsUnknownOnce_AndEnds()
    {
        var pipeline = Pipeline(null, new PlainProtocol("dds"));

        var seen = new List<BowireReachability>();
        await foreach (var r in pipeline.WatchReachabilityAsync("dds://twin", "dds", ["Camera"], TestContext.Current.CancellationToken))
            seen.Add(r);

        var only = Assert.Single(seen);
        Assert.Equal(BowireReachabilityState.Unknown, only.Target);
        Assert.Equal("Camera", Assert.Single(only.Services).Service);
    }
}
