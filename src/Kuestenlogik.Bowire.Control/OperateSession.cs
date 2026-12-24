// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Plugins;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// One control panel driving its bindings (#1185). Input values are clamped,
/// written into each binding's template and sent on one channel per method.
/// The dead man: when no heartbeat arrives for <see cref="ControlOptions.DeadManMs"/>,
/// every dead-man binding gets its neutral value and the session releases control; it
/// sends nothing more until the panel takes control again. Release sends neutral and
/// keeps control; closing sends neutral when in control, then closes the channels.
/// Offering a value never waits for the target: the newest value per binding
/// is kept and sent in order behind the one in flight, so a slow target can
/// neither hold up the panel's heartbeats nor build a backlog of stale values.
/// </summary>
/// <summary>#1241: how a session's route reads its position and calls a mission.</summary>
internal sealed record RouteCalls(
    Func<ControlFeed, CancellationToken, IAsyncEnumerable<string>> Watch,
    Func<string, string, string, CancellationToken, Task> Invoke);

/// <summary>#1241: a route the assistant flew, handed to the person's panel at its active waypoint.</summary>
internal sealed record RouteHandover(OperateFly Fly, int Active, bool Paused);

internal sealed class OperateSession : IAsyncDisposable
{
    private readonly IReadOnlyList<BowireControlBinding> _bindings;
    private readonly Dictionary<string, BowireControlBinding> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Service, string Method), IBowireChannel> _channels = [];
    private readonly Func<string, string, CancellationToken, Task<IBowireChannel>> _openChannel;
    private readonly ControlOptions _options;
    private readonly TimeProvider _time;
    private readonly Action<OperateServerMessage> _emit;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // #1211: the host's claims; null where a session stands alone.
    private readonly OperateSessions? _claims;
    // #1211: take, refusal and the end of control, for the host's audit log.
    private readonly Action<string, string?>? _audit;
    private ITimer? _watchdog;
    private Task _deadMan = Task.CompletedTask;
    private readonly Dictionary<string, double> _pending = new(StringComparer.Ordinal);
    private readonly object _queue = new();
    private Task _tail = Task.CompletedTask;
    // #1191: the drain queued and not started yet, which every new value joins.
    private Task? _drainWaiting;
    private bool _inControl;
    // After the shutdown neutral nothing takes control again.
    private bool _stopped;
    // Dead-man bindings whose neutral the target did not take: owed until it does.
    private readonly HashSet<string> _owed = new(StringComparer.Ordinal);
    private bool _checked;
    // #1207/#1208: every route flown in the session, the current one last; each is disposed with the session.
    private readonly List<IRouteRun> _runs = [];
    private bool _disposed;
    // #1217: set first thing in DisposeAsync; a take that comes back after it takes nothing.
    private volatile bool _closing;
    // #1217: the take being checked; a second take joins it.
    private Task? _taking;
    private readonly object _takeLock = new();
    private long _sequence;
    // #1224: false for a server-held session, whose holds and idle close stand in for the heartbeat.
    private readonly bool _watchHeartbeat;

    public OperateSession(
        IReadOnlyList<BowireControlBinding> bindings,
        string serverUrl,
        Func<string, string, CancellationToken, Task<IBowireChannel>> openChannel,
        ControlOptions options,
        TimeProvider time,
        Action<OperateServerMessage> emit,
        OperateSessions? claims = null,
        OperateOwner? owner = null,
        Action<string, string?>? audit = null,
        bool watchHeartbeat = true,
        bool assistant = false)
    {
        _watchHeartbeat = watchHeartbeat;
        IsAssistant = assistant;
        _bindings = bindings;
        _claims = claims;
        Owner = owner ?? OperateOwner.Local;
        _audit = audit;
        ServerUrl = serverUrl;
        _openChannel = openChannel;
        _options = options;
        _time = time;
        _emit = message =>
        {
            // #1241: what the panel shows of an assistant's session.
            if (message.KindCase == OperateServerMessage.KindOneofCase.Route)
            {
                lock (_shown) _lastRoute = message.Route.Clone();
                Shown();
            }
            emit(message);
        };
    }

    /// <summary>#1241: opened by the workbench assistant for the person chatting.</summary>
    public bool IsAssistant { get; }

    /// <summary>
    /// #1241: how a route this session flies reads its position and calls a
    /// mission, so that one handed over from the assistant flies on here.
    /// Null where nobody set them: a handed-over route then ends.
    /// </summary>
    internal RouteCalls? Calls { get; set; }

    /// <summary>
    /// #1338: the feeds the bindings' choices feeds name, sent with the open.
    /// A binding with a choices feed sends from the list its feed last
    /// reported; opening reads each of them through <see cref="Calls"/>.
    /// </summary>
    internal IReadOnlyList<ControlFeed> Feeds { get; init; } = [];

    // #1338: the lists the choices feeds last reported, and the reading of them, which ends with the session.
    private readonly ChoiceLists _choiceLists = new();
    private readonly CancellationTokenSource _choicesRead = new();

    /// <summary>#1241: who took control over from this session, while it is not in control.</summary>
    public string? TakenOverBy => _inControl ? null : _takenOverBy;

    private string? _takenOverBy;
    private readonly object _shown = new();
    private OperateRoute? _lastRoute;
    private OperateFly? _lastFly;
    private readonly Dictionary<string, double> _sent = new(StringComparer.Ordinal);
    private RouteHandover? _handover;

    // #1241: an assistant's route or values changed: the panels watching hear of it.
    private void Shown()
    {
        if (IsAssistant && _inControl) _claims?.Touched();
    }

    /// <summary>
    /// #1241: this session as a watch by <paramref name="watcher"/> sees it.
    /// The assistant's route, waypoints and values go only to its own user.
    /// </summary>
    internal ControlOperator Describe(string watcher)
    {
        var op = new ControlOperator { SessionId = Id, SameUser = Owner.Subject == watcher };
        if (!op.SameUser || !IsAssistant) return op;
        op.Assistant = true;
        lock (_shown)
        {
            if (_lastRoute is not null) op.Route = _lastRoute.Clone();
            if (_lastFly is not null) op.Waypoints.AddRange(_lastFly.Waypoints.Select(w => w.Clone()));
            foreach (var b in _bindings)
            {
                if (_sent.TryGetValue(b.Id, out var v))
                    op.Values.Add(new ControlOperatorValue { BindingId = b.Id, Input = b.Input ?? "", Value = v });
            }
        }
        return op;
    }
    public string ServerUrl { get; }

    /// <summary>#1211: whose session it is.</summary>
    public OperateOwner Owner { get; }

    /// <summary>#1211: this session, as Watch's operators name it.</summary>
    public string Id { get; } = Guid.NewGuid().ToString("N");

    public IReadOnlyList<BowireControlBinding> Bindings => _bindings;

    /// <summary>#1224: whether the session is in control now.</summary>
    public bool InControl => _inControl;

    /// <summary>#1224: a route is being flown (or a mission followed), which keeps a server-held session open.</summary>
    public bool Flying => Flight is { Holding: true };

    /// <summary>Checks every binding, then opens one channel per method.</summary>
    /// <exception cref="BowireInvocationException">InvalidInput naming the first binding that cannot work.</exception>
    public async Task OpenAsync(CancellationToken ct)
    {
        Validate();
        foreach (var key in _bindings.Select(b => (b.Service, b.Method)).Distinct())
            _channels[key] = await _openChannel(key.Service, key.Method, ct).ConfigureAwait(false);
        // #1338: each choices feed is read for as long as the session lasts.
        if (Calls is { } calls)
        {
            foreach (var binding in _bindings.Where(FromAFeed))
                _ = _choiceLists.FollowAsync(binding.Id, ChoicesFeedOf(binding)!, calls.Watch, _choicesRead.Token);
        }
    }

    /// <summary>#1338: completes once <paramref name="bindingId"/>'s choices feed has reported a list of <paramref name="count"/> choices.</summary>
    internal Task ChoicesReported(string bindingId, int count) => _choiceLists.Reported(bindingId, count);

    /// <summary>#1338: whether <paramref name="binding"/> sends from the list a feed reports: a choices feed and no fixed choices, which win.</summary>
    private static bool FromAFeed(BowireControlBinding binding)
        => binding.Choices is not { Count: > 0 } && !string.IsNullOrEmpty(binding.ChoicesFeed);

    /// <summary>#1338: the feed sent with the open that <paramref name="binding"/>'s choices feed names; null when none.</summary>
    private ControlFeed? ChoicesFeedOf(BowireControlBinding binding)
        => Feeds.FirstOrDefault(f => string.Equals(f.Id, binding.ChoicesFeed, StringComparison.Ordinal));

    /// <summary>Checks every binding without opening anything.</summary>
    /// <exception cref="BowireInvocationException">InvalidInput naming the first binding that cannot work.</exception>
    public void Validate()
    {
        if (_checked) return;
        foreach (var binding in _bindings) Check(binding);
        _checked = true;
    }

    /// <summary>
    /// What each binding drives: server, service, method and the value at its
    /// target key path. Two sessions never operation the same target.
    /// </summary>
    public IReadOnlyList<string> Targets()
    {
        Validate();
        return [.. _bindings.Select(b => TargetOf(ServerUrl, b)).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// What <paramref name="binding"/> drives on <paramref name="serverUrl"/>, as claims name it; the binding is valid.
    /// #1191: the server URL is compared in its canonical form (scheme and host
    /// in lower case, the default port spelled out, no trailing slash), and a
    /// binding without a target key drives the whole method
    /// (<see cref="WholeMethod"/>), which <see cref="OperateSessions.Overlap"/>
    /// treats as overlapping every key of that method.
    /// </summary>
    internal static string TargetOf(string serverUrl, BowireControlBinding binding)
        => string.Join('\u001f', CanonicalServer(serverUrl), binding.Service, binding.Method,
            binding.TargetKeyPath is { } key ? ControlTemplate.Read(binding.Template, key) : WholeMethod);

    /// <summary>#1191: the key part of a target whose binding has no target key: every target of the method.</summary>
    internal const string WholeMethod = "\u001e";

    /// <summary>#1191: <paramref name="serverUrl"/> as one spelling per server, so the busy check does not tell two spellings apart.</summary>
    internal static string CanonicalServer(string serverUrl)
    {
        var trimmed = serverUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.IsFile) return trimmed;
        var path = uri.AbsolutePath.TrimEnd('/');
        return $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}{path}{uri.Query}";
    }

    /// <summary>
    /// #1215: take control once <paramref name="check"/> says the target is not
    /// unreachable (unknown is taken), answered by <c>taken</c> or
    /// <c>take_refused</c>. A refusal sends nothing and leaves the session open.
    /// #1217: a take while another is checked joins it, so two takes get one
    /// answer; a take whose check comes back while the session closes takes nothing.
    /// #1211: <paramref name="takeOver"/> from an administrator neutralises the
    /// sessions holding the target (cause taken_over) and takes it.
    /// </summary>
    public Task TakeAsync(Func<Task<BowireReachability>> check, bool takeOver = false)
    {
        ArgumentNullException.ThrowIfNull(check);
        lock (_takeLock)
        {
            if (_taking is { IsCompleted: false } pending) return pending;
            return _taking = TakeOnceAsync(check, takeOver);
        }
    }

    private async Task TakeOnceAsync(Func<Task<BowireReachability>> check, bool takeOver)
    {
        if (_stopped)
        {
            RefuseTake(Stopping);
            return;
        }
        BowireReachability reachability;
        try
        {
            reachability = await check().ConfigureAwait(false);
        }
        catch (BowireInvocationException ex)
        {
            RefuseTake(ex.Message);
            return;
        }
        if (_closing) return;
        if (_stopped) RefuseTake(Stopping);
        else if (reachability.Target == BowireReachabilityState.Unreachable) RefuseTake(reachability.Reason);
        // #1211: control claims the targets; another session's claim refuses the take.
        else if (_claims?.TryClaim(this) is { } busy && !await TakeOverAsync(busy, takeOver).ConfigureAwait(false)) return;
        else
        {
            TakeControl();
            _audit?.Invoke("control.take", null);
            _emit(new OperateServerMessage { Taken = new OperateTaken() });
            // #1241: a route the assistant was flying flies on here.
            if (Interlocked.Exchange(ref _handover, null) is { } handover) Adopt(handover);
        }
    }

    /// <summary>
    /// #1211: the target is held. An administrator's take over neutralises the
    /// holders and claims again; otherwise, or when the claim still fails, the
    /// take is refused as held. True when the target is now claimed.
    /// </summary>
    private async Task<bool> TakeOverAsync(string busy, bool takeOver)
    {
        var holders = _claims?.Holding(this) ?? [];
        // #1241: the person's own assistant gives way to them at once.
        var fromAssistant = !IsAssistant && holders.Count > 0
            && holders.All(h => h.IsAssistant && h.Owner.Subject == Owner.Subject);
        if (!fromAssistant && (!takeOver || !Owner.IsAdministrator || _claims is null))
        {
            RefuseTake(takeOver ? "Only an administrator can take over a target another session operates."
                : IsAssistant && holders.Any(h => !h.IsAssistant && h.Owner.Subject == Owner.Subject)
                    ? "The person operates this target in the control panel; they took over from you. Ask them to release control."
                    : busy, held: true);
            return false;
        }
        foreach (var holder in holders)
        {
            _audit?.Invoke("control.taken_over", $"from {(holder.IsAssistant ? "the assistant of " : "")}{holder.Owner.Name}");
            if (holder.HandOver() is { } handover) _handover ??= handover;
            await holder.NeutraliseAsync("taken_over", Owner.Name).ConfigureAwait(false);
        }
        if (_closing || _claims is null) return false;
        if (_claims.TryClaim(this) is { } still)
        {
            RefuseTake(still, held: true);
            return false;
        }
        return true;
    }

    private const string Stopping = "Bowire is stopping; control is not taken now.";

    private void RefuseTake(string reason, bool held = false)
    {
        _audit?.Invoke("control.take_refused", reason);
        _emit(new OperateServerMessage { TakeRefused = new OperateTakeRefused { Reason = reason, Held = held } });
    }

    /// <summary>
    /// #1215: each reachability change, as the panel's warning. A stream that ends
    /// or fails changes nothing: the last state stays, the session goes on.
    /// </summary>
    public async Task FollowReachabilityAsync(IAsyncEnumerable<BowireReachability> changes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);
        try
        {
            await foreach (var change in changes.WithCancellation(ct).ConfigureAwait(false))
                _emit(new OperateServerMessage { Reachability = ReachabilityRpc.ToMessage(change) });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (BowireInvocationException)
        {
            // Refused or no plugin: the operation's own calls report that.
        }
    }

    /// <summary>Start sending; also starts the dead-man watch. Refused once the host stops.</summary>
    internal void TakeControl()
    {
        if (_stopped)
        {
            _emit(new OperateServerMessage { Neutralised = new OperateNeutralised { Cause = "shutdown" } });
            return;
        }
        _inControl = true;
        // #1224: a server-held session has no heartbeat to watch.
        if (!_watchHeartbeat) return;
        if (_watchdog is null)
            _watchdog = _time.CreateTimer(_ => _deadMan = NeutraliseAsync("dead_man"), null, DeadMan, Timeout.InfiniteTimeSpan);
        else
            _watchdog.Change(DeadMan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The panel is alive: the dead man waits another window.</summary>
    public void Heartbeat()
    {
        if (_inControl) _watchdog?.Change(DeadMan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Queue <paramref name="value"/> for a binding and return at once; a refused value is
    /// reported right away. The returned task completes when the queue has reached it.
    /// Ignored without control: #1191, a value offered then is dropped, not
    /// kept for a later take of control.
    /// </summary>
    public Task InputAsync(string bindingId, double value)
    {
        if (!_byId.TryGetValue(bindingId, out var binding))
        {
            Reject(bindingId, BowireInvocationFailure.InvalidInput, $"No binding '{bindingId}' in this session.");
            return Task.CompletedTask;
        }
        if (!double.IsFinite(value))
        {
            Reject(bindingId, BowireInvocationFailure.InvalidInput, $"Binding '{bindingId}': {value} is not a number.");
            return Task.CompletedTask;
        }
        var clamped = Bound(binding, value);
        // #1207: the panel moving a guided binding takes over from a flown route.
        if (!_inControl) return Task.CompletedTask;
        if (clamped != binding.Neutral && Flight is { } flight && flight.Holds(binding.Id))
            flight.End("stopped", "taken_over", neutral: true);
        lock (_queue) _pending[binding.Id] = clamped;
        return EnqueueDrain();
    }

    /// <summary>
    /// #1207: fly an element's route, following the position stream
    /// <paramref name="watch"/> opens for its latitude feed; #1208: or, with a
    /// mission, hand it to the target through <paramref name="invoke"/> and
    /// follow the mission's status. Progress, and a route that cannot be
    /// flown, come as OperateRoute.
    /// </summary>
    public void Fly(OperateFly fly, Func<ControlFeed, CancellationToken, IAsyncEnumerable<string>> watch,
        Func<string, string, string, CancellationToken, Task> invoke) => Fly(fly, watch, invoke, start: 0);

    private void Fly(OperateFly fly, Func<ControlFeed, CancellationToken, IAsyncEnumerable<string>> watch,
        Func<string, string, string, CancellationToken, Task> invoke, int start)
    {
        ArgumentNullException.ThrowIfNull(fly);
        ArgumentNullException.ThrowIfNull(watch);
        ArgumentNullException.ThrowIfNull(invoke);
        if (FlyProblem(fly) is { } problem)
        {
            _emit(new OperateServerMessage { Route = new OperateRoute { Element = fly.Element, State = "refused", Reason = problem } });
            return;
        }
        var waypoints = fly.Waypoints.Select(w => new BowireControlWaypoint(w.Latitude, w.Longitude, w.HasAltitude ? w.Altitude : null)).ToList();
        lock (_shown) _lastFly = fly.Clone();
        if (fly.Mission is { } m)
        {
            var mission = new RouteMission(fly.Element, m, waypoints, invoke, _emit);
            lock (_runs) _runs.Add(mission);
            mission.Start(watch);
            return;
        }
        var g = fly.Guidance;
        var axes = new List<RouteFlight.GuidedAxis>();
        foreach (var (axis, pick) in new (ControlGuidanceAxis?, Func<RouteCommand, double>)[]
                 { (g.Forward, c => c.Forward), (g.Lateral, c => c.Lateral), (g.Yaw, c => c.Yaw), (g.Vertical, c => c.Vertical) })
        {
            if (axis is null || axis.Input.Length == 0) continue;
            axes.AddRange(_bindings.Where(b => b.Input == axis.Input).Select(b => new RouteFlight.GuidedAxis(b, axis.Invert, pick)));
        }
        var guidance = new RouteGuidance(waypoints, GuidanceCheck.Tuning(g));
        guidance.StartAt(start);
        var flight = new RouteFlight(fly.Element, guidance, axes,
            new RoutePosition(fly.Latitude, fly.Longitude, fly.Altitude), GuideAsync, _time, _options, _emit);
        lock (_runs) _runs.Add(flight);
        flight.Start(watch(fly.Latitude, flight.Token));
    }

    private string? FlyProblem(OperateFly fly)
    {
        if (!_inControl && TakenOverBy is { } by) return $"{by} took over control in the control panel; take control again first";
        if (!_inControl) return "take control first";
        if (Flight is { Holding: true }) return "a route is being flown; abort it first";
        if (fly.Waypoints.Count == 0) return "the route has no waypoints";
        // Read as 0 they would be a place, thousands of kilometres off.
        if (fly.Waypoints.Any(w => !w.HasLatitude || !w.HasLongitude)) return "a waypoint needs both a latitude and a longitude";
        if (fly.Waypoints.Any(w => !double.IsFinite(w.Latitude) || !double.IsFinite(w.Longitude) || Math.Abs(w.Latitude) > 90 || Math.Abs(w.Longitude) > 180))
            return "a waypoint is off the globe";
        if (fly.Mission is { } mission) return RouteMission.Problem(mission);
        if (fly.Guidance is null) return "the element has no guidance";
        if (GuidanceCheck.Problem(fly.Guidance, _bindings.Select(b => b.Input).ToHashSet(StringComparer.Ordinal)) is { } problem) return problem;
        if (fly.Latitude is not { } lat || fly.Longitude is not { } lon || lat.Service.Length == 0 || lat.Method.Length == 0
            || lat.ValuePath.Length == 0 || lon.ValuePath.Length == 0)
            return "the element needs latitude and longitude feeds";
        foreach (var other in new[] { lon, fly.Altitude })
        {
            if (other is not null && (other.Service != lat.Service || other.Method != lat.Method || other.Request != lat.Request))
                return "the position feeds must all read the same call";
        }
        return null;
    }

    /// <summary>#1207: hold the route, neutral on the guidance's bindings.</summary>
    public Task PauseAsync()
    {
        Flight?.Pause();
        return Tail();
    }

    /// <summary>#1207: fly on from the active waypoint.</summary>
    public void Resume() => Flight?.Resume();

    /// <summary>
    /// #1207: stop the route, neutral on the guidance's bindings. #1214: with
    /// no route running, the element and mission of <paramref name="abort"/>
    /// name a mission the device flies on its own; in control, its abort is
    /// called through <paramref name="invoke"/> and the route reported stopped,
    /// or the target's refusal with the mission flying on.
    /// </summary>
    public Task AbortAsync(OperateAbort abort, Func<string, string, string, CancellationToken, Task> invoke)
    {
        ArgumentNullException.ThrowIfNull(abort);
        ArgumentNullException.ThrowIfNull(invoke);
        if (Flight is { Holding: true } running)
        {
            running.End("stopped", "abort", neutral: true);
            return Tail();
        }
        if (abort.Element.Length == 0 || abort.Mission is null) return Tail();
        var problem = _inControl ? RouteMission.AbortProblem(abort.Mission) : "take control first";
        if (problem is not null)
        {
            _emit(new OperateServerMessage { Route = new OperateRoute { Element = abort.Element, State = "autonomous", Reason = problem } });
            return Task.CompletedTask;
        }
        var mission = RouteMission.Autonomous(abort.Element, abort.Mission, invoke, _emit);
        lock (_runs) _runs.Add(mission);
        mission.End("stopped", "abort", neutral: false);
        return mission.Ending;
    }

    /// <summary>#1207: the route flown last, if any.</summary>
    private IRouteRun? Flight
    {
        get
        {
            lock (_runs) return _runs.Count > 0 ? _runs[^1] : null;
        }
    }

    /// <summary>
    /// #1241: the route this session flies, for the person's panel taking over:
    /// it ends here without neutral or the mission's abort, and the panel flies
    /// it on from its active waypoint. Null when nothing is flown.
    /// </summary>
    internal RouteHandover? HandOver()
    {
        OperateFly? fly;
        lock (_shown) fly = _lastFly;
        if (fly is null || Flight is not { Holding: true } run || run.HandOver() is not { } at) return null;
        return new RouteHandover(fly, at.Active, at.Paused);
    }

    /// <summary>#1241: fly on a route handed over from the assistant, from its active waypoint.</summary>
    private void Adopt(RouteHandover handover)
    {
        if (Calls is not { } calls)
        {
            _emit(new OperateServerMessage
            {
                Route = new OperateRoute { Element = handover.Fly.Element, State = "stopped", Active = handover.Active, Reason = "taken_over" },
            });
            return;
        }
        if (handover.Fly.Mission is { } m)
        {
            lock (_shown) _lastFly = handover.Fly.Clone();
            var mission = RouteMission.Adopted(handover.Fly.Element, m, handover.Active, calls.Invoke, _emit);
            lock (_runs) _runs.Add(mission);
            mission.Follow(calls.Watch);
            return;
        }
        Fly(handover.Fly, calls.Watch, calls.Invoke, handover.Active);
        if (handover.Paused) Flight?.Pause();
    }

    /// <summary>A guided value: queued like the panel's, without the panel taking over.</summary>
    private Task GuideAsync(string bindingId, double value)
    {
        var binding = _byId[bindingId];
        lock (_queue) _pending[binding.Id] = Bound(binding, value);
        return EnqueueDrain();
    }

    private Task Tail()
    {
        lock (_queue) return _tail;
    }

    /// <summary>Queue a release: neutral on the dead-man bindings, behind what is already queued.</summary>
    public Task ReleaseAsync() => Enqueue(() => NeutraliseAsync("release"));

    private Task Enqueue(Func<Task> work)
    {
        lock (_queue)
        {
            _tail = _tail.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
            return _tail;
        }
    }

    /// <summary>
    /// #1191: queue a drain, or join the one queued and not started yet: it
    /// sends the newest values anyway, so a slow target costs one waiting
    /// drain, not one continuation per input.
    /// </summary>
    private Task EnqueueDrain()
    {
        lock (_queue)
        {
            // Only while it is the last thing queued: a value offered after a
            // queued release goes after the release, as before.
            if (_drainWaiting is { } waiting && ReferenceEquals(waiting, _tail)) return waiting;
            return _drainWaiting = _tail = _tail.ContinueWith(_ =>
            {
                lock (_queue) _drainWaiting = null;
                return DrainAsync();
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        }
    }

    /// <summary>Send the newest queued value of every binding; earlier ones were overtaken.</summary>
    private async Task DrainAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            KeyValuePair<string, double>[] due;
            lock (_queue)
            {
                due = [.. _pending];
                _pending.Clear();
            }
            if (!_inControl || _disposed) return;
            foreach (var (id, value) in due) await SendAsync(_byId[id], value).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Neutral on every dead-man binding when in control. <c>release</c> keeps control;
    /// every other cause (dead_man, close, stream_lost, shutdown) releases control, and
    /// <c>shutdown</c> for good. A neutral the target did not take stays owed and
    /// is sent again by the next cause, in control or not.
    /// </summary>
    public async Task NeutraliseAsync(string cause, string? by = null)
    {
        if (cause == "shutdown") _stopped = true;
        // #1207: a release leaves a flown route's bindings to it; every other cause ends the route.
        var flight = Flight;
        if (cause != "release") flight?.End("stopped", cause, neutral: false);
        bool Kept(BowireControlBinding b) => cause == "release" && flight is not null && flight.Holds(b.Id);
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return; // closed already, with its own neutral
        }
        try
        {
            if (!_inControl && _owed.Count == 0) return;
            var due = _inControl ? [.. _bindings.Where(b => b.DeadMan && !Kept(b))] : _bindings.Where(b => _owed.Contains(b.Id)).ToList();
            lock (_queue)
            {
                // A value queued before the neutral would undo it.
                foreach (var binding in _bindings.Where(b => (b.DeadMan || cause != "release") && !Kept(b))) _pending.Remove(binding.Id);
            }
            foreach (var binding in due)
            {
                if (await SendAsync(binding, binding.Neutral).ConfigureAwait(false)) _owed.Remove(binding.Id);
                else _owed.Add(binding.Id);
            }
            if (cause != "release")
            {
                _takenOverBy = cause == "taken_over" ? by : null;
                if (_inControl) _audit?.Invoke("control.release", cause);
                _inControl = false;
                _watchdog?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _claims?.Release(this);
            }
            _emit(new OperateServerMessage { Neutralised = new OperateNeutralised { Cause = cause, By = by ?? "" } });
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The last dead-man neutralisation, for a caller that must see it finished.</summary>
    internal Task Idle() => _deadMan;

    public async ValueTask DisposeAsync()
    {
        if (_disposed || _closing) return;
        _closing = true;
        // #1338: the choices feeds are read no longer.
        await _choicesRead.CancelAsync().ConfigureAwait(false);
        IRouteRun[] runs;
        lock (_runs) runs = [.. _runs];
        foreach (var run in runs) await run.DisposeAsync().ConfigureAwait(false);
        if (_watchdog is not null) await _watchdog.DisposeAsync().ConfigureAwait(false);
        await _deadMan.ConfigureAwait(false);
        Task tail;
        lock (_queue) tail = _tail;
        await tail.ConfigureAwait(false);
        await NeutraliseAsync("close").ConfigureAwait(false);
        _claims?.Release(this);
        _disposed = true;
        foreach (var channel in _channels.Values)
        {
            try
            {
                await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            // Broad catch — a plugin transport that is already gone must not keep the other channels open. See docs/architecture/control-panel.md#the-dead-man.
            catch (Exception)
            {
            }
            try
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }
            // Broad catch — one transport failing to dispose must not keep the others open, nor the session's targets claimed. See docs/architecture/control-panel.md#one-operator-per-target.
            catch (Exception)
            {
            }
        }
        _gate.Dispose();
        _choicesRead.Dispose();
    }

    private TimeSpan DeadMan => TimeSpan.FromMilliseconds(_options.DeadManMs);

    private void Check(BowireControlBinding binding)
    {
        if (string.IsNullOrWhiteSpace(binding.Id)) throw Invalid(binding, "a binding needs an id");
        if (!_byId.TryAdd(binding.Id, binding)) throw Invalid(binding, "the id is used twice");
        if (Problem(binding) is { } why) throw Invalid(binding, why);
        if (FromAFeed(binding) && ChoicesFeedOf(binding) is null)
            throw Invalid(binding, $"its choices feed '{binding.ChoicesFeed}' was not sent with it");
    }

    /// <summary>
    /// #1223: why <paramref name="binding"/> cannot work on its own (its id
    /// aside), or null. The open refuses on it; the check lists it.
    /// </summary>
    internal static string? Problem(BowireControlBinding binding)
    {
        if (string.IsNullOrWhiteSpace(binding.Service) || string.IsNullOrWhiteSpace(binding.Method))
            return "service and method are required";
        // #1201: min equal to max is a binding that sends one fixed value, as
        // a button that sends a fixed command does; only min above max is wrong.
        if (!double.IsFinite(binding.Min) || !double.IsFinite(binding.Max) || binding.Min > binding.Max)
            return $"min ({binding.Min}) must not be above max ({binding.Max})";
        if (binding.Neutral < binding.Min || binding.Neutral > binding.Max)
            return $"neutral ({binding.Neutral}) must be within {binding.Min}..{binding.Max}";
        // #1246: with choices, min, max and neutral are whole indices into them.
        if (binding.Choices is { Count: > 0 } choices
            && new[] { binding.Min, binding.Max, binding.Neutral }.Any(v => v != Math.Floor(v) || v < 0 || v > choices.Count - 1))
            return $"min ({binding.Min}), max ({binding.Max}) and neutral ({binding.Neutral}) must be whole indices within its {choices.Count} choices, 0..{choices.Count - 1}";
        // #1338: with a choices feed the list comes later; the range is whole indices all the same.
        if (FromAFeed(binding) && new[] { binding.Min, binding.Max, binding.Neutral }.Any(v => v != Math.Floor(v) || v < 0))
            return $"min ({binding.Min}), max ({binding.Max}) and neutral ({binding.Neutral}) must be whole indices, 0 or above, into the choices its feed reports";
        try
        {
            if (FromAFeed(binding)) ControlTemplate.Put(binding.Template, binding.ValuePath, System.Text.Json.Nodes.JsonValue.Create(""));
            else Request(binding, binding.Neutral);
            if (binding.TargetKeyPath is { } key) ControlTemplate.Read(binding.Template, key);
        }
        catch (BowireInvocationException ex)
        {
            return ex.Message;
        }
        return null;
    }

    /// <summary>
    /// A value held to the binding's range. #1338: a binding with a choices feed has no fixed top: its
    /// index is held to the list its feed last reported when it is sent, so a camera reporting a third
    /// channel can be switched to it whatever max the cockpit was saved with.
    /// </summary>
    internal static double Bound(BowireControlBinding binding, double value)
        => FromAFeed(binding) ? Math.Max(value, binding.Min) : Math.Clamp(value, binding.Min, binding.Max);

    /// <summary>
    /// The request a value of <paramref name="binding"/> sends: the number at its value path,
    /// or #1246 the choice it indexes, rounded to the nearest whole index.
    /// </summary>
    /// <exception cref="BowireInvocationException">InvalidInput when the template is not a JSON object or the path is not in it.</exception>
    /// <remarks>
    /// #1338: a binding with a choices feed indexes <paramref name="reported"/>, the list its feed last reported.
    /// </remarks>
    /// <exception cref="BowireInvocationException">InvalidInput when the template is not a JSON object or the path is not in it,
    /// or #1338 when the choices feed has reported no choices yet.</exception>
    internal static string Request(BowireControlBinding binding, double value, IReadOnlyList<string>? reported = null)
    {
        var choices = binding.Choices is { Count: > 0 } fixedChoices ? fixedChoices : FromAFeed(binding) ? reported : null;
        if (FromAFeed(binding) && choices is not { Count: > 0 })
            throw new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                $"Binding '{binding.Id}': its choices feed '{binding.ChoicesFeed}' has reported no choices yet.");
        return choices is { Count: > 0 }
            ? ControlTemplate.Put(binding.Template, binding.ValuePath,
                System.Text.Json.Nodes.JsonValue.Create(choices[(int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 0, choices.Count - 1)]))
            : ControlTemplate.Fill(binding.Template, binding.ValuePath, value);
    }

    private static BowireInvocationException Invalid(BowireControlBinding binding, string why)
        => new(BowireInvocationFailure.InvalidInput, $"Binding '{binding.Id}': {why}.",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["binding"] = binding.Id ?? "" });

    /// <summary>Under the gate: one send, its outcome reported for the binding.</summary>
    /// <returns>True when the target took it.</returns>
    private async Task<bool> SendAsync(BowireControlBinding binding, double value)
    {
        var channel = _channels[(binding.Service, binding.Method)];
        bool accepted;
        try
        {
            accepted = await channel.SendAsync(Request(binding, value, _choiceLists.For(binding.Id))).ConfigureAwait(false);
        }
        catch (BowireInvocationException ex)
        {
            Reject(binding.Id, ex.Failure, ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException or ArgumentException
                                       or Google.Protobuf.InvalidJsonException)
        {
            Reject(binding.Id, BowireInvocationFailure.InvalidInput, ex.Message);
            return false;
        }
        // Broad catch — a failed transport is reported on the binding; the dead man must still reach the others. See docs/architecture/control-panel.md#the-dead-man.
        catch (Exception ex)
        {
            Reject(binding.Id, BowireInvocationFailure.UpstreamError, ex.Message);
            return false;
        }
        if (!accepted)
        {
            Reject(binding.Id, BowireInvocationFailure.UpstreamError, "The channel did not accept the message; it may be closed.");
            return false;
        }
        lock (_shown) _sent[binding.Id] = value;
        Shown();
        _emit(new OperateServerMessage { Sent = new OperateSent { BindingId = binding.Id, Sequence = ++_sequence } });
        return true;
    }

    private void Reject(string bindingId, BowireInvocationFailure failure, string message)
    {
        var (_, reason) = InvokeStatus.For(failure);
        _emit(new OperateServerMessage
        {
            Rejected = new OperateRejected { BindingId = bindingId, Code = reason, Reason = reason, Message = message },
        });
    }
}
