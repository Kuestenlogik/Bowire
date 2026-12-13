// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.Extensions.Time.Testing;

namespace Kuestenlogik.Bowire.Tests.Control;

/// <summary>
/// #1208 — where the target flies a route itself, the operation session hands it
/// over as a mission: it stores the route, performs it, follows its status and
/// aborts it. Every method and shape comes from the element's mission; the
/// target here is a recorder whose status the test writes.
/// </summary>
public sealed class OperateMissionTests
{
    private static readonly ControlOptions s_options = new(DeadManMs: 400, HeartbeatMs: 80, SendIntervalMs: 50);

    private static readonly BowireControlBinding[] Bindings =
    [
        new("forward", "left.y", "HidJoystick", "ReportAxis", """{"Axis":{"KeyAxisIndex":1,"Value":0}}""", "Axis.Value",
            -1, 1, 0, DeadMan: true, "Axis.KeyAxisIndex"),
    ];

    private static ControlMission Mission() => new()
    {
        Store = new ControlMissionCall { Service = "Mission", Method = "Store", Template = """{"Mission":{"Id":7,"Points":[]}}""" },
        WaypointsPath = "Mission.Points",
        WaypointTemplate = """{"Position":{"Lat":0,"Lon":0,"Alt":0},"Hold":2}""",
        LatitudePath = "Position.Lat",
        LongitudePath = "Position.Lon",
        AltitudePath = "Position.Alt",
        Perform = new ControlMissionCall { Service = "Mission", Method = "Perform", Template = """{"Id":7}""" },
        Abort = new ControlMissionCall { Service = "Mission", Method = "Abort", Template = """{"Id":7}""" },
        Status = new ControlFeed { Service = "Mission", Method = "Status", Request = "{}", ValuePath = "Status.Index" },
        StatePath = "Status.State",
        DoneStates = { "Completed" },
        StoppedStates = { "Aborted", "Failed" },
    };

    private static OperateFly Route(ControlMission? mission = null)
    {
        var fly = new OperateFly { Element = "map", Mission = mission ?? Mission() };
        fly.Waypoints.Add(new ControlWaypoint { Latitude = 47.05, Longitude = 8.31 });
        fly.Waypoints.Add(new ControlWaypoint { Latitude = 47.06, Longitude = 8.32, Altitude = 150 });
        return fly;
    }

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

    private sealed class Rig : IAsyncDisposable
    {
        private readonly List<OperateServerMessage> _emitted = [];
        private readonly SemaphoreSlim _signal = new(0);

        public ConcurrentQueue<string> Axis { get; } = new();
        public ConcurrentQueue<(string Method, string Json)> Calls { get; } = new();
        public FakeTimeProvider Time { get; } = new();
        public Channel<string> Status { get; } = Channel.CreateUnbounded<string>();
        public Func<string, Exception?> Refuse { get; set; } = _ => null;
        public OperateSession Session { get; }

        public Rig()
        {
            Session = new OperateSession(Bindings, "http://target",
                (_, _, _) => Task.FromResult<IBowireChannel>(new FakeChannel(Axis)),
                s_options, Time, m =>
                {
                    lock (_emitted) _emitted.Add(m);
                    _signal.Release();
                });
        }

        public async Task Start(bool takeControl = true)
        {
            await Session.OpenAsync(TestContext.Current.CancellationToken);
            if (takeControl) Session.TakeControl();
        }

        public void Fly(OperateFly fly) => Session.Fly(fly, (_, ct) => Status.Reader.ReadAllAsync(ct), Invoke);

        public Task Abort(OperateAbort? abort = null) => Session.AbortAsync(abort ?? new OperateAbort(), Invoke);

        private Task Invoke(string service, string method, string json, CancellationToken ct)
        {
            Calls.Enqueue((method, json));
            _signal.Release();
            return Refuse(method) is { } refused ? Task.FromException(refused) : Task.CompletedTask;
        }

        public Task Says(string status) => Status.Writer.WriteAsync(status, TestContext.Current.CancellationToken).AsTask();

        public List<string> Methods() => [.. Calls.Select(c => c.Method)];

        public List<OperateRoute> Routes()
        {
            lock (_emitted) return [.. _emitted.Where(m => m.KindCase == OperateServerMessage.KindOneofCase.Route).Select(m => m.Route)];
        }

