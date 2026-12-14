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

/// <summary>
/// #1224: sessions the server holds, for a client that cannot keep the Operate
/// stream alive: opened, taken, set and released over unary calls (here their
/// REST form), each value held for a bounded time, the session closed when idle.
/// </summary>
public sealed class HeldSessionTests
{
    /// <summary>What reached the target: every send, as JSON, and "close" per channel closed.</summary>
    private sealed class Target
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

    private sealed class TwinPlugin(Target target) : IBowireProtocol, IBowireReachability, IBowireControlPresets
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

        private sealed class Sink(Target target) : IBowireChannel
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

    private sealed class Host(WebApplication app, FakeTimeProvider time) : IAsyncDisposable
    {
        public WebApplication App => app;
        public FakeTimeProvider Time => time;
        public HttpClient Http { get; } = new() { BaseAddress = new Uri(app.Urls.First()) };

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    private readonly Target _target = new();
    private readonly TwinPlugin _plugin;

    public HeldSessionTests() => _plugin = new TwinPlugin(_target);

    private async Task<Host> StartAsync(Kuestenlogik.Bowire.Auth.BowireAuditLog? audit = null, Dictionary<string, string?>? settings = null)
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
        app.MapBowire("/bowire");
        var registry = new BowireProtocolRegistry();
        registry.Register(_plugin);
        app.Services.GetRequiredService<BowireHostRegistry>().Set(registry);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new Host(app, time);
    }

    private static object Lift(bool deadMan = true) => new
    {
        id = "lift", input = "left.y", service = "HidJoystick", method = "ReportAxis",
        template = """{"Axis":{"KeyAxisIndex":3,"Value":0}}""", valuePath = "Axis.Value", min = -1, max = 1, neutral = 0,
        deadMan, targetKeyPath = "Axis.KeyAxisIndex",
    };

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Call(Host host, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri("/bowire/api/v1/control/" + path, UriKind.Relative));
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await host.Http.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<string> Open(Host host, params object[] bindings)
    {
        var (status, body) = await Call(host, HttpMethod.Post, "sessions", new { serverUrl = "fake://twin", bindings });
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        return body.GetProperty("sessionId").GetString()!;
    }

    private static async Task Take(Host host, string id)
    {
        var (status, body) = await Call(host, HttpMethod.Post, $"sessions/{id}:take", new { });
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.True(body.GetProperty("taken").GetBoolean(), body.ToString());
    }

