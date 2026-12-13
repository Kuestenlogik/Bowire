// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.Extensions.Time.Testing;

namespace Kuestenlogik.Bowire.Tests.Control;

/// <summary>
/// #1207 — an operation session flies a route: it follows the position feed, moves
/// the guidance's bindings, and puts them to neutral at the end, on abort, on
/// pause, when the position goes quiet, on the dead man and when the panel
/// takes over. Positions are written by the test; every wait is for a message
/// the session sends, and time is a <see cref="FakeTimeProvider"/>.
/// </summary>
public sealed class OperateFlightTests
{
    // The dead man fires before a position is missed for long; the lost test keeps it away with heartbeats.
    private static readonly ControlOptions s_options = new(DeadManMs: 400, HeartbeatMs: 80, SendIntervalMs: 50)
    {
        RouteFixTimeoutMs = 1000,
        RouteProgressMs = 250,
    };

    private const double Lat = 47.05, Lon = 8.31;

    private static BowireControlBinding Axis(string id, int index, string input) => new(
        id, input, "HidJoystick", "ReportAxis",
        $$$"""{"Axis":{"KeyAxisIndex":{{{index}}},"Value":0}}""", "Axis.Value",
        -1, 1, 0, DeadMan: true, "Axis.KeyAxisIndex");

    private static readonly BowireControlBinding[] Bindings =
        [Axis("forward", 1, "left.y"), Axis("yaw", 2, "right.x"), Axis("pan", 4, "gimbal.x")];

    private static ControlWaypoint North(double metres) => new() { Latitude = Lat + metres / 111_320.0, Longitude = Lon };

    private static string Fix(double metresNorth) => $$"""{"Lat":{{(Lat + metresNorth / 111_320.0).ToString(System.Globalization.CultureInfo.InvariantCulture)}},"Lon":{{Lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""";

    private static OperateFly Route(string forward = "left.y", params ControlWaypoint[] waypoints)
    {
        var fly = new OperateFly
        {
            Element = "map",
            Guidance = new ControlGuidance
            {
                Forward = new ControlGuidanceAxis { Input = forward }, Yaw = new ControlGuidanceAxis { Input = "right.x" },
                FullSpeedMps = 32, FullYawDegPerS = 90, SpeedLimitMps = 12, ArrivalToleranceM = 4, SlowdownM = 25, YawFullAtDeg = 45,
            },
            Latitude = new ControlFeed { Id = "lat", Service = "Frame", Method = "Positions", Request = "{}", ValuePath = "Lat" },
            Longitude = new ControlFeed { Id = "lon", Service = "Frame", Method = "Positions", Request = "{}", ValuePath = "Lon" },
        };
        fly.Waypoints.AddRange(waypoints.Length > 0 ? waypoints : [North(100), North(200)]);
        return fly;
    }

    private sealed class FakeChannel(string method, ConcurrentQueue<string> log) : IBowireChannel
    {
        public string Id => method;
        public bool IsClientStreaming => true;
        public bool IsServerStreaming => false;
        public int SentCount => 0;
        public bool IsClosed => false;
        public long ElapsedMs => 0;

        public Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default)
        {
            log.Enqueue(jsonMessage);
            return Task.FromResult(true);
        }

        public Task CloseAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async IAsyncEnumerable<string> ReadResponsesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly List<OperateServerMessage> _emitted = [];
        private readonly SemaphoreSlim _signal = new(0);

        public ConcurrentQueue<string> Log { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public Channel<string> Positions { get; } = Channel.CreateUnbounded<string>();
        public OperateSession Session { get; }
        public List<ControlFeed> Watched { get; } = [];

        public Rig()
        {
            Session = new OperateSession(Bindings, "http://twin",
                (_, method, _) => Task.FromResult<IBowireChannel>(new FakeChannel(method, Log)),
                s_options, Time, m =>
                {
                    lock (_emitted) _emitted.Add(m);
                    _signal.Release();
                });
        }

        public async Task Start()
        {
            await Session.OpenAsync(TestContext.Current.CancellationToken);
            Session.TakeControl();
        }

        public void Fly(OperateFly fly) => Session.Fly(fly, (feed, ct) =>
        {
            lock (Watched) Watched.Add(feed);
            return Positions.Reader.ReadAllAsync(ct);
        }, (_, _, _, _) => throw new InvalidOperationException("guidance calls no method"));

        public Task Position(double metresNorth) => Positions.Writer.WriteAsync(Fix(metresNorth), TestContext.Current.CancellationToken).AsTask();

        /// <summary>The values sent to one axis, in order.</summary>
        public List<double> Values(int index) => [.. Log
            .Select(l => JsonNode.Parse(l)!["Axis"]!)
            .Where(a => a["KeyAxisIndex"]!.GetValue<int>() == index)
            .Select(a => a["Value"]!.GetValue<double>())];

        public List<OperateRoute> Routes()
        {
            lock (_emitted) return [.. _emitted.Where(m => m.KindCase == OperateServerMessage.KindOneofCase.Route).Select(m => m.Route)];
        }


        /// <summary>Waits, message by message, until the session has sent what makes <paramref name="done"/> true.</summary>
        public async Task Until(Func<Rig, bool> done)
        {
            var ct = TestContext.Current.CancellationToken;
            while (!done(this))
            {
                if (!await _signal.WaitAsync(TimeSpan.FromSeconds(10), ct))
                    Assert.Fail("The session sent nothing more, and what the test waits for did not come.");
            }
        }

        public Task UntilState(string state) => Until(r => r.Routes().Any(x => x.State == state));

        public async ValueTask DisposeAsync()
        {
            Positions.Writer.TryComplete();
            await Session.DisposeAsync();
            _signal.Dispose();
        }
    }

