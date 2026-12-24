// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.Extensions.Time.Testing;

namespace Kuestenlogik.Bowire.Tests.Control;

/// <summary>
/// #1185: an operation session fills each binding's template and sends it, and its
/// dead man sends neutral values when the panel goes quiet. Time is a
/// <see cref="FakeTimeProvider"/>: the tests advance it, nothing waits.
/// </summary>
public sealed class OperateSessionTests
{
    private static readonly ControlOptions s_options = new(DeadManMs: 250, HeartbeatMs: 80, SendIntervalMs: 50);

    private static BowireControlBinding Axis(string id, int index, string input = "stick.x", bool deadMan = true,
        double min = -1, double max = 1, double neutral = 0) => new(
        id, input, "HidJoystick", "ReportAxis",
        $$$"""{"Axis":{"KeyAxisIndex":{{{index}}},"Value":0}}""", "Axis.Value",
        min, max, neutral, deadMan, "Axis.KeyAxisIndex");

    private static BowireControlBinding Zoom() => new(
        "zoom", "slider.1", "Camera", "ConfigZoomLevel", """{"Level":{"Level":0}}""", "Level.Level",
        0, 7, 0, DeadMan: false, TargetKeyPath: null);

    /// <summary>One plugin channel; records what it receives, in order, into the shared log.</summary>
    private sealed class FakeChannel(string method, ConcurrentQueue<string> log, Func<string, Exception?> refuse, bool throwOnDispose = false,
        Func<Task?>? send = null) : IBowireChannel
    {
        private int _sent;
        public string Id => method;
        public bool IsClientStreaming => true;
        public bool IsServerStreaming => false;
        public int SentCount => _sent;
        public bool IsClosed { get; private set; }
        public long ElapsedMs => 0;

        public async Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default)
        {
            if (refuse(jsonMessage) is { } ex) throw ex;
            if (send?.Invoke() is { } wait) await wait;
            Interlocked.Increment(ref _sent);
            log.Enqueue($"{method} {jsonMessage}");
            return true;
        }

        public Task CloseAsync(CancellationToken ct = default)
        {
            IsClosed = true;
            log.Enqueue($"{method} close");
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<string> ReadResponsesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask DisposeAsync()
        {
            log.Enqueue($"{method} dispose");
            if (throwOnDispose) throw new InvalidOperationException("the transport is already gone");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Rig
    {
        public ConcurrentQueue<string> Log { get; } = new();
        public List<OperateServerMessage> Emitted { get; } = [];
        public FakeTimeProvider Time { get; } = new();
        public Func<string, Exception?> Refuse { get; set; } = _ => null;
        public int Opened { get; private set; }
        public string? ThrowOnDispose { get; set; }
        /// <summary>When set, each send waits for the task it returns.</summary>
        public Func<Task>? Send { get; set; }

        /// <summary>#1211: the host's claims, shared by every session of this rig.</summary>
        public OperateSessions Claims { get; init; } = new();

        /// <summary>#1211: what the rig's main session reported to the audit, in order.</summary>
        public List<(string Action, string? Reason)> Audit { get; } = [];

        public OperateSession Session(params BowireControlBinding[] bindings) => new(
            bindings, "http://twin",
            (service, method, _) =>
            {
                Opened++;
                return Task.FromResult<IBowireChannel>(new FakeChannel(method, Log, json => Refuse(json), method == ThrowOnDispose, () => Send?.Invoke()));
            },
            s_options, Time, m => { lock (Emitted) Emitted.Add(m); }, Claims,
            audit: (action, reason) => { lock (Audit) Audit.Add((action, reason)); });

        /// <summary>A session whose messages go to their own list, sharing this rig's claims and log.</summary>
        public (OperateSession Session, List<OperateServerMessage> Emitted) Other(params BowireControlBinding[] bindings)
            => Other(null, bindings);

        public (OperateSession Session, List<OperateServerMessage> Emitted) Other(OperateOwner? owner, params BowireControlBinding[] bindings)
        {
            var emitted = new List<OperateServerMessage>();
            var session = new OperateSession(bindings, "http://twin",
                (service, method, _) => Task.FromResult<IBowireChannel>(new FakeChannel(method, Log, json => Refuse(json))),
                s_options, Time, m => { lock (emitted) emitted.Add(m); }, Claims, owner);
            return (session, emitted);
        }

        /// <summary>The values sent to one axis, in order.</summary>
        public List<double> Values(int index) => [.. Log
            .Where(l => l.StartsWith("ReportAxis {", StringComparison.Ordinal))
            .Select(l => JsonNode.Parse(l["ReportAxis ".Length..])!["Axis"]!)
            .Where(a => a["KeyAxisIndex"]!.GetValue<int>() == index)
            .Select(a => a["Value"]!.GetValue<double>())];

        public List<string> Causes()
        {
            lock (Emitted) return [.. Emitted.Where(m => m.KindCase == OperateServerMessage.KindOneofCase.Neutralised).Select(m => m.Neutralised.Cause)];
        }

        public List<OperateRejected> Rejections()
        {
            lock (Emitted) return [.. Emitted.Where(m => m.KindCase == OperateServerMessage.KindOneofCase.Rejected).Select(m => m.Rejected)];
        }
    }

    // #1214: no neutral values on take, which a device could read as the
    // operator taking over the mission it flies on its own.
    [Fact]
    public async Task TakeControl_SendsNothing_UntilAnInputMoves()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0), Zoom());
        await session.OpenAsync(TestContext.Current.CancellationToken);