        public async Task Until(Func<Rig, bool> done)
        {
            var ct = TestContext.Current.CancellationToken;
            while (!done(this))
            {
                if (!await _signal.WaitAsync(TimeSpan.FromSeconds(10), ct))
                    Assert.Fail("The session did nothing more, and what the test waits for did not come.");
            }
        }

        public Task UntilState(string state) => Until(r => r.Routes().Any(x => x.State == state));

        public async ValueTask DisposeAsync()
        {
            Status.Writer.TryComplete();
            await Session.DisposeAsync();
            _signal.Dispose();
        }
    }

    [Fact]
    public async Task Fly_StoresTheRouteAsAMission_ThenPerformsIt()
    {
        await using var rig = new Rig();
        await rig.Start();

        rig.Fly(Route());

        await rig.Until(r => r.Methods().Count == 2);
        Assert.Equal(["Store", "Perform"], rig.Methods());
        var stored = JsonNode.Parse(rig.Calls.First().Json)!;
        Assert.Equal(7, stored["Mission"]!["Id"]!.GetValue<int>());
        var points = stored["Mission"]!["Points"]!.AsArray();
        Assert.Equal([47.05, 47.06], points.Select(p => p!["Position"]!["Lat"]!.GetValue<double>()));
        Assert.Equal(150, points[1]!["Position"]!["Alt"]!.GetValue<double>());
        Assert.Equal(2, points[0]!["Hold"]!.GetValue<int>());
        Assert.Empty(rig.Axis);
    }

