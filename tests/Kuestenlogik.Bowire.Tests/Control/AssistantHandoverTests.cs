// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.Extensions.Time.Testing;

namespace Kuestenlogik.Bowire.Tests.Control;

/// <summary>
/// #1241 — the person's panel and the session their assistant operates through:
/// the panel sees the assistant's session as the assistant's, with its route and
/// values, and a take takes it at once, the route flying on from its active
/// waypoint. The assistant's session then knows the person took over.
/// </summary>
public sealed class AssistantHandoverTests
{
    private static readonly ControlOptions s_options = new(DeadManMs: 60_000, HeartbeatMs: 80, SendIntervalMs: 50)
    {
        RouteFixTimeoutMs = 60_000,
        RouteProgressMs = 250,
    };

    private const double Lat = 47.05, Lon = 8.31;
    private static readonly OperateOwner Bob = new("bob", "Bob", null, IsAdministrator: false);
    private static readonly OperateOwner Carol = new("carol", "Carol", null, IsAdministrator: false);

    private static BowireControlBinding Axis(string id, int index, string input) => new(
        id, input, "HidJoystick", "ReportAxis",
        $$$"""{"Axis":{"KeyAxisIndex":{{{index}}},"Value":0}}""", "Axis.Value",
        -1, 1, 0, DeadMan: true, "Axis.KeyAxisIndex");

    private static readonly BowireControlBinding[] Bindings = [Axis("forward", 1, "left.y"), Axis("yaw", 2, "right.x")];

    private static ControlWaypoint North(double metres) => new() { Latitude = Lat + metres / 111_320.0, Longitude = Lon };

    private static string Fix(double metresNorth)
        => $$"""{"Lat":{{(Lat + metresNorth / 111_320.0).ToString(System.Globalization.CultureInfo.InvariantCulture)}},"Lon":{{Lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""";

    private static OperateFly Route()
    {
        var fly = new OperateFly
        {
            Element = "map",
            Guidance = new ControlGuidance
            {
                Forward = new ControlGuidanceAxis { Input = "left.y" }, Yaw = new ControlGuidanceAxis { Input = "right.x" },
                FullSpeedMps = 32, FullYawDegPerS = 90, SpeedLimitMps = 12, ArrivalToleranceM = 4, SlowdownM = 25, YawFullAtDeg = 45,
            },
            Latitude = new ControlFeed { Id = "lat", Service = "Frame", Method = "Positions", Request = "{}", ValuePath = "Lat" },
            Longitude = new ControlFeed { Id = "lon", Service = "Frame", Method = "Positions", Request = "{}", ValuePath = "Lon" },
        };
        fly.Waypoints.AddRange([North(100), North(200), North(300)]);
        return fly;
    }

    private static ControlMission Mission() => new()
    {
        Store = new ControlMissionCall { Service = "Mission", Method = "Store", Template = """{"Mission":{"Id":7,"Points":[]}}""" },
        WaypointsPath = "Mission.Points",
        WaypointTemplate = """{"Position":{"Lat":0,"Lon":0}}""",
        LatitudePath = "Position.Lat",
        LongitudePath = "Position.Lon",
        Perform = new ControlMissionCall { Service = "Mission", Method = "Perform", Template = """{"Id":7}""" },
        Abort = new ControlMissionCall { Service = "Mission", Method = "Abort", Template = """{"Id":7}""" },
        Status = new ControlFeed { Service = "Mission", Method = "Status", Request = "{}", ValuePath = "Status.Index" },
        StatePath = "Status.State",
        DoneStates = { "Completed" },
        StoppedStates = { "Aborted" },
    };

    private sealed class FakeChannel(ConcurrentQueue<string> log) : IBowireChannel
    {
        public string Id => "axis";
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

    /// <summary>One session of the rig: what it sent and what it said.</summary>
    private sealed class Side(Rig rig)
    {
        private readonly List<OperateServerMessage> _emitted = [];
        public ConcurrentQueue<string> Sent { get; } = new();
        public OperateSession Session { get; set; } = null!;