    [Fact]
    public async Task Fly_WithoutControl_IsRefused()
    {
        await using var rig = new Rig();
        await rig.Session.OpenAsync(TestContext.Current.CancellationToken);

        rig.Fly(Route());

        await rig.UntilState("refused");
        Assert.Contains("take control", rig.Routes().Single().Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fly_WithAnInputNoBindingMoves_IsRefusedNamingIt()
    {
        await using var rig = new Rig();
        await rig.Start();

        rig.Fly(Route(forward: "nope.y"));

        await rig.UntilState("refused");
        Assert.Contains("nope.y", rig.Routes().Single().Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Flying_MovesTheGuidedBindings_OnThePositionFeedsCall()
    {
        await using var rig = new Rig();
        await rig.Start();

        rig.Fly(Route());
        await rig.Position(0);

        await rig.Until(r => r.Values(1).Count > 0);
        Assert.True(rig.Values(1)[^1] > 0, "flies forward to find its heading");
        Assert.Equal(("flying", 0), (rig.Routes()[0].State, rig.Routes()[0].Active));
        Assert.Equal("Positions", Assert.Single(rig.Watched).Method);
    }

    [Fact]
    public async Task ReachingEveryWaypoint_IsDone_AndPutsTheGuidedBindingsToNeutral()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route());

        await rig.Position(0);
        await rig.Until(r => r.Values(1).Count > 0);
        await rig.Position(100);
        await rig.Until(r => r.Routes().Any(x => x.Active == 1));
        await rig.Position(200);
        await rig.UntilState("done");
        await rig.Until(r => r.Values(1)[^1] == 0 && r.Values(2).Count > 0 && r.Values(2)[^1] == 0);

        Assert.Empty(rig.Values(4));
    }

    [Fact]
    public async Task Abort_StopsTheRoute_AndPutsTheGuidedBindingsToNeutral()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route());
        await rig.Position(0);
        await rig.Until(r => r.Values(1).Count > 0);

        await rig.Session.AbortAsync(new OperateAbort(), (_, _, _, _) => Task.CompletedTask);
        await rig.Until(r => r.Routes().Any(x => x.State == "stopped" && x.Reason == "abort") && r.Values(1)[^1] == 0 && r.Values(2)[^1] == 0);
    }

    [Fact]
    public async Task NoPositionForAWhile_IsLost_AndPutsTheGuidedBindingsToNeutral()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route());
        await rig.Position(0);
        await rig.Until(r => r.Values(1).Count > 0);

        for (var elapsed = 0; elapsed < s_options.RouteFixTimeoutMs; elapsed += 100)
        {
            rig.Session.Heartbeat();
            rig.Time.Advance(TimeSpan.FromMilliseconds(100));
        }

        await rig.UntilState("lost");
        await rig.Until(r => r.Values(1)[^1] == 0);
    }

    [Fact]
    public async Task TheDeadMan_StopsTheRoute()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route());
        await rig.Position(0);
        await rig.Until(r => r.Values(1).Count > 0);

        rig.Time.Advance(TimeSpan.FromMilliseconds(s_options.DeadManMs));

        await rig.Until(r => r.Routes().Any(x => x.State == "stopped" && x.Reason == "dead_man"));
        await rig.Until(r => r.Values(1)[^1] == 0);
    }

    [Fact]
    public async Task PanelInputOnAGuidedBinding_TakesOver()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route());
        await rig.Position(0);
        await rig.Until(r => r.Values(1).Count > 0);

        await rig.Session.InputAsync("forward", 0.5);

        await rig.Until(r => r.Routes().Any(x => x.State == "stopped" && x.Reason == "taken_over"));
        Assert.Equal(0.5, rig.Values(1)[^1]);
    }

    [Fact]
    public async Task Release_WhileFlying_LeavesTheGuidedBindingsToGuidance()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route());
        await rig.Position(0);
        await rig.Until(r => r.Values(1).Count > 0);
        var forward = rig.Values(1)[^1];

        await rig.Session.ReleaseAsync();

        Assert.Equal([0], rig.Values(4));
        Assert.Equal(forward, rig.Values(1)[^1]);
        Assert.Equal("flying", rig.Routes()[^1].State);
    }

    [Fact]
    public async Task Pause_HoldsTheRoute_AndResumeFliesOn()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route());
        await rig.Position(0);
        await rig.Until(r => r.Values(1).Count > 0);

        await rig.Session.PauseAsync();
        await rig.Until(r => r.Routes().Any(x => x.State == "paused") && r.Values(1)[^1] == 0);
        rig.Session.Resume();
        await rig.Until(r => r.Routes()[^1].State == "flying");
        await rig.Position(1);

        await rig.Until(r => r.Values(1)[^1] > 0);
    }
}