    [Fact]
    public async Task Set_HoldsTheValue_ThenSendsNeutral()
    {
        await using var host = await StartAsync();
        var id = await Open(host, Lift());
        await Take(host, id);

        var (status, set) = await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.6, holdMs = 2000 });
        Assert.True(status == HttpStatusCode.OK, set.ToString());
        Assert.True(set.GetProperty("sent").GetBoolean());
        Assert.Equal(2000, set.GetProperty("holdMs").GetInt32());
        Assert.Equal([0.6], _target.Values());

        var (_, state) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.True(state.GetProperty("inControl").GetBoolean());
        var lift = state.GetProperty("bindings")[0];
        Assert.Equal(0.6, lift.GetProperty("value").GetDouble());
        Assert.True(lift.TryGetProperty("heldUntil", out _));

        host.Time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Equal([0.6], _target.Values());
        host.Time.Advance(TimeSpan.FromMilliseconds(1));
        await _target.Reached(2);
        Assert.Equal([0.6, 0.0], _target.Values());

        (_, state) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.True(state.GetProperty("inControl").GetBoolean(), "the hold ending keeps control");
        Assert.False(state.GetProperty("bindings")[0].TryGetProperty("value", out _));
    }

    [Fact]
    public async Task Set_ASecondSet_RestartsTheHold()
    {
        await using var host = await StartAsync();
        var id = await Open(host, Lift());
        await Take(host, id);
        await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.5, holdMs = 1000 });
        host.Time.Advance(TimeSpan.FromMilliseconds(800));
        await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.7, holdMs = 1000 });

        host.Time.Advance(TimeSpan.FromMilliseconds(800));
        Assert.Equal([0.5, 0.7], _target.Values());
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        await _target.Reached(3);
        Assert.Equal([0.5, 0.7, 0.0], _target.Values());
    }

    [Fact]
    public async Task Set_TheHoldIsCappedAtMaxHoldMs_AndNoneIsTheMaximum_AndABindingWithoutDeadManKeepsItsValue()
    {
        await using var host = await StartAsync(settings: new() { ["Bowire:Control:MaxHoldMs"] = "3000" });
        var id = await Open(host, Lift(), new
        {
            id = "zoom", input = "zoom", service = "Camera", method = "Zoom", template = """{"Level":0}""", valuePath = "Level",
            min = 0, max = 10, neutral = 0, deadMan = false,
        });
        await Take(host, id);

        var (_, capped) = await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.4, holdMs = 60000 });
        Assert.Equal(3000, capped.GetProperty("holdMs").GetInt32());
        var (_, none) = await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.4 });
        Assert.Equal(3000, none.GetProperty("holdMs").GetInt32());
        var (_, zoom) = await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "zoom", value = 25, holdMs = 1000 });
        Assert.Equal(0, zoom.GetProperty("holdMs").GetInt32());
        Assert.Equal(10, zoom.GetProperty("value").GetDouble());

        host.Time.Advance(TimeSpan.FromMilliseconds(3000));
        await _target.Reached(4);
        Assert.Equal("""{"Level":10}""", _target.Log.Last(l => l.Contains("Level", StringComparison.Ordinal)));
        var (_, state) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.Equal(10, state.GetProperty("bindings")[1].GetProperty("value").GetDouble());
    }

    [Fact]
    public async Task Set_WithoutControl_OrOnAnUnknownBinding_IsRefused()
    {
        await using var host = await StartAsync();
        var id = await Open(host, Lift());

        var (status, body) = await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.3 });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("Take control first", body.ToString(), StringComparison.Ordinal);
        await Take(host, id);
        (status, body) = await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "yaw", value = 0.3 });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("No binding 'yaw'", body.ToString(), StringComparison.Ordinal);
        Assert.Empty(_target.Values());
    }

    [Fact]
    public async Task Release_SendsNeutral_AndKeepsControl()
    {
        await using var host = await StartAsync();
        var id = await Open(host, Lift());
        await Take(host, id);
        await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.8 });

        var (_, state) = await Call(host, HttpMethod.Post, $"sessions/{id}:release", new { });

        Assert.Equal([0.8, 0.0], _target.Values());
        Assert.True(state.GetProperty("inControl").GetBoolean());
        Assert.Equal("release", state.GetProperty("neutralised").GetProperty("cause").GetString());
        Assert.False(state.GetProperty("bindings")[0].TryGetProperty("value", out _));
    }

    [Fact]
    public async Task Idle_ClosesTheSession_SendingNeutral_AndACallWaitsAnotherWindow()
    {
        await using var host = await StartAsync(settings: new() { ["Bowire:Control:SessionIdleMs"] = "10000", ["Bowire:Control:MaxHoldMs"] = "60000" });
        var id = await Open(host, Lift());
        await Take(host, id);
        await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.5, holdMs = 60000 });

        host.Time.Advance(TimeSpan.FromMilliseconds(9000));
        var (status, _) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.Equal(HttpStatusCode.OK, status);
        host.Time.Advance(TimeSpan.FromMilliseconds(9000));
        Assert.Equal([0.5], _target.Values());

        host.Time.Advance(TimeSpan.FromMilliseconds(1000));
        await _target.Reached(3);
        Assert.Equal([0.5, 0.0], _target.Values());
        Assert.Equal("close", _target.Log.Last());
        (status, _) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Close_SendsNeutral_AndTheSessionIsGone()
    {
        await using var host = await StartAsync();
        var id = await Open(host, Lift());
        await Take(host, id);
        await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.5 });

        var (status, _) = await Call(host, HttpMethod.Delete, $"sessions/{id}");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([0.5, 0.0], _target.Values());
        Assert.Equal("close", _target.Log.Last());
        (status, _) = await Call(host, HttpMethod.Post, $"sessions/{id}:take", new { });
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    // #1211: a server-held session claims its targets like the panel's: a second one is refused as held.
    [Fact]
    public async Task Take_ATargetAnotherSessionHolds_IsRefusedAsHeld()
    {
        await using var host = await StartAsync();
        var first = await Open(host, Lift());
        await Take(host, first);
        var second = await Open(host, Lift());

        var (_, take) = await Call(host, HttpMethod.Post, $"sessions/{second}:take", new { });

        Assert.False(take.GetProperty("taken").GetBoolean());
        Assert.True(take.GetProperty("held").GetBoolean());
        Assert.Contains("Another session on this host operates", take.GetProperty("reason").GetString(), StringComparison.Ordinal);
        var operators = take.GetProperty("session").GetProperty("operators").GetProperty("operators");
        Assert.Equal(first, Assert.Single(operators.EnumerateArray()).GetProperty("sessionId").GetString());
    }

    // #1215: an unreachable target refuses the take, as in the panel.
    [Fact]
    public async Task Take_AnUnreachableTarget_IsRefusedWithWhy()
    {
        await using var host = await StartAsync();
        var plugin = _plugin;
        plugin.Reachability = new BowireReachability(BowireReachabilityState.Unreachable, "Nothing answers on the domain.", []);
        var id = await Open(host, Lift());

        var (_, take) = await Call(host, HttpMethod.Post, $"sessions/{id}:take", new { });

        Assert.False(take.GetProperty("taken").GetBoolean());
        Assert.Equal("Nothing answers on the domain.", take.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Get_HasTheLatestReadingOfEveryFeed()
    {
        await using var host = await StartAsync();
        var plugin = _plugin;
        var (status, opened) = await Call(host, HttpMethod.Post, "sessions", new
        {
            serverUrl = "fake://twin",
            bindings = new[] { Lift() },
            feeds = new object[]
            {
                new { id = "alt", element = "altimeter", value = "altitude", service = "Frame", method = "Positions", request = "{}",
                    valuePath = "Altitude[0]", match = "KeyId=Drone_1" },
                new { id = "name", element = "label", service = "Frame", method = "Positions", request = "{}", valuePath = "KeyId" },
                new { id = "speed", element = "speedometer", service = "Frame", method = "Positions", request = "{}", valuePath = "Lat",
                    longitudePath = "Lon", derive = "ground_speed" },
            },
        });
        Assert.True(status == HttpStatusCode.OK, opened.ToString());
        var id = opened.GetProperty("sessionId").GetString();

        // The stream is opened in the background: report once the session reads it.
        await plugin.Asked.Reader.ReadAsync(TestContext.Current.CancellationToken);
        plugin.Report("""{"KeyId":"Drone_2","Altitude":[100]}""");
        plugin.Report("""{"KeyId":"Drone_1","Altitude":[42.5]}""");
        // Once the session asks for a third message, it has read the second.
        while (await plugin.Asked.Reader.ReadAsync(TestContext.Current.CancellationToken) < 2) { }
        var (_, state) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        var readings = state.GetProperty("readings");

        Assert.Equal(42.5, readings[0].GetProperty("value").GetDouble());
        Assert.Equal("altitude", readings[0].GetProperty("valueName").GetString());
        Assert.Equal("\"Drone_1\"", readings[1].GetProperty("json").GetString());
        // A derived value is not computed here: no value, rather than the raw one under its name.
        Assert.False(readings[2].TryGetProperty("value", out _));
        Assert.Equal("", readings[2].TryGetProperty("json", out var json) ? json.GetString() : "");
        Assert.Contains("ground_speed", readings[2].GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_FromAPreset_UsesItsBindings_AndNamingNoneOrTwoSourcesIsRefused()
    {
        await using var host = await StartAsync();

        var (status, opened) = await Call(host, HttpMethod.Post, "sessions", new { serverUrl = "fake://twin", presetPluginId = "fake", presetId = "drone" });
        Assert.True(status == HttpStatusCode.OK, opened.ToString());
        Assert.Equal("drone", opened.GetProperty("cockpit").GetString());
        Assert.Equal("lift", opened.GetProperty("bindings")[0].GetProperty("id").GetString());

        (status, _) = await Call(host, HttpMethod.Post, "sessions", new { serverUrl = "fake://twin" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, _) = await Call(host, HttpMethod.Post, "sessions", new { serverUrl = "fake://twin", presetId = "drone", bindings = new[] { Lift() } });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, _) = await Call(host, HttpMethod.Post, "sessions", new { serverUrl = "fake://twin", presetId = "nothing" });
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task List_PagesTheCallersSessions()
    {
        await using var host = await StartAsync();
        string[] ids = [await Open(host, Lift()), await Open(host, Lift()), await Open(host, Lift())];

        var (_, first) = await Call(host, HttpMethod.Get, "sessions?pageSize=2");
        var token = first.GetProperty("nextPageToken").GetString();
        var (_, second) = await Call(host, HttpMethod.Get, $"sessions?pageSize=2&pageToken={token}");

        var seen = first.GetProperty("sessions").EnumerateArray().Concat(second.GetProperty("sessions").EnumerateArray())
            .Select(s => s.GetProperty("sessionId").GetString()).ToList();
        Assert.Equal(ids.Order(StringComparer.Ordinal), seen);
        Assert.False(second.TryGetProperty("nextPageToken", out var none) && none.GetString()!.Length > 0);
    }

    [Fact]
    public async Task HostShutdown_SendsNeutral_AndClosesTheChannels()
    {
        var host = await StartAsync();
        try
        {
            var id = await Open(host, Lift());
            await Take(host, id);
            await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.9 });

            await host.App.StopAsync(TestContext.Current.CancellationToken);

            Assert.Equal([0.9, 0.0], _target.Values());
            Assert.Equal("close", _target.Log.Last());
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task TakeAndClose_GoToTheHostsAuditLog()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bowire-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var audit = new Kuestenlogik.Bowire.Auth.BowireAuditLog(dir);
            await using (var host = await StartAsync(audit))
            {
                var (_, opened) = await Call(host, HttpMethod.Post, "sessions", new { serverUrl = "fake://twin", presetId = "drone" });
                var id = opened.GetProperty("sessionId").GetString()!;
                await Take(host, id);
                await Call(host, HttpMethod.Delete, $"sessions/{id}");
            }

            var lines = (await File.ReadAllLinesAsync(audit.File, TestContext.Current.CancellationToken)).Select(l => JsonDocument.Parse(l).RootElement).ToList();
            Assert.Equal(["control.take", "control.release"], lines.Select(l => l.GetProperty("action").GetString()));
            Assert.All(lines, l => Assert.Contains("drone", l.GetProperty("detail").GetString(), StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // #1207: two sticks guidance moves; the map's position feeds; its route one waypoint 100 m north.
    private static object Guided(string id, string input, int axis) => new
    {
        id, input, service = "HidJoystick", method = "ReportAxis", template = "{\"Axis\":{\"KeyAxisIndex\":" + axis + ",\"Value\":0}}",
        valuePath = "Axis.Value", min = -1, max = 1, neutral = 0, deadMan = true, targetKeyPath = "Axis.KeyAxisIndex",
    };

    private static object MapCockpit(object? mission = null) => new
    {
        serverUrl = "fake://twin",
        bindings = new[] { Guided("forward", "left.y", 1), Guided("yaw", "right.x", 2) },
        feeds = new object[]
        {
            new { id = "lat", element = "map", value = "latitude", service = "Frame", method = "Positions", request = "{}", valuePath = "Lat" },
            new { id = "lon", element = "map", value = "longitude", service = "Frame", method = "Positions", request = "{}", valuePath = "Lon" },
        },
        elements = new object[]
        {
            mission is null
                ? new
                {
                    id = "map", kind = "map", label = "Map",
                    waypoints = new[] { new { latitude = 47.0508983, longitude = 8.31 } },
                    guidance = new
                    {
                        forward = new { input = "left.y" }, yaw = new { input = "right.x" }, fullSpeedMps = 32, fullYawDegPerS = 90,
                        speedLimitMps = 12, arrivalToleranceM = 4, slowdownM = 25, yawFullAtDeg = 45,
                    },
                }
                : new { id = "map", kind = "map", label = "Map", mission },
        },
    };

    private static async Task<string> OpenMap(Host host, object? mission = null)
    {
        var (status, body) = await Call(host, HttpMethod.Post, "sessions", MapCockpit(mission));
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        return body.GetProperty("sessionId").GetString()!;
    }

    private static string RouteState(JsonElement session) => session.GetProperty("route").GetProperty("state").GetString()!;

    [Fact]
    public async Task Fly_GuidesTheElementsRoute_WithItsGuidanceAndFeeds_PausesResumesAndAborts()
    {
        await using var host = await StartAsync();
        var id = await OpenMap(host);
        await Take(host, id);

        var (status, flying) = await Call(host, HttpMethod.Post, $"sessions/{id}:fly", new { element = "map" });
        Assert.True(status == HttpStatusCode.OK, flying.ToString());
        Assert.Equal("flying", RouteState(flying));
        // 100 m south of the waypoint: guidance pushes forward.
        _plugin.Report("""{"Lat":47.05,"Lon":8.31}""");
        await _target.When(() => _target.Values(1).Any(v => v > 0));

        var (_, paused) = await Call(host, HttpMethod.Post, $"sessions/{id}:pause", new { });
        Assert.Equal("paused", RouteState(paused));
        Assert.Equal(0, _target.Values(1)[^1]);
        var (_, resumed) = await Call(host, HttpMethod.Post, $"sessions/{id}:resume", new { });
        Assert.Equal("flying", RouteState(resumed));

        var (_, stopped) = await Call(host, HttpMethod.Post, $"sessions/{id}:abort", new { });
        Assert.Equal("stopped", RouteState(stopped));
        Assert.Equal("abort", stopped.GetProperty("route").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Fly_GivenWaypoints_FlyThoseInPlaceOfTheElements_AndAnUnflyableRouteIsRefusedWithWhy()
    {
        await using var host = await StartAsync();
        var id = await OpenMap(host);

        var (_, refused) = await Call(host, HttpMethod.Post, $"sessions/{id}:fly", new { element = "map" });
        Assert.Equal("refused", RouteState(refused));
        Assert.Equal("take control first", refused.GetProperty("route").GetProperty("reason").GetString());

        await Take(host, id);
        (_, refused) = await Call(host, HttpMethod.Post, $"sessions/{id}:fly",
            new { element = "map", waypoints = new[] { new { latitude = 95.0, longitude = 8.31 } } });
        Assert.Equal("a waypoint is off the globe", refused.GetProperty("route").GetProperty("reason").GetString());

        var (status, unknown) = await Call(host, HttpMethod.Post, $"sessions/{id}:fly", new { element = "radar" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("No element 'radar'", unknown.ToString(), StringComparison.Ordinal);
    }

    // A route in flight keeps the session open past the idle window; it closes once the route has ended.
    [Fact]
    public async Task Idle_ARouteInFlight_KeepsTheSessionOpen()
    {
        await using var host = await StartAsync(settings: new()
        {
            ["Bowire:Control:SessionIdleMs"] = "10000", ["Bowire:Control:RouteFixTimeoutMs"] = "600000",
        });
        var id = await OpenMap(host);
        await Take(host, id);
        await Call(host, HttpMethod.Post, $"sessions/{id}:fly", new { element = "map" });

        host.Time.Advance(TimeSpan.FromMilliseconds(10000));
        var (status, state) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("flying", RouteState(state));

        await Call(host, HttpMethod.Post, $"sessions/{id}:abort", new { });
        var closes = _target.Log.Count(l => l == "close");
        host.Time.Advance(TimeSpan.FromMilliseconds(10000));
        await _target.When(() => _target.Log.Count(l => l == "close") > closes);
        (status, _) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    // #1214: with no route flown here, abort names the element whose mission the device flies on its own.
    [Fact]
    public async Task Abort_AMissionTheDeviceFliesOnItsOwn_CallsItsAbort()
    {
        await using var host = await StartAsync();
        var id = await OpenMap(host, new
        {
            abort = new { service = "Mission", method = "Abort", template = """{"Id":7}""" }, continuesWithoutOperator = true,
        });
        await Take(host, id);

        var (status, stopped) = await Call(host, HttpMethod.Post, $"sessions/{id}:abort", new { element = "map" });

        Assert.True(status == HttpStatusCode.OK, stopped.ToString());
        Assert.Equal("stopped", RouteState(stopped));
        Assert.Contains("""Abort {"Id":7}""", _target.Log);
    }

    // A session belongs to its opener: another user's call is refused, an unknown id is not found.
    [Fact]
    public async Task Get_AnotherUsersSession_IsRefused()
    {
        var held = new HeldSessions(new ServiceCollection().BuildServiceProvider());
        var registry = new BowireProtocolRegistry();
        registry.Register(new TwinPlugin(_target));
        var pipeline = new Invocation.BowireInvocationPipeline(registry, new BowireOptions(), BowireTargetPolicy.Unrestricted,
            new ServiceCollection().BuildServiceProvider());
        var alice = new OperateOwner("alice", "Alice", null, false);
        var bob = new OperateOwner("bob", "Bob", null, false);
        var session = held.Create(closed => new HeldSession(
            [new BowireControlBinding("lift", "left.y", "HidJoystick", "ReportAxis", """{"Axis":{"Value":0}}""", "Axis.Value", -1, 1, 0, true, null)],
            [], [], "fake://twin", "fake", "", pipeline, new ControlOptions(), new FakeTimeProvider(), new OperateSessions(), alice, null, closed));
        await using (session)
        {
            await session.OpenAsync(TestContext.Current.CancellationToken);

            Assert.Same(session, held.Get(session.Id, alice));
            var refused = Assert.Throws<Grpc.Core.RpcException>(() => held.Get(session.Id, bob));
            Assert.Equal(Grpc.Core.StatusCode.PermissionDenied, refused.StatusCode);
            Assert.Empty(held.Of(bob, null, 10));
            Assert.Equal(Grpc.Core.StatusCode.NotFound, Assert.Throws<Grpc.Core.RpcException>(() => held.Get("nothing", alice)).StatusCode);
        }
    }
}