    [Fact]
    public async Task TheStatus_ReportsTheActiveWaypoint_AndDone()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route());
        await rig.Until(r => r.Methods().Count == 2);

        await rig.Says("""{"Status":{"Index":1,"State":"Running"}}""");
        await rig.Until(r => r.Routes().Any(x => x.State == "flying" && x.Active == 1));
        await rig.Says("""{"Status":{"Index":1,"State":"Completed"}}""");

        await rig.UntilState("done");
    }

    [Fact]
    public async Task AStoppedState_EndsTheRouteAsStopped_WithTheTargetsState()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route());
        await rig.Until(r => r.Methods().Count == 2);

        await rig.Says("""{"Status":{"Index":0,"State":"Failed"}}""");

        await rig.Until(r => r.Routes().Any(x => x.State == "stopped" && x.Reason == "Failed"));
    }

    [Fact]
    public async Task Abort_CallsTheMissionsAbort()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route());
        await rig.Until(r => r.Methods().Count == 2);

        await rig.Abort();

        await rig.Until(r => r.Methods().Contains("Abort") && r.Routes().Any(x => x.State == "stopped" && x.Reason == "abort"));
    }

    [Fact]
    public async Task TheDeadMan_AbortsTheMission()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route());
        await rig.Until(r => r.Methods().Count == 2);

        rig.Time.Advance(TimeSpan.FromMilliseconds(s_options.DeadManMs));

        await rig.Until(r => r.Methods().Contains("Abort") && r.Routes().Any(x => x.State == "stopped" && x.Reason == "dead_man"));
    }

    [Fact]
    public async Task AStoreTheTargetRefuses_IsRefusedWithItsMessage_AndNothingIsPerformed()
    {
        await using var rig = new Rig { Refuse = m => m == "Store" ? new BowireInvocationException(BowireInvocationFailure.UpstreamError, "no space for 2 points") : null };
        await rig.Start();

        rig.Fly(Route());

        await rig.Until(r => r.Routes().Any(x => x.State == "refused"));
        Assert.Contains("no space for 2 points", rig.Routes().Single(x => x.State == "refused").Reason, StringComparison.Ordinal);
        Assert.Equal(["Store"], rig.Methods());
    }

    [Fact]
    public async Task AMissionWhoseWaypointPathIsNotInTheTemplate_IsRefusedBeforeAnythingIsSent()
    {
        await using var rig = new Rig();
        await rig.Start();
        var mission = Mission();
        mission.WaypointsPath = "Mission.Legs";

        rig.Fly(Route(mission));

        await rig.UntilState("refused");
        Assert.Contains("Mission.Legs", rig.Routes().Single().Reason, StringComparison.Ordinal);
        Assert.Empty(rig.Calls);
    }

    // #1210 — a device that flies its mission on when the ground link goes
    // says so in the preset: then only an explicit abort stops it.
    private static ControlMission Autonomous()
    {
        var m = Mission();
        m.ContinuesWithoutOperator = true;
        return m;
    }

    [Fact]
    public async Task AMissionThatContinuesWithoutTheOperation_IsNotAbortedByTheDeadMan_AndGoesAutonomous()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route(Autonomous()));
        await rig.Until(r => r.Methods().Count == 2);

        rig.Time.Advance(TimeSpan.FromMilliseconds(s_options.DeadManMs));

        await rig.Until(r => r.Routes().Any(x => x.State == "autonomous" && x.Reason == "dead_man"));
        Assert.DoesNotContain("Abort", rig.Methods());
    }

    [Fact]
    public async Task AMissionThatContinuesWithoutTheOperation_IsNotAbortedWhenTheOperationCloses()
    {
        var rig = new Rig();
        await rig.Start();
        rig.Fly(Route(Autonomous()));
        await rig.Until(r => r.Methods().Count == 2);

        await rig.DisposeAsync();

        Assert.DoesNotContain("Abort", rig.Methods());
    }

    [Fact]
    public async Task AMissionThatContinuesWithoutTheOperation_IsStillAbortedOnAbort()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route(Autonomous()));
        await rig.Until(r => r.Methods().Count == 2);

        await rig.Abort();

        await rig.Until(r => r.Methods().Contains("Abort") && r.Routes().Any(x => x.State == "stopped" && x.Reason == "abort"));
    }

    // #1214 — a mission the device flies on its own is aborted from an operation in
    // control: the operation's abort names the element and its mission.
    private static OperateAbort AbortOf(ControlMission mission) => new() { Element = "map", Mission = mission };

    [Fact]
    public async Task AnAutonomousMission_IsAbortedOverTheOperation_InControl()
    {
        await using var rig = new Rig();
        await rig.Start();

        await rig.Abort(AbortOf(Autonomous()));

        Assert.Equal([("Abort", """{"Id":7}""")], rig.Calls);
        var route = Assert.Single(rig.Routes());
        Assert.Equal(("map", "stopped", "abort"), (route.Element, route.State, route.Reason));
        Assert.Empty(rig.Axis);
    }

    [Fact]
    public async Task AnAutonomousMission_RefusingItsAbort_FliesOn_AndSaysWhy()
    {
        await using var rig = new Rig { Refuse = m => m == "Abort" ? new BowireInvocationException(BowireInvocationFailure.UpstreamError, "mission is landing") : null };
        await rig.Start();

        await rig.Abort(AbortOf(Autonomous()));

        var route = Assert.Single(rig.Routes());
        Assert.Equal("autonomous", route.State);
        Assert.Contains("mission is landing", route.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAutonomousMission_IsNotAborted_WithoutControl()
    {
        await using var rig = new Rig();
        await rig.Start(takeControl: false);

        await rig.Abort(AbortOf(Autonomous()));

        Assert.Empty(rig.Calls);
        var route = Assert.Single(rig.Routes());
        Assert.Equal(("autonomous", "take control first"), (route.State, route.Reason));
    }

    [Fact]
    public async Task AnAutonomousMission_WithoutAnAbortCall_IsRefused_AndCallsNothing()
    {
        await using var rig = new Rig();
        await rig.Start();
        var mission = Autonomous();
        mission.Abort = new ControlMissionCall { Service = "Mission" };

        await rig.Abort(AbortOf(mission));

        Assert.Empty(rig.Calls);
        Assert.Equal("autonomous", Assert.Single(rig.Routes()).State);
    }

    [Fact]
    public async Task AMissionLeftToTheDevice_IsAbortedAfterTakingControlAgain_InTheSameOperation()
    {
        await using var rig = new Rig();
        await rig.Start();
        rig.Fly(Route(Autonomous()));
        await rig.Until(r => r.Methods().Count == 2);
        rig.Time.Advance(TimeSpan.FromMilliseconds(s_options.DeadManMs));
        await rig.Until(r => r.Routes().Any(x => x.State == "autonomous"));

        rig.Session.TakeControl();
        await rig.Abort(AbortOf(Autonomous()));

        Assert.Equal(["Store", "Perform", "Abort"], rig.Methods());
        Assert.Equal(("stopped", "abort"), (rig.Routes()[^1].State, rig.Routes()[^1].Reason));
    }

    [Fact]
    public async Task AnAbortNamingNoMission_WithNothingFlown_CallsNothing()
    {
        await using var rig = new Rig();
        await rig.Start();

        await rig.Abort();

        Assert.Empty(rig.Calls);
        Assert.Empty(rig.Routes());
    }
}
