// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1208 — a route the target flies itself. The route is stored on the target
/// as a mission, then performed; the mission's status stream says the active
/// waypoint and the target's state, which ends it as done or stopped. Bowire
/// ending it (abort, the dead man, the operation closing or lost) calls the
/// mission's abort: nobody is left to watch a mission the panel let go of.
/// #1214: a mission the device flies on its own (<see cref="Autonomous"/>) is
/// aborted from an operation in control; a refused abort leaves it flying on.
/// Every method and shape comes from the <see cref="ControlMission"/>.
/// </summary>
internal sealed class RouteMission(string element, ControlMission mission, IReadOnlyList<BowireControlWaypoint> waypoints,
    Func<string, string, string, CancellationToken, Task> invoke, Action<OperateServerMessage> emit) : IRouteRun
{
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private Task _run = Task.CompletedTask;
    private Task _abort = Task.CompletedTask;
    // starting (storing, performing), flying, then done, stopped, lost or refused.
    private string _state = "starting";
    private bool _performed;
    private int _active;

    /// <summary>
    /// #1214: the mission the device flies on its own, taken up by an operation in
    /// control so that ending it with <c>abort</c> calls the mission's abort.
    /// </summary>
    public static RouteMission Autonomous(string element, ControlMission mission,
        Func<string, string, string, CancellationToken, Task> invoke, Action<OperateServerMessage> emit)
        => new(element, mission, [], invoke, emit) { _state = "autonomous", _performed = true };

    /// <summary>
    /// #1241: a mission the target flies already, handed over from the
    /// assistant's session at <paramref name="active"/>: it is followed from
    /// here, and ending it calls its abort as for one performed here.
    /// </summary>
    public static RouteMission Adopted(string element, ControlMission mission, int active,
        Func<string, string, string, CancellationToken, Task> invoke, Action<OperateServerMessage> emit)
        => new(element, mission, [], invoke, emit) { _state = "flying", _performed = true, _active = active };

    /// <summary>#1241: follow the status of a mission handed over, without storing or performing it.</summary>
    public void Follow(Func<ControlFeed, CancellationToken, IAsyncEnumerable<string>> watch)
    {
        lock (_lock) Report();
        _run = Task.Run(() => FollowAsync(watch));
    }

    public (int Active, bool Paused)? HandOver()
    {
        lock (_lock)
        {
            // Not performed yet, or not flying: nothing the device flies to hand over.
            if (_state != "flying" || !_performed) return null;
            _state = "stopped";
            Report("taken_over");
        }
        _cts.Cancel();
        return (_active, false);
    }

    /// <summary>#1214: what keeps the mission's abort from being called, or null.</summary>
    public static string? AbortProblem(ControlMission m)
    {
        ArgumentNullException.ThrowIfNull(m);
        if (m.Abort is not { } abort || abort.Service.Length == 0 || abort.Method.Length == 0)
            return "the mission's abort call needs a service and a method";
        try
        {
            ControlTemplate.Check(abort.Template);
        }
        catch (BowireInvocationException ex)
        {
            return $"the mission's abort request is not a JSON object: {ex.Message.TrimEnd('.')}";
        }
        return null;
    }

    /// <summary>The abort, once called; complete before.</summary>
    public Task Ending => _abort;

    /// <summary>What keeps a mission from being handed over, or null.</summary>
    public static string? Problem(ControlMission m)
    {
        ArgumentNullException.ThrowIfNull(m);
        foreach (var (name, call) in new[] { ("store", m.Store), ("perform", m.Perform), ("abort", m.Abort) })
        {
            if (call is null || call.Service.Length == 0 || call.Method.Length == 0) return $"the mission's {name} call needs a service and a method";
        }
        if (m.Status is not { } status || status.Service.Length == 0 || status.Method.Length == 0 || status.ValuePath.Length == 0)
            return "the mission needs a status call with the path of its active waypoint";
        try
        {
            if (!ControlTemplate.IsList(m.Store.Template, m.WaypointsPath))
                return $"'{m.WaypointsPath}' is not a list in the store template";
            ControlTemplate.Fill(m.WaypointTemplate, m.LatitudePath, 0);
            ControlTemplate.Fill(m.WaypointTemplate, m.LongitudePath, 0);
            if (m.AltitudePath.Length > 0) ControlTemplate.Fill(m.WaypointTemplate, m.AltitudePath, 0);
            ControlTemplate.Check(m.Perform.Template);
            ControlTemplate.Check(m.Abort.Template);
        }
        catch (BowireInvocationException ex)
        {
            return $"the mission cannot be built: {ex.Message.TrimEnd('.')}";
        }
        return null;
    }

    public bool Holding
    {
        get
        {
            lock (_lock) return _state is "starting" or "flying";
        }
    }

    // A mission moves no binding of the panel's.
    public bool Holds(string bindingId) => false;

    // A mission is the target's: it is not held.
    public void Pause()
    {
    }

    public void Resume()
    {
    }

    /// <summary>Stores the route, performs it, and follows the status that <paramref name="watch"/> opens.</summary>
    public void Start(Func<ControlFeed, CancellationToken, IAsyncEnumerable<string>> watch)
    {
        lock (_lock) Report();
        _run = Task.Run(() => RunAsync(watch));
    }

    private async Task RunAsync(Func<ControlFeed, CancellationToken, IAsyncEnumerable<string>> watch)
    {
        try
        {
            await invoke(mission.Store.Service, mission.Store.Method, StoreRequest(), _cts.Token).ConfigureAwait(false);
            lock (_lock)
            {
                if (_state != "starting") return;
                // Once asked to perform, the target may fly: ending it from here on calls the abort.
                _performed = true;
            }
            await invoke(mission.Perform.Service, mission.Perform.Method, mission.Perform.Template, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            return;
        }
        catch (BowireInvocationException ex)
        {
            Finish("refused", ex.Message);
            return;
        }
        lock (_lock)
        {
            if (_state != "starting") return;
            _state = "flying";
            Report();
        }
        await FollowAsync(watch).ConfigureAwait(false);
    }

    private async Task FollowAsync(Func<ControlFeed, CancellationToken, IAsyncEnumerable<string>> watch)
    {
        try
        {
            await foreach (var message in watch(mission.Status, _cts.Token).WithCancellation(_cts.Token).ConfigureAwait(false))
                if (Status(message)) return;
            Finish("lost", "the mission's status ended");
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (BowireInvocationException ex)
        {
            Finish("lost", ex.Message);
        }
    }

    /// <summary>One status message; true when it ended the mission.</summary>
    private bool Status(string message)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(message);
        }
        catch (JsonException)
        {
            return false;
        }
        if (root is null || !RoutePosition.Matches(root, mission.Status.Match)) return false;
        var state = RoutePosition.Text(RoutePosition.Path(root, mission.StatePath));
        if (state is not null && mission.DoneStates.Contains(state)) return Finish("done", "");
        if (state is not null && mission.StoppedStates.Contains(state)) return Finish("stopped", state);
        if (RoutePosition.Number(RoutePosition.Path(root, mission.Status.ValuePath)) is not { } active) return false;
        lock (_lock)
        {
            if (_state != "flying" || (int)active == _active) return false;
            _active = (int)active;
            Report();
        }
        return false;
    }

    /// <summary>The target ended it, or it could not start: no abort.</summary>
    private bool Finish(string state, string reason)
    {
        lock (_lock)
        {
            if (_state is not ("starting" or "flying")) return true;
            _state = state;
            Report(reason);
        }
        return true;
    }

    /// <summary>
    /// Bowire ends it: the mission's abort, once it was performed. #1214: an
    /// autonomous mission ends only by <c>abort</c>; refused, it flies on.
    /// </summary>
    public void End(string state, string reason, bool neutral)
    {
        bool performed;
        bool flyingOn;
        lock (_lock)
        {
            flyingOn = _state == "autonomous" && reason == "abort";
            if (!flyingOn && _state is not ("starting" or "flying")) return;
            performed = _performed;
            // #1210: a device that flies on without the ground link keeps its mission; only an abort stops it.
            if (performed && mission.ContinuesWithoutOperator && reason != "abort") state = "autonomous";
            // While the abort is out, a second one waits for its answer: aborting is no state that ends again.
            _state = flyingOn ? "aborting" : state;
        }
        _cts.Cancel();
        _abort = !performed || state == "autonomous" ? Reported(state, reason) : AbortAsync(state, reason, flyingOn);
    }

    private Task Reported(string state, string reason)
    {
        lock (_lock) Report(reason);
        return Task.CompletedTask;
    }

    private async Task AbortAsync(string state, string reason, bool flyingOn)
    {
        try
        {
            await invoke(mission.Abort.Service, mission.Abort.Method, mission.Abort.Template, CancellationToken.None).ConfigureAwait(false);
        }
        catch (BowireInvocationException ex) when (flyingOn)
        {
            (state, reason) = ("autonomous", $"the target refused the abort: {ex.Message}");
        }
        catch (BowireInvocationException ex)
        {
            reason = $"{reason}; the target refused the abort: {ex.Message}";
        }
        lock (_lock)
        {
            _state = state;
            Report(reason);
        }
    }

    /// <summary>The store template with the route at the waypoints path.</summary>
    private string StoreRequest()
    {
        var list = new JsonArray();
        foreach (var w in waypoints)
        {
            var point = ControlTemplate.Fill(mission.WaypointTemplate, mission.LatitudePath, w.Latitude);
            point = ControlTemplate.Fill(point, mission.LongitudePath, w.Longitude);
            if (mission.AltitudePath.Length > 0 && w.Altitude is { } altitude) point = ControlTemplate.Fill(point, mission.AltitudePath, altitude);
            list.Add(JsonNode.Parse(point));
        }
        return ControlTemplate.Put(mission.Store.Template, mission.WaypointsPath, list);
    }

    // Under the lock.
    private void Report(string reason = "") => emit(new OperateServerMessage
    {
        Route = new OperateRoute
        {
            Element = element, State = _state == "starting" ? "flying" : _state, Active = _active, Reason = reason,
        },
    });

    public async ValueTask DisposeAsync()
    {
        End("stopped", "close", neutral: false);
        await _run.ConfigureAwait(false);
        await _abort.ConfigureAwait(false);
        _cts.Dispose();
    }
}
