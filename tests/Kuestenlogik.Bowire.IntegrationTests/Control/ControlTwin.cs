// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Kuestenlogik.Bowire.IntegrationTests.Control;

/// <summary>The fake twin the control tests drive: what reached it, its plugin, and a host serving it (#1224, #1225).</summary>
/// <summary>What reached the target: every send, as JSON, and "close" per channel closed.</summary>
internal sealed class TwinTarget
{
    private readonly List<(Func<bool> Met, TaskCompletionSource Done)> _waiters = [];
    public ConcurrentQueue<string> Log { get; } = new();

    /// <summary>Completes when the target has had <paramref name="count"/> sends, calls or closes.</summary>
    public Task Reached(int count) => When(() => Log.Count >= count);

    /// <summary>Completes when <paramref name="met"/> holds, checked at each entry.</summary>
    public Task When(Func<bool> met)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waiters) _waiters.Add((met, reached));
        Check();
        return reached.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    public void Add(string entry)
    {
        Log.Enqueue(entry);
        Check();
    }

    private void Check()
    {
        lock (_waiters)
        {
            foreach (var waiter in _waiters.Where(w => w.Met()).ToList())
            {
                waiter.Done.TrySetResult();
                _waiters.Remove(waiter);
            }
        }
    }

    public List<double> Values(int axis = 3) => [.. Log
        .Where(l => l.StartsWith('{') && JsonNode.Parse(l)!["Axis"]?["KeyAxisIndex"]?.GetValue<int>() == axis)
        .Select(l => JsonNode.Parse(l)!["Axis"]!["Value"]!.GetValue<double>())];
}

internal sealed class TwinPlugin(TwinTarget target) : IBowireProtocol, IBowireReachability, IBowireControlPresets
{
    public BowireReachability Reachability { get; set; } = new(BowireReachabilityState.Reachable, "", []);

    private readonly Lock _lock = new();
    private readonly List<Channel<string>> _readers = [];
    private string? _latest;

    /// <summary>The count of messages a reader had taken each time it asked for the next one.</summary>
    public Channel<int> Asked { get; } = Channel.CreateUnbounded<int>();

    /// <summary>
    /// A position, reported to every stream open on the target as a real one
    /// reports to each caller; a stream opened later starts with the latest.
    /// </summary>
    public void Report(string message)
    {
        lock (_lock)
        {
            _latest = message;
            foreach (var reader in _readers) reader.Writer.TryWrite(message);
        }
    }

    public string Id => "fake";
    public string Name => "fake";
    public string IconSvg => "<svg/>";

    public IReadOnlyList<BowireControlPreset> GetControlPresets() =>
    [
        new BowireControlPreset("drone", "Drone", [new BowireControlBinding("lift", "left.y", "HidJoystick", "ReportAxis",
            """{"Axis":{"KeyAxisIndex":3,"Value":0}}""", "Axis.Value", -1, 1, 0, true, "Axis.KeyAxisIndex")], []),
        // #1225: two sticks guidance moves, a map with its position feeds and a route one waypoint 100 m north.
        new BowireControlPreset("rover", "Rover",
            [
                new BowireControlBinding("forward", "left.y", "HidJoystick", "ReportAxis",
                    """{"Axis":{"KeyAxisIndex":1,"Value":0}}""", "Axis.Value", -1, 1, 0, true, "Axis.KeyAxisIndex"),
                new BowireControlBinding("yaw", "right.x", "HidJoystick", "ReportAxis",
                    """{"Axis":{"KeyAxisIndex":2,"Value":0}}""", "Axis.Value", -1, 1, 0, true, "Axis.KeyAxisIndex"),
            ],
            [
                new BowireControlElement("map", "map", "Map")
                {
                    Waypoints = [new BowireControlWaypoint(47.0508983, 8.31)],
                    Guidance = new BowireControlGuidance
                    {
                        Forward = new BowireControlGuidanceAxis("left.y"), Yaw = new BowireControlGuidanceAxis("right.x"),
                        FullSpeedMps = 32, FullYawDegPerS = 90, SpeedLimitMps = 12, ArrivalToleranceM = 4, SlowdownM = 25, YawFullAtDeg = 45,
                    },
                },
            ],
            [
                new BowireControlFeed("lat", "map", "Frame", "Positions", "{}", "Lat", -90, 90) { Value = "latitude" },
                new BowireControlFeed("lon", "map", "Frame", "Positions", "{}", "Lon", -180, 180) { Value = "longitude" },
            ]),
    ];