        session.TakeControl();
        session.Heartbeat();
        rig.Time.Advance(TimeSpan.FromMilliseconds(s_options.DeadManMs - 1));

        Assert.DoesNotContain(rig.Log, l => !l.EndsWith(" close", StringComparison.Ordinal) && !l.EndsWith(" dispose", StringComparison.Ordinal));
        await session.InputAsync("roll", 0.5);
        Assert.Equal([0.5], rig.Values(0));
    }

    private static Func<Task<BowireReachability>> Says(BowireReachabilityState state, string reason = "")
        => () => Task.FromResult(new BowireReachability(state, reason, []));

    private static List<OperateServerMessage.KindOneofCase> Kinds(Rig rig)
    {
        lock (rig.Emitted) return [.. rig.Emitted.Select(m => m.KindCase)];
    }

    // #1215: a target that is not there is not taken; nothing is sent to it.
    [Fact]
    public async Task Take_TheTargetUnreachable_IsRefusedWithTheReason_AndSendsNothing()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);

        await session.TakeAsync(Says(BowireReachabilityState.Unreachable, "twin not on DDS domain 2"));
        await session.InputAsync("roll", 0.5);

        OperateServerMessage refused;
        lock (rig.Emitted) refused = Assert.Single(rig.Emitted, m => m.KindCase == OperateServerMessage.KindOneofCase.TakeRefused);
        Assert.Equal("twin not on DDS domain 2", refused.TakeRefused.Reason);
        Assert.DoesNotContain(OperateServerMessage.KindOneofCase.Taken, Kinds(rig));
        Assert.Empty(rig.Values(0));
    }

    // Review: every take is answered, also once Bowire is stopping.
    [Fact]
    public async Task Take_OnceBowireIsStopping_IsRefused_NotLeftUnanswered()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        await session.NeutraliseAsync("shutdown");

        await session.TakeAsync(Says(BowireReachabilityState.Reachable));

        Assert.Contains(OperateServerMessage.KindOneofCase.TakeRefused, Kinds(rig));
        Assert.DoesNotContain(OperateServerMessage.KindOneofCase.Taken, Kinds(rig));
    }

    // #1217: a second take while the first is checked joins it: one check, one answer.
    [Fact]
    public async Task Take_ASecondTakeWhileTheFirstIsChecked_JoinsIt()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        var answer = new TaskCompletionSource<BowireReachability>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;

        var first = session.TakeAsync(() => { checks++; return answer.Task; });
        var second = session.TakeAsync(Says(BowireReachabilityState.Unreachable, "would refuse"));
        answer.SetResult(new BowireReachability(BowireReachabilityState.Reachable, "", []));
        await Task.WhenAll(first, second);

        Assert.Equal(1, checks);
        Assert.Equal([OperateServerMessage.KindOneofCase.Taken], Kinds(rig));
    }

    // #1217: a check that comes back while the session closes takes nothing
    // (no watchdog on a closed session) and answers nothing.
    [Fact]
    public async Task Take_ACheckThatReturnsWhileTheSessionCloses_TakesNothing()
    {
        var rig = new Rig();
        var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Send = () => { sending.TrySetResult(); return sent.Task; };
        var input = session.InputAsync("roll", 0.5);
        await sending.Task;                                        // a value is in flight: closing waits for it
        var answer = new TaskCompletionSource<BowireReachability>(TaskCreationOptions.RunContinuationsAsynchronously);
        var take = session.TakeAsync(() => answer.Task);

        var dispose = session.DisposeAsync().AsTask();
        answer.SetResult(new BowireReachability(BowireReachabilityState.Reachable, "", []));
        await take;
        rig.Send = null;
        sent.SetResult();
        await Task.WhenAll(input, dispose);

        Assert.DoesNotContain(OperateServerMessage.KindOneofCase.Taken, Kinds(rig));
        Assert.DoesNotContain(OperateServerMessage.KindOneofCase.TakeRefused, Kinds(rig));
    }

    [Theory]
    [InlineData(BowireReachabilityState.Reachable)]
    [InlineData(BowireReachabilityState.Unknown)]
    public async Task Take_TheTargetReachableOrUnknown_IsTaken(BowireReachabilityState state)
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);

        await session.TakeAsync(Says(state));
        await session.InputAsync("roll", 0.5);

        Assert.Contains(OperateServerMessage.KindOneofCase.Taken, Kinds(rig));
        Assert.Equal([0.5], rig.Values(0));
    }

    [Fact]
    public async Task FollowReachability_EmitsEachChange_AndAnEndedStreamChangesNothing()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        await session.TakeAsync(Says(BowireReachabilityState.Reachable));

        BowireReachability[] changes =
        [
            new(BowireReachabilityState.Unreachable, "lease expired", []),
            new(BowireReachabilityState.Reachable, "", []),
        ];
        await session.FollowReachabilityAsync(changes.ToAsyncEnumerable(), TestContext.Current.CancellationToken);
        await session.InputAsync("roll", 0.25);

        List<string> targets;
        lock (rig.Emitted) targets = [.. rig.Emitted.Where(m => m.KindCase == OperateServerMessage.KindOneofCase.Reachability).Select(m => m.Reachability.Target)];
        Assert.Equal(["unreachable", "reachable"], targets);
        Assert.Equal([0.25], rig.Values(0));
    }

    [Fact]
    public async Task Input_IsClampedToTheBindingsRange()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();

        await session.InputAsync("roll", 3);
        await session.InputAsync("roll", -0.25);

        Assert.Equal([1, -0.25], rig.Values(0));
    }

    [Fact]
    public async Task Open_OpensOneChannelPerMethod()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0), Axis("pitch", 1, "stick.y"), Zoom());

        await session.OpenAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, rig.Opened);
    }

    [Fact]
    public async Task Input_NaN_IsRejectedForThatBindingOnly()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0), Axis("pitch", 1, "stick.y"));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();

        await session.InputAsync("roll", double.NaN);
        await session.InputAsync("pitch", 0.5);

        var rejected = Assert.Single(rig.Rejections());
        Assert.Equal("roll", rejected.BindingId);
        Assert.Equal("INVALID_INPUT", rejected.Code);
        Assert.Empty(rig.Values(0));
        Assert.Equal([0.5], rig.Values(1));
    }

    [Fact]
    public async Task Input_ForAnUnknownBinding_IsRejected()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();

        await session.InputAsync("yaw", 0.5);

        Assert.Equal("yaw", Assert.Single(rig.Rejections()).BindingId);
    }

    [Fact]
    public async Task Open_ABindingWithMinAboveMax_IsInvalidInputNamingTheBinding()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0), Axis("pitch", 1, min: 1, max: 0, neutral: 0.5));

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(() => session.OpenAsync(TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.InvalidInput, ex.Failure);
        Assert.Contains("pitch", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, rig.Opened);
    }

    // #1201: a button that sends a fixed command (turn the gimbal forward)
    // sends the same value on press and release.
    [Fact]
    public async Task ABindingWithMinEqualToMax_SendsThatOneValue()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("forward", 0, min: 0, max: 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();

        await session.InputAsync("forward", 0);

        Assert.Equal([0.0], rig.Values(0));
    }

    [Fact]
    public async Task Open_ABindingWhosePathIsNotInTheTemplate_IsInvalidInputNamingTheBinding()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0) with { ValuePath = "Axis.Valeu" });

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(() => session.OpenAsync(TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.InvalidInput, ex.Failure);
        Assert.Contains("roll", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BeforeArm_InputIsNotSent()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);

        await session.InputAsync("roll", 0.5);

        Assert.Empty(rig.Values(0));
    }

    [Fact]
    public async Task NoHeartbeatForDeadManMs_SendsNeutralOnEveryDeadManBinding_AndNotOnTheSlider()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0), Axis("pitch", 1, "stick.y"), Zoom());
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();
        await session.InputAsync("roll", 0.8);
        await session.InputAsync("zoom", 5);

        rig.Time.Advance(TimeSpan.FromMilliseconds(249));
        Assert.Empty(rig.Causes());
        rig.Time.Advance(TimeSpan.FromMilliseconds(2));
        await session.Idle();

        Assert.Equal(["dead_man"], rig.Causes());
        Assert.Equal([0.8, 0], rig.Values(0));
        Assert.Equal([0], rig.Values(1));
        Assert.Single(rig.Log, l => l.StartsWith("ConfigZoomLevel {", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AfterTheDeadMan_InputIsIgnoredUntilControlIsTakenAgain()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();
        rig.Time.Advance(TimeSpan.FromMilliseconds(251));
        await session.Idle();

        // The tab comes back from the background with the stick still held.
        session.Heartbeat();
        await session.InputAsync("roll", 0.9);
        Assert.Equal([0], rig.Values(0));

        session.TakeControl();
        await session.InputAsync("roll", 0.9);
        Assert.Equal([0, 0.9], rig.Values(0));
    }

    [Fact]
    public async Task Heartbeats_KeepControl()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();

        for (var i = 0; i < 10; i++)
        {
            rig.Time.Advance(TimeSpan.FromMilliseconds(80));
            session.Heartbeat();
        }
        await session.InputAsync("roll", 0.4);

        Assert.Empty(rig.Causes());
        Assert.Equal([0.4], rig.Values(0));
    }

    [Fact]
    public async Task Release_SendsNeutral_AndKeepsControl()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0), Zoom());
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();
        await session.InputAsync("roll", 0.6);

        await session.NeutraliseAsync("release");
        await session.InputAsync("roll", 0.3);

        Assert.Equal(["release"], rig.Causes());
        Assert.Equal([0.6, 0, 0.3], rig.Values(0));
    }

    [Fact]
    public async Task APluginRefusal_IsReportedOnThatBinding_AndTheOthersStillSend()
    {
        var rig = new Rig
        {
            Refuse = json => json.Contains("\"KeyAxisIndex\":0", StringComparison.Ordinal)
                ? new BowireInvocationException(BowireInvocationFailure.Refused, "Sending is off for connection 'twin'.")
                : null,
        };
        await using var session = rig.Session(Axis("roll", 0), Axis("pitch", 1, "stick.y"));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();

        await session.InputAsync("roll", 0.5);
        await session.InputAsync("pitch", 0.5);

        var rejected = Assert.Single(rig.Rejections());
        Assert.Equal(("roll", "REFUSED"), (rejected.BindingId, rejected.Code));
        Assert.Contains("Sending is off", rejected.Message, StringComparison.Ordinal);
        Assert.Equal([0.5], rig.Values(1));
    }

    [Fact]
    public async Task Dispose_SendsNeutralBeforeClosingTheChannels()
    {
        var rig = new Rig();
        var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();
        await session.InputAsync("roll", 0.7);

        await session.DisposeAsync();

        Assert.Equal(["close"], rig.Causes());
        var log = rig.Log.ToList();
        Assert.Equal(["ReportAxis close", "ReportAxis dispose"], log[^2..]);
        Assert.EndsWith("\"Value\":0}}", log[^3], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dispose_AfterTheDeadMan_SendsNoSecondNeutral()
    {
        var rig = new Rig();
        var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();
        rig.Time.Advance(TimeSpan.FromMilliseconds(251));
        await session.Idle();

        await session.DisposeAsync();

        Assert.Equal(["dead_man"], rig.Causes());
        Assert.Equal([0], rig.Values(0));
    }

    [Fact]
    public async Task ANeutralTheTargetRefused_IsSentAgainOnClose_EvenThoughTheDeadManReleasedControl()
    {
        var rig = new Rig();
        var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();
        await session.InputAsync("roll", 0.5);
        var refusedOnce = false;
        rig.Refuse = json =>
        {
            if (refusedOnce || !json.EndsWith("\"Value\":0}}", StringComparison.Ordinal)) return null;
            refusedOnce = true;
            return new InvalidOperationException("the link dropped one message");
        };
        rig.Time.Advance(TimeSpan.FromMilliseconds(251));
        await session.Idle();
        Assert.Equal([0.5], rig.Values(0));

        await session.DisposeAsync();

        Assert.Equal([0.5, 0], rig.Values(0));
    }

    [Fact]
    public async Task Dispose_AChannelThatThrowsOnDispose_StillDisposesTheOthers_AndEndsQuietly()
    {
        var rig = new Rig { ThrowOnDispose = "ReportAxis" };
        var session = rig.Session(Axis("roll", 0), Zoom());
        await session.OpenAsync(TestContext.Current.CancellationToken);

        await session.DisposeAsync();

        Assert.Contains("ConfigZoomLevel dispose", rig.Log);
    }

    [Fact]
    public async Task AfterTheShutdownNeutral_TakingControlSendsNothing()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();
        await session.NeutraliseAsync("shutdown");

        session.TakeControl();
        await session.InputAsync("roll", 0.8);

        Assert.Equal([0], rig.Values(0));
    }

    [Fact]
    public async Task Sessions_AfterStopping_SayTheyAreStopping_SoNoNewOperationStarts()
    {
        var sessions = new OperateSessions();
        await sessions.StoppingAsync(TestContext.Current.CancellationToken);

        Assert.True(sessions.Stopping);
    }

    [Fact]
    public async Task InputOfferedWithoutControl_IsNotSentAfterTakingControlAgain()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0), Axis("pitch", 1, "stick.y"));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();
        rig.Time.Advance(TimeSpan.FromMilliseconds(251));
        await session.Idle();

        await session.InputAsync("roll", 0.8);
        session.TakeControl();
        await session.InputAsync("pitch", 0.1);

        Assert.Equal([0], rig.Values(0));
        Assert.Equal([0, 0.1], rig.Values(1));
    }

    // #1191: a value offered without control is dropped at once, even when the
    // queue is still busy and control is taken again before it gets there.
    [Fact(Timeout = 30_000)]
    public async Task InputOfferedWithoutControl_WhileTheQueueIsBusy_IsNotSentAfterTakingControlAgain()
    {
        var rig = new Rig { Refuse = json => json.Contains("\"KeyAxisIndex\":1", StringComparison.Ordinal) ? new InvalidOperationException("refused") : null };
        await using var session = rig.Session(Axis("roll", 0), Axis("pitch", 1, "stick.y"));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();
        rig.Time.Advance(TimeSpan.FromMilliseconds(251));      // dead man: pitch's neutral is refused, so it stays owed
        await session.Idle();
        rig.Refuse = _ => null;
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Send = () =>
        {
            sending.TrySetResult();
            return blocker.Task;
        };

        var owed = session.ReleaseAsync();                     // the queue sends the owed neutral, and waits
        await sending.Task.WaitAsync(TestContext.Current.CancellationToken);
        var offered = session.InputAsync("roll", 0.8);         // without control
        session.TakeControl();
        blocker.SetResult();
        await owed.WaitAsync(TestContext.Current.CancellationToken);
        await offered.WaitAsync(TestContext.Current.CancellationToken);

        Assert.DoesNotContain(0.8, rig.Values(0));
    }

    // #1191: against a slow target, inputs join the drain that waits instead of
    // queueing one continuation each; the newest value is what goes out.
    [Fact(Timeout = 30_000)]
    public async Task Inputs_WhileTheTargetIsSlow_JoinTheWaitingDrain_AndOnlyTheNewestIsSent()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();
        var blocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Send = () =>
        {
            sending.TrySetResult();
            return blocker.Task;
        };

        var first = session.InputAsync("roll", 0.1);           // being sent, waits for the target
        await sending.Task.WaitAsync(TestContext.Current.CancellationToken);
        var waiting = new List<Task>();
        for (var i = 2; i <= 50; i++) waiting.Add(session.InputAsync("roll", i / 100.0));

        _ = Assert.Single(waiting.Distinct());
        rig.Send = null;
        blocker.SetResult();
        await Task.WhenAll([first, .. waiting]).WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal([0.1, 0.5], rig.Values(0));
    }

    private static List<OperateServerMessage.KindOneofCase> KindsOf(List<OperateServerMessage> emitted)
    {
        lock (emitted) return [.. emitted.Select(m => m.KindCase)];
    }

    // #1211: one operator per target on a host. The claim comes with control, not with opening.
    [Fact]
    public async Task Take_AnAxisAnotherSessionOperates_IsRefused_UntilTheDeadManFreesIt()
    {
        var rig = new Rig();
        await using var first = rig.Session(Axis("roll", 0));
        var (second, emitted) = rig.Other(Axis("roll", 0));
        await using var _ = second;
        await first.OpenAsync(TestContext.Current.CancellationToken);
        await second.OpenAsync(TestContext.Current.CancellationToken);

        await first.TakeAsync(Says(BowireReachabilityState.Reachable));
        await second.TakeAsync(Says(BowireReachabilityState.Reachable));
        OperateServerMessage refused;
        lock (emitted) refused = Assert.Single(emitted, m => m.KindCase == OperateServerMessage.KindOneofCase.TakeRefused);
        Assert.Contains("Another session", refused.TakeRefused.Reason, StringComparison.Ordinal);

        rig.Time.Advance(TimeSpan.FromMilliseconds(251));        // the first panel went quiet
        await first.Idle();
        await second.TakeAsync(Says(BowireReachabilityState.Reachable));

        Assert.Contains(OperateServerMessage.KindOneofCase.Taken, KindsOf(emitted));
    }

    // #1211: an administrator may take over; the holder gets neutral as with the dead man.
    [Fact]
    public async Task TakeOver_ByAnAdministrator_NeutralisesTheHolder_AndTakes()
    {
        var rig = new Rig();
        await using var holder = rig.Session(Axis("roll", 0));
        var (admin, emitted) = rig.Other(new OperateOwner("alice", "Alice", null, IsAdministrator: true), Axis("roll", 0));
        await using var _ = admin;
        await holder.OpenAsync(TestContext.Current.CancellationToken);
        await admin.OpenAsync(TestContext.Current.CancellationToken);
        await holder.TakeAsync(Says(BowireReachabilityState.Reachable));
        await holder.InputAsync("roll", 0.5);

        await admin.TakeAsync(Says(BowireReachabilityState.Reachable), takeOver: true);

        OperateServerMessage neutralised;
        lock (rig.Emitted) neutralised = Assert.Single(rig.Emitted, m => m.KindCase == OperateServerMessage.KindOneofCase.Neutralised);
        Assert.Equal(("taken_over", "Alice"), (neutralised.Neutralised.Cause, neutralised.Neutralised.By));
        Assert.Equal([0.5, 0], rig.Values(0));
        Assert.Equal([OperateServerMessage.KindOneofCase.Taken], KindsOf(emitted));
        Assert.Contains(("control.release", "taken_over"), rig.Audit);
    }

    [Fact]
    public async Task TakeOver_ByAnotherUser_IsRefused_AndTheHolderKeepsControl()
    {
        var rig = new Rig();
        await using var holder = rig.Session(Axis("roll", 0));
        var (other, emitted) = rig.Other(new OperateOwner("carol", "Carol", null, IsAdministrator: false), Axis("roll", 0));
        await using var _ = other;
        await holder.OpenAsync(TestContext.Current.CancellationToken);
        await other.OpenAsync(TestContext.Current.CancellationToken);
        await holder.TakeAsync(Says(BowireReachabilityState.Reachable));

        await other.TakeAsync(Says(BowireReachabilityState.Reachable), takeOver: true);
        await holder.InputAsync("roll", 0.25);

        Assert.Equal([OperateServerMessage.KindOneofCase.TakeRefused], KindsOf(emitted));
        Assert.DoesNotContain(OperateServerMessage.KindOneofCase.Neutralised, Kinds(rig));
        Assert.Equal([0.25], rig.Values(0));
    }

    [Fact]
    public async Task Take_RefusedForAHeldTarget_SaysItIsHeld_SoAnAdministratorCanBeOfferedATakeover()
    {
        var rig = new Rig();
        await using var holder = rig.Session(Axis("roll", 0));
        var (second, emitted) = rig.Other(Axis("roll", 0));
        await using var _ = second;
        await holder.OpenAsync(TestContext.Current.CancellationToken);
        await second.OpenAsync(TestContext.Current.CancellationToken);
        await holder.TakeAsync(Says(BowireReachabilityState.Reachable));
        await second.TakeAsync(Says(BowireReachabilityState.Unreachable, "gone"));
        await holder.NeutraliseAsync("dead_man");
        await holder.TakeAsync(Says(BowireReachabilityState.Reachable));

        await second.TakeAsync(Says(BowireReachabilityState.Reachable));

        List<bool> held;
        lock (emitted) held = [.. emitted.Where(m => m.KindCase == OperateServerMessage.KindOneofCase.TakeRefused).Select(m => m.TakeRefused.Held)];
        Assert.Equal([false, true], held);
    }

    [Fact]
    public async Task Take_AfterTheOperatingSessionClosed_IsTaken()
    {
        var rig = new Rig();
        var first = rig.Session(Axis("roll", 0));
        var (second, emitted) = rig.Other(Axis("roll", 0));
        await using var _ = second;
        await first.OpenAsync(TestContext.Current.CancellationToken);
        await second.OpenAsync(TestContext.Current.CancellationToken);
        await first.TakeAsync(Says(BowireReachabilityState.Reachable));

        await first.DisposeAsync();
        await second.TakeAsync(Says(BowireReachabilityState.Reachable));

        Assert.Equal([OperateServerMessage.KindOneofCase.Taken], KindsOf(emitted));
    }

    [Fact]
    public async Task Opening_ClaimsNothing_AndDisjointAxesAreTakenSideBySide()
    {
        var rig = new Rig();
        await using var pilot = rig.Session(Axis("roll", 0));
        var (payload, emitted) = rig.Other(Axis("pan", 4));
        await using var _ = payload;
        var (watcher, _) = rig.Other(Axis("roll", 0));
        await using var __ = watcher;
        await watcher.OpenAsync(TestContext.Current.CancellationToken);  // opened, never taken: no claim
        await pilot.OpenAsync(TestContext.Current.CancellationToken);
        await payload.OpenAsync(TestContext.Current.CancellationToken);

        await pilot.TakeAsync(Says(BowireReachabilityState.Reachable));
        await payload.TakeAsync(Says(BowireReachabilityState.Reachable));

        Assert.Contains(OperateServerMessage.KindOneofCase.Taken, Kinds(rig));
        Assert.Equal([OperateServerMessage.KindOneofCase.Taken], KindsOf(emitted));
    }

    // #1191: a binding without a target key drives every key of its method, so
    // a session on one key of that method is refused while it holds the method.
    [Fact]
    public async Task Take_OfOneKey_WhileAnotherSessionDrivesTheWholeMethod_IsRefusedAsHeld()
    {
        var rig = new Rig();
        await using var holder = rig.Session(Zoom());
        var (second, emitted) = rig.Other(new BowireControlBinding(
            "zoom2", "slider.2", "Camera", "ConfigZoomLevel", """{"Level":{"Level":0,"Camera":2}}""", "Level.Level",
            0, 7, 0, DeadMan: false, TargetKeyPath: "Level.Camera"));
        await using var _ = second;
        await holder.OpenAsync(TestContext.Current.CancellationToken);
        await second.OpenAsync(TestContext.Current.CancellationToken);
        await holder.TakeAsync(Says(BowireReachabilityState.Reachable));

        await second.TakeAsync(Says(BowireReachabilityState.Reachable));

        List<OperateTakeRefused> refused;
        lock (emitted) refused = [.. emitted.Where(m => m.KindCase == OperateServerMessage.KindOneofCase.TakeRefused).Select(m => m.TakeRefused)];
        var refusal = Assert.Single(refused);
        Assert.True(refusal.Held);
    }

    [Fact]
    public async Task Take_UnderTheSharedPolicy_TheSameAxisIsTakenByBoth()
    {
        var rig = new Rig { Claims = new OperateSessions(ControlTakePolicy.Shared) };
        await using var first = rig.Session(Axis("roll", 0));
        var (second, emitted) = rig.Other(Axis("roll", 0));
        await using var _ = second;
        await first.OpenAsync(TestContext.Current.CancellationToken);
        await second.OpenAsync(TestContext.Current.CancellationToken);

        await first.TakeAsync(Says(BowireReachabilityState.Reachable));
        await second.TakeAsync(Says(BowireReachabilityState.Reachable));

        Assert.Equal([OperateServerMessage.KindOneofCase.Taken], KindsOf(emitted));
    }

    // #1211: take, refusal and the end of control go to the audit, with the reason.
    [Fact]
    public async Task Audit_TakeRefusalAndTheEndOfControl_AreReported()
    {
        var rig = new Rig();
        await using var session = rig.Session(Axis("roll", 0));
        await session.OpenAsync(TestContext.Current.CancellationToken);

        await session.TakeAsync(Says(BowireReachabilityState.Unreachable, "twin not on DDS domain 2"));
        await session.TakeAsync(Says(BowireReachabilityState.Reachable));
        await session.ReleaseAsync();                            // neutral, control kept: not the end
        rig.Time.Advance(TimeSpan.FromMilliseconds(251));
        await session.Idle();

        Assert.Equal(
            [("control.take_refused", "twin not on DDS domain 2"), ("control.take", null), ("control.release", "dead_man")],
            rig.Audit);
    }

    [Fact]
    public void Audit_ALine_NamesBothIdentities_TheTarget_TheCockpit_AndTheReason()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bowire-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new Kuestenlogik.Bowire.Auth.BowireAuditLog(dir);
            var audit = new OperateAudit(log, new OperateOwner("bob", "Bob", Actor: "alice", IsAdministrator: true),
                "onboardapi://twin", ["HidJoystick", "Camera"], "Drone, gimbal and zoom");

            audit.Record("control.take_refused", "twin not on DDS domain 2");

            var line = System.Text.Json.JsonDocument.Parse(File.ReadAllLines(log.File).Single()).RootElement;
            Assert.Equal("control.take_refused", line.GetProperty("action").GetString());
            Assert.Equal("alice", line.GetProperty("actor").GetString());
            Assert.Equal("bob", line.GetProperty("actingAs").GetString());
            var detail = line.GetProperty("detail").GetString()!;
            Assert.Contains("onboardapi://twin", detail, StringComparison.Ordinal);
            Assert.Contains("HidJoystick, Camera", detail, StringComparison.Ordinal);
            Assert.Contains("Drone, gimbal and zoom", detail, StringComparison.Ordinal);
            Assert.Contains("twin not on DDS domain 2", detail, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("OnePerTarget", ControlTakePolicy.OnePerTarget)]
    [InlineData("shared", ControlTakePolicy.Shared)]
    [InlineData(null, ControlTakePolicy.OnePerTarget)]
    public void Options_TakePolicy_IsReadByName(string? value, ControlTakePolicy expected)
        => Assert.Equal(expected, ControlOptions.ParseTakePolicy(value));

    [Theory]
    [InlineData("Exclusive")]
    [InlineData("1")]
    public void Options_AnUnknownTakePolicy_IsRefusedNamingTheKeyAndTheValues(string value)
    {
        var ex = Assert.Throws<ArgumentException>(() => ControlOptions.ParseTakePolicy(value));
        Assert.Contains("Bowire:Control:TakePolicy", ex.Message, StringComparison.Ordinal);
        Assert.Contains("OnePerTarget", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Shared", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Options_AHeartbeatNotBelowTheDeadMan_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => new ControlOptions(DeadManMs: 250, HeartbeatMs: 250, SendIntervalMs: 50).Validate());
        new ControlOptions(250, 80, 50).Validate();
    }

    // #1246: a binding with choices sends the text its whole index names,
    // such as the video channel a camera is told to show.
    private static BowireControlBinding Channel(double max = 1) => new(
        "channel", "video.1", "VideoManager", "ConfigVideoChannel", """{"VideoChannelName":""}""", "VideoChannelName",
        0, max, 0, DeadMan: false, TargetKeyPath: null) { Choices = ["Daylight", "Infrared"] };

    [Fact]
    public async Task ABindingWithChoices_SendsTheChoiceTheIndexNames()
    {
        var rig = new Rig();
        await using var session = rig.Session(Channel());
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();

        await session.InputAsync("channel", 1);
        await session.InputAsync("channel", 0.2);

        Assert.Equal(
            ["""ConfigVideoChannel {"VideoChannelName":"Infrared"}""", """ConfigVideoChannel {"VideoChannelName":"Daylight"}"""],
            rig.Log.Where(l => l.StartsWith("ConfigVideoChannel {", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0.5)]
    public async Task Open_ABindingWhoseRangeIsNotWholeIndicesIntoItsChoices_IsInvalidInputNamingTheBinding(double max)
    {
        var rig = new Rig();
        await using var session = rig.Session(Channel(max));

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(() => session.OpenAsync(TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.InvalidInput, ex.Failure);
        Assert.Contains("channel", ex.Message, StringComparison.Ordinal);
        Assert.Contains("choices", ex.Message, StringComparison.Ordinal);
    }

    // #1338: a binding whose choices are the list a feed reports, such as the
    // channels a camera has: the index names an entry of the list last reported.
    private static BowireControlBinding FedChannel(double max = 15) => new(
        "channel", "video.1", "VideoManager", "ConfigVideoChannel", """{"VideoChannelName":""}""", "VideoChannelName",
        0, max, 0, DeadMan: false, TargetKeyPath: null) { ChoicesFeed = "channels" };

    private static readonly ControlFeed s_channelsFeed = new()
    {
        Id = "channels", Element = "video", Value = "channels", Service = "VideoManager", Method = "ReportVideoStatus",
        ValuePath = "Status.AvailableVideoChannels", Match = "KeyId=drone1",
    };

    /// <summary>#1338: a rig session with the channels feed sent along, its reports read from <paramref name="reports"/>.</summary>
    private static OperateSession FedSession(Rig rig, System.Threading.Channels.Channel<string> reports, BowireControlBinding binding) => new(
        [binding], "http://twin",
        (service, method, _) => Task.FromResult<IBowireChannel>(new FakeChannel(method, rig.Log, _ => null)),
        s_options, rig.Time, m => { lock (rig.Emitted) rig.Emitted.Add(m); }, rig.Claims)
    {
        Calls = new RouteCalls((_, ct) => reports.Reader.ReadAllAsync(ct), (_, _, _, _) => Task.CompletedTask),
        Feeds = [s_channelsFeed],
    };

    [Fact]
    public async Task ABindingWithAChoicesFeed_SendsTheEntryOfTheListLastReported()
    {
        var rig = new Rig();
        var reports = System.Threading.Channels.Channel.CreateUnbounded<string>();
        await using var session = FedSession(rig, reports, FedChannel());
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();

        await reports.Writer.WriteAsync("""{"KeyId":"drone2","Status":{"AvailableVideoChannels":["Other"]}}""", TestContext.Current.CancellationToken);
        await reports.Writer.WriteAsync("""{"KeyId":"drone1","Status":{"AvailableVideoChannels":["Daylight","Infrared","NightVision"]}}""", TestContext.Current.CancellationToken);
        await session.ChoicesReported("channel", 3).WaitAsync(TestContext.Current.CancellationToken);
        await session.InputAsync("channel", 2);
        await session.InputAsync("channel", 1);

        Assert.Equal(
            ["""ConfigVideoChannel {"VideoChannelName":"NightVision"}""", """ConfigVideoChannel {"VideoChannelName":"Infrared"}"""],
            rig.Log.Where(l => l.StartsWith("ConfigVideoChannel {", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ABindingWithAChoicesFeed_AnIndexPastTheList_SendsItsLastEntry()
    {
        var rig = new Rig();
        var reports = System.Threading.Channels.Channel.CreateUnbounded<string>();
        await using var session = FedSession(rig, reports, FedChannel());
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();

        await reports.Writer.WriteAsync("""{"KeyId":"drone1","Status":{"AvailableVideoChannels":["Daylight","Infrared"]}}""", TestContext.Current.CancellationToken);
        await session.ChoicesReported("channel", 2).WaitAsync(TestContext.Current.CancellationToken);
        await session.InputAsync("channel", 9);

        Assert.Contains("""ConfigVideoChannel {"VideoChannelName":"Infrared"}""", rig.Log);
    }

    [Fact]
    public async Task ABindingWithAChoicesFeed_AThirdChannelReported_IsSentAboveTheSavedMax()
    {
        // A cockpit saved while the camera had two channels (max 1) still switches to a third one it reports later.
        var rig = new Rig();
        var reports = System.Threading.Channels.Channel.CreateUnbounded<string>();
        await using var session = FedSession(rig, reports, FedChannel(max: 1));
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();

        await reports.Writer.WriteAsync("""{"KeyId":"drone1","Status":{"AvailableVideoChannels":["Daylight","Infrared","NightVision"]}}""", TestContext.Current.CancellationToken);
        await session.ChoicesReported("channel", 3).WaitAsync(TestContext.Current.CancellationToken);
        await session.InputAsync("channel", 2);

        Assert.Contains("""ConfigVideoChannel {"VideoChannelName":"NightVision"}""", rig.Log);
    }

    [Fact]
    public async Task ABindingWithAChoicesFeed_BeforeAnyReport_SendsNothingAndSaysWhy()
    {
        var rig = new Rig();
        await using var session = FedSession(rig, System.Threading.Channels.Channel.CreateUnbounded<string>(), FedChannel());
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();

        await session.InputAsync("channel", 1);

        Assert.DoesNotContain(rig.Log, l => l.StartsWith("ConfigVideoChannel {", StringComparison.Ordinal));
        Assert.Contains(rig.Rejections(), r => r.BindingId == "channel" && r.Message.Contains("no choices yet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ABindingWithFixedChoicesAndAChoicesFeed_SendsTheFixedOnes()
    {
        var rig = new Rig();
        var reports = System.Threading.Channels.Channel.CreateUnbounded<string>();
        await using var session = FedSession(rig, reports, FedChannel(1) with { Choices = ["Daylight", "Infrared"] });
        await session.OpenAsync(TestContext.Current.CancellationToken);
        session.TakeControl();

        await session.InputAsync("channel", 1);

        Assert.Contains("""ConfigVideoChannel {"VideoChannelName":"Infrared"}""", rig.Log);
    }

    [Fact]
    public async Task Open_ABindingWhoseChoicesFeedWasNotSent_IsInvalidInputNamingTheFeed()
    {
        var rig = new Rig();
        await using var session = rig.Session(FedChannel());

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(() => session.OpenAsync(TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.InvalidInput, ex.Failure);
        Assert.Contains("'channels'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Open_ABindingWithAChoicesFeedWhoseRangeIsNotWholeIndices_IsInvalidInput()
    {
        var rig = new Rig();
        await using var session = FedSession(rig, System.Threading.Channels.Channel.CreateUnbounded<string>(), FedChannel(2.5));

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(() => session.OpenAsync(TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.InvalidInput, ex.Failure);
        Assert.Contains("whole indices", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ChoiceLists_ReadEveryEntryAsText_AndNothingFromAValueThatIsNoList()
    {
        Assert.Equal(["Daylight", "2", "true"], ChoiceLists.Of(JsonNode.Parse("""["Daylight",2,true,null]""")));
        Assert.Null(ChoiceLists.Of(JsonNode.Parse("\"Daylight\"")));
        Assert.Null(ChoiceLists.Of(null));
    }
}