        public void Emit(OperateServerMessage message)
        {
            lock (_emitted) _emitted.Add(message);
            rig.Signal.Release();
        }

        public List<OperateServerMessage> Emitted()
        {
            lock (_emitted) return [.. _emitted];
        }

        public List<OperateRoute> Routes() => [.. Emitted().Where(m => m.KindCase == OperateServerMessage.KindOneofCase.Route).Select(m => m.Route)];

        public List<double> Values(int index) => [.. Sent
            .Select(l => JsonNode.Parse(l)!["Axis"]!)
            .Where(a => a["KeyAxisIndex"]!.GetValue<int>() == index)
            .Select(a => a["Value"]!.GetValue<double>())];
    }

    private sealed class Rig : IAsyncDisposable
    {
        public SemaphoreSlim Signal { get; } = new(0);
        public FakeTimeProvider Time { get; } = new();
        public OperateSessions Claims { get; } = new();
        public Channel<string> Positions { get; } = Channel.CreateUnbounded<string>();
        public Channel<string> Status { get; } = Channel.CreateUnbounded<string>();
        public ConcurrentQueue<string> Calls { get; } = new();
        public List<(string Action, string? Reason)> Audit { get; } = [];
        private readonly List<Side> _sides = [];

        public Side Open(OperateOwner owner, bool assistant, bool calls = true)
        {
            var side = new Side(this);
            side.Session = new OperateSession(Bindings, "http://twin",
                (_, _, _) => Task.FromResult<IBowireChannel>(new FakeChannel(side.Sent)),
                s_options, Time, side.Emit, Claims, owner,
                audit: (action, reason) => { lock (Audit) Audit.Add((action, reason)); },
                assistant: assistant);
            if (calls) side.Session.Calls = new RouteCalls(Watch, Invoke);
            _sides.Add(side);
            return side;
        }

        public async Task<Side> Taken(OperateOwner owner, bool assistant, bool calls = true)
        {
            var side = Open(owner, assistant, calls);
            await side.Session.OpenAsync(TestContext.Current.CancellationToken);
            await side.Session.TakeAsync(Reachable);
            return side;
        }

        public IAsyncEnumerable<string> Watch(ControlFeed feed, CancellationToken ct)
            => (feed.Method == "Status" ? Status : Positions).Reader.ReadAllAsync(ct);

        public Task Invoke(string service, string method, string json, CancellationToken ct)
        {
            Calls.Enqueue(method);
            Signal.Release();
            return Task.CompletedTask;
        }

        public Task Position(double metresNorth) => Positions.Writer.WriteAsync(Fix(metresNorth), TestContext.Current.CancellationToken).AsTask();