    public Task<BowireReachability> GetReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
        => Task.FromResult(Reachability);

    public IAsyncEnumerable<BowireReachability> WatchReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
        => new[] { Reachability }.ToAsyncEnumerable();

    public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
        => Task.FromResult(new List<BowireServiceInfo>());

    public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
        bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        // #1208/#1214: a mission's calls, recorded as "method json".
        target.Add(method + " " + string.Join(",", jsonMessages));
        return Task.FromResult(new InvokeResult("{}", 0, "OK", []));
    }

    public IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
        => Read(ct);

    // The reader handles a message before it asks for the next: asking says the last one is read.
    private async IAsyncEnumerable<string> Read([EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<string>();
        lock (_lock)
        {
            if (_latest is { } latest) channel.Writer.TryWrite(latest);
            _readers.Add(channel);
        }
        try
        {
            var taken = 0;
            while (true)
            {
                Asked.Writer.TryWrite(taken);
                var message = await channel.Reader.ReadAsync(ct);
                taken++;
                yield return message;
            }
        }
        finally
        {
            lock (_lock) _readers.Remove(channel);
        }
    }

    public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        => Task.FromResult<IBowireChannel?>(new Sink(target));

    private sealed class Sink(TwinTarget target) : IBowireChannel
    {
        public string Id => "sink";
        public bool IsClientStreaming => true;
        public bool IsServerStreaming => false;
        public int SentCount => 0;
        public bool IsClosed { get; private set; }
        public long ElapsedMs => 0;

        public Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default)
        {
            target.Add(jsonMessage);
            return Task.FromResult(true);
        }

        public Task CloseAsync(CancellationToken ct = default)
        {
            IsClosed = true;
            target.Add("close");
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<string> ReadResponsesAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class TwinHost(WebApplication app, FakeTimeProvider time) : IAsyncDisposable
{
    public WebApplication App => app;
    public FakeTimeProvider Time => time;
    public HttpClient Http { get; } = new() { BaseAddress = new Uri(app.Urls.First()) };

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await app.DisposeAsync().ConfigureAwait(false);
    }

    /// <param name="requests">#1229: when given, every request's path and Authorization header, in order.</param>
    public static async Task<TwinHost> StartAsync(IBowireProtocol plugin, Kuestenlogik.Bowire.Auth.BowireAuditLog? audit = null, Dictionary<string, string?>? settings = null,
        System.Collections.Concurrent.ConcurrentQueue<(string Path, string? Authorization)>? requests = null)
    {
        _ = typeof(BowireControlServiceContribution).Assembly;
        var time = new FakeTimeProvider();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        if (settings is not null) builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddBowire();
        builder.Services.AddSingleton<TimeProvider>(time);
        if (audit is not null) builder.Services.AddSingleton(audit);
        var app = builder.Build();
        if (requests is not null)
        {
            app.Use((context, next) =>
            {
                requests.Enqueue((context.Request.Path.Value ?? "", context.Request.Headers.Authorization.Count == 0
                    ? null : string.Join(" | ", context.Request.Headers.Authorization.ToArray())));
                return next(context);
            });
        }
        app.MapBowire("/bowire");
        var registry = new BowireProtocolRegistry();
        registry.Register(plugin);
        app.Services.GetRequiredService<BowireHostRegistry>().Set(registry);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new TwinHost(app, time);
    }
}