        public async Task Until(Func<bool> done)
        {
            var ct = TestContext.Current.CancellationToken;
            while (!done())
            {
                if (!await Signal.WaitAsync(TimeSpan.FromSeconds(10), ct))
                    Assert.Fail("Nothing more happened, and what the test waits for did not come.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            Positions.Writer.TryComplete();
            Status.Writer.TryComplete();
            foreach (var side in _sides) await side.Session.DisposeAsync();
            Signal.Dispose();
        }
    }

    private static Task<BowireReachability> Reachable() => Task.FromResult(new BowireReachability(BowireReachabilityState.Reachable, "", []));

    private static bool Has(Side side, OperateServerMessage.KindOneofCase kind) => side.Emitted().Any(m => m.KindCase == kind);

    [Fact]
    public async Task Take_OnATargetTheSameUsersAssistantHolds_TakesAtOnce_WithoutAnAdministrator()
    {
        await using var rig = new Rig();
        var assistant = await rig.Taken(Bob, assistant: true);
        await assistant.Session.InputAsync("forward", 0.5);

        var panel = await rig.Taken(Bob, assistant: false);

        Assert.True(Has(panel, OperateServerMessage.KindOneofCase.Taken));
        Assert.False(Has(panel, OperateServerMessage.KindOneofCase.TakeRefused));
        Assert.True(panel.Session.InControl);
        Assert.False(assistant.Session.InControl);
        var neutralised = assistant.Emitted().Single(m => m.KindCase == OperateServerMessage.KindOneofCase.Neutralised).Neutralised;
        Assert.Equal(("taken_over", "Bob"), (neutralised.Cause, neutralised.By));
        Assert.Equal("Bob", assistant.Session.TakenOverBy);
        Assert.Equal([0.5, 0], assistant.Values(1));
        Assert.Contains(rig.Audit, a => a.Action == "control.taken_over" && a.Reason == "from the assistant of Bob");
    }

    [Fact]
    public async Task Take_OnATargetAnotherUsersAssistantHolds_IsRefusedAsHeld()
    {
        await using var rig = new Rig();
        var assistant = await rig.Taken(Bob, assistant: true);

        var panel = await rig.Taken(Carol, assistant: false);

        var refused = panel.Emitted().Single(m => m.KindCase == OperateServerMessage.KindOneofCase.TakeRefused).TakeRefused;
        Assert.True(refused.Held);
        Assert.True(assistant.Session.InControl);
    }

    [Fact]
    public async Task Take_OnATargetAnotherPanelOfTheSameUserHolds_IsStillRefused()
    {
        await using var rig = new Rig();
        var tab = await rig.Taken(Bob, assistant: false);

        var other = await rig.Taken(Bob, assistant: false);

        Assert.True(Has(other, OperateServerMessage.KindOneofCase.TakeRefused));
        Assert.True(tab.Session.InControl);
    }

    [Fact]
    public async Task TheAssistant_TakingAgainAfterThePersonTookOver_IsRefused_SayingSo()
    {
        await using var rig = new Rig();
        var assistant = await rig.Taken(Bob, assistant: true);
        _ = await rig.Taken(Bob, assistant: false);

        await assistant.Session.TakeAsync(Reachable);

        var refused = assistant.Emitted().Single(m => m.KindCase == OperateServerMessage.KindOneofCase.TakeRefused).TakeRefused;
        Assert.Contains("took over from you", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheAssistant_FlyingAfterThePersonTookOver_IsRefused_NamingWhoTookOver()
    {
        await using var rig = new Rig();
        var assistant = await rig.Taken(Bob, assistant: true);
        _ = await rig.Taken(Bob, assistant: false);

        assistant.Session.Fly(Route(), rig.Watch, rig.Invoke);

        var refused = assistant.Routes().Single(r => r.State == "refused");
        Assert.Contains("Bob took over control", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFlownRoute_PassesToThePanel_AndFliesOnFromItsActiveWaypoint()
    {
        await using var rig = new Rig();
        var assistant = await rig.Taken(Bob, assistant: true);
        assistant.Session.Fly(Route(), rig.Watch, rig.Invoke);
        await rig.Position(0);
        await rig.Position(100);                                // the first waypoint is reached
        await rig.Until(() => assistant.Routes().Any(r => r.State == "flying" && r.Active == 1));

        var panel = await rig.Taken(Bob, assistant: false);

        await rig.Until(() => panel.Routes().Any(r => r.State == "flying"));
        var handed = panel.Routes().First();
        Assert.Equal(("map", "flying", 1), (handed.Element, handed.State, handed.Active));
        Assert.Contains(assistant.Routes(), r => r.State == "stopped" && r.Reason == "taken_over");

        // The panel's session guides from here: its own channel gets the values.
        await rig.Position(110);
        await rig.Until(() => panel.Values(1).Count > 0);
        Assert.True(panel.Values(1)[^1] > 0, "flies on towards the second waypoint");
        await rig.Position(200);
        await rig.Until(() => panel.Routes().Any(r => r.Active == 2));
    }

    [Fact]
    public async Task APausedRoute_PassesToThePanel_Paused()
    {
        await using var rig = new Rig();
        var assistant = await rig.Taken(Bob, assistant: true);
        assistant.Session.Fly(Route(), rig.Watch, rig.Invoke);
        await rig.Position(0);
        await rig.Until(() => assistant.Routes().Any(r => r.State == "flying"));
        await assistant.Session.PauseAsync();

        var panel = await rig.Taken(Bob, assistant: false);

        await rig.Until(() => panel.Routes().Any(r => r.State == "paused"));
        Assert.Equal(0, panel.Routes().Last().Active);
    }

    [Fact]
    public async Task AMissionTheTargetFlies_PassesToThePanel_WithoutAnAbort()
    {
        await using var rig = new Rig();
        var assistant = await rig.Taken(Bob, assistant: true);
        var fly = new OperateFly { Element = "map", Mission = Mission() };
        fly.Waypoints.AddRange([North(100), North(200)]);
        assistant.Session.Fly(fly, rig.Watch, rig.Invoke);
        await rig.Until(() => rig.Calls.Contains("Perform"));
        await rig.Status.Writer.WriteAsync("""{"Status":{"Index":1,"State":"Running"}}""", TestContext.Current.CancellationToken);
        await rig.Until(() => assistant.Routes().Any(r => r.Active == 1));

        var panel = await rig.Taken(Bob, assistant: false);

        await rig.Until(() => panel.Routes().Any(r => r.State == "flying"));
        Assert.Equal(1, panel.Routes().First().Active);
        Assert.DoesNotContain("Abort", rig.Calls);
        Assert.Contains(assistant.Routes(), r => r.State == "stopped" && r.Reason == "taken_over");

        // The panel follows the mission's status from here, and ending it there aborts it.
        await rig.Status.Writer.WriteAsync("""{"Status":{"Index":1,"State":"Completed"}}""", TestContext.Current.CancellationToken);
        await rig.Until(() => panel.Routes().Any(r => r.State == "done"));
        Assert.DoesNotContain("Abort", rig.Calls);
    }

    [Fact]
    public async Task AHandedOverRoute_WithoutCallsToFlyIt_EndsAsTakenOver()
    {
        await using var rig = new Rig();
        var assistant = await rig.Taken(Bob, assistant: true);
        assistant.Session.Fly(Route(), rig.Watch, rig.Invoke);
        await rig.Position(0);
        await rig.Until(() => assistant.Routes().Any(r => r.State == "flying"));

        var panel = await rig.Taken(Bob, assistant: false, calls: false);

        var route = Assert.Single(panel.Routes());
        Assert.Equal(("stopped", "taken_over"), (route.State, route.Reason));
    }

    [Fact]
    public async Task Describe_ShowsTheAssistantsRouteAndValues_ToItsOwnUserOnly()
    {
        await using var rig = new Rig();
        var assistant = await rig.Taken(Bob, assistant: true);
        await assistant.Session.InputAsync("yaw", -0.25);
        assistant.Session.Fly(Route(), rig.Watch, rig.Invoke);
        await rig.Position(0);
        await rig.Until(() => assistant.Routes().Any(r => r.State == "flying"));

        var own = assistant.Session.Describe("bob");
        var other = assistant.Session.Describe("carol");

        Assert.True(own.SameUser);
        Assert.True(own.Assistant);
        Assert.Equal(("map", "flying"), (own.Route.Element, own.Route.State));
        Assert.Equal(3, own.Waypoints.Count);
        Assert.Contains(own.Values, v => v.BindingId == "yaw" && v.Input == "right.x");
        Assert.Equal(new ControlOperator { SessionId = assistant.Session.Id }, other);
    }

    [Fact]
    public async Task Describe_OfAPanelsSession_SaysNothingOfAnAssistant()
    {
        await using var rig = new Rig();
        var panel = await rig.Taken(Bob, assistant: false);
        await panel.Session.InputAsync("yaw", -0.25);

        var own = panel.Session.Describe("bob");

        Assert.Equal(new ControlOperator { SessionId = panel.Session.Id, SameUser = true }, own);
    }

    [Fact]
    public async Task TheAssistantsValues_WakeTheWatchesOfItsTarget()
    {
        await using var rig = new Rig();
        var assistant = await rig.Taken(Bob, assistant: true);
        var (_, changed) = rig.Claims.Operators("http://twin");

        await assistant.Session.InputAsync("yaw", 0.5);

        Assert.True(changed.IsCompleted);
    }
}
