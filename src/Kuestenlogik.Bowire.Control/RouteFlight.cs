// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1207 — one route being flown in an operation session. Every position fix gives
/// guidance a step, and the step's command goes onto the guided bindings as
/// the panel's sticks would put it. The flight ends done at the last waypoint,
/// stopped (abort, the panel taking over, or the session neutralising), or
/// lost when no position comes for <see cref="ControlOptions.RouteFixTimeoutMs"/>;
/// each end but the session's own puts the guided bindings to neutral.
/// </summary>
internal sealed class RouteFlight : IRouteRun
{
    /// <summary>A binding guidance moves, and which part of a command moves it.</summary>
    internal sealed record GuidedAxis(BowireControlBinding Binding, bool Invert, Func<RouteCommand, double> Pick);

    private readonly object _lock = new();
    private readonly string _element;
    private readonly RouteGuidance _guidance;
    private readonly IReadOnlyList<GuidedAxis> _axes;
    private readonly RoutePosition _position;
    private readonly Func<string, double, Task> _guide;
    private readonly TimeProvider _time;
    private readonly ControlOptions _options;
    private readonly Action<OperateServerMessage> _emit;
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<string> _bindingIds;
    private ITimer? _lost;
    private Task _run = Task.CompletedTask;
    private string _state = "flying";
    private string _reason = "";
    private int _reportedActive = -1;
    private DateTimeOffset _reportedAt;

    public RouteFlight(string element, RouteGuidance guidance, IReadOnlyList<GuidedAxis> axes, RoutePosition position,
        Func<string, double, Task> guide, TimeProvider time, ControlOptions options, Action<OperateServerMessage> emit)
    {
        _element = element;
        _guidance = guidance;
        _axes = axes;
        _position = position;
        _guide = guide;
        _time = time;
        _options = options;
        _emit = emit;
        _bindingIds = [.. axes.Select(a => a.Binding.Id)];
    }

    /// <summary>Ends the position stream when the flight ends.</summary>
    public CancellationToken Token => _cts.Token;

    /// <summary>Flying or paused: the guided bindings are the flight's.</summary>
    public bool Holding
    {
        get
        {
            lock (_lock) return _state is "flying" or "paused";
        }
    }

    public bool Holds(string bindingId) => Holding && _bindingIds.Contains(bindingId);

    /// <summary>Starts following the position stream.</summary>
    public void Start(IAsyncEnumerable<string> messages)
    {
        lock (_lock) Report(force: true);
        _lost = _time.CreateTimer(_ => End("lost", $"no position for {_options.RouteFixTimeoutMs} ms", neutral: true),
            null, FixTimeout, Timeout.InfiniteTimeSpan);
        _run = Task.Run(() => RunAsync(messages));
    }

    /// <summary>Hold the route: neutral on the guided bindings, the active waypoint kept.</summary>
    public void Pause()
    {
        lock (_lock)
        {
            if (_state != "flying") return;
            _state = "paused";
            Neutral();
            Report(force: true);
        }
    }

    public void Resume()
    {
        lock (_lock)
        {
            if (_state != "paused") return;
            _state = "flying";
            Report(force: true);
        }
    }

    /// <summary>
    /// Ends the flight as <paramref name="state"/>; with <paramref name="neutral"/>
    /// the guided bindings go to neutral. Nothing when it has ended already.
    /// </summary>
    public void End(string state, string reason, bool neutral)
    {
        lock (_lock)
        {
            if (_state is not ("flying" or "paused")) return;
            _state = state;
            _reason = reason;
            if (neutral) Neutral();
            Report(force: true);
        }
        _lost?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _cts.Cancel();
    }

    public (int Active, bool Paused)? HandOver()
    {
        (int, bool) at;
        lock (_lock)
        {
            if (_state is not ("flying" or "paused")) return null;
            at = (_guidance.Active, _state == "paused");
        }
        End("stopped", "taken_over", neutral: false);
        return at;
    }

    private async Task RunAsync(IAsyncEnumerable<string> messages)
    {
        try
        {
            await foreach (var message in messages.WithCancellation(_cts.Token).ConfigureAwait(false))
            {
                if (_position.Read(message, _time.GetUtcNow()) is not { } fix) continue;
                lock (_lock)
                {
                    if (_state is not ("flying" or "paused")) return;
                    _lost?.Change(FixTimeout, Timeout.InfiniteTimeSpan);
                    if (_state == "paused") continue;
                    var command = _guidance.Step(fix);
                    if (_guidance.Done)
                    {
                        _state = "done";
                        Neutral();
                        Report(force: true);
                        break;
                    }
                    foreach (var axis in _axes) _ = _guide(axis.Binding.Id, Value(axis, command));
                    Report(force: false);
                }
            }
            End("lost", "the position feed ended", neutral: true);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (BowireInvocationException ex)
        {
            End("lost", ex.Message, neutral: true);
        }
        finally
        {
            _lost?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>A command (-1..1) as the binding's value: its neutral, towards max for positive, min for negative.</summary>
    private static double Value(GuidedAxis axis, RouteCommand command)
    {
        var c = Math.Clamp(axis.Pick(command), -1, 1) * (axis.Invert ? -1 : 1);
        var b = axis.Binding;
        return c >= 0 ? b.Neutral + c * (b.Max - b.Neutral) : b.Neutral + c * (b.Neutral - b.Min);
    }

    // Under the lock.
    private void Neutral()
    {
        foreach (var axis in _axes) _ = _guide(axis.Binding.Id, axis.Binding.Neutral);
    }

    // Under the lock: on a change of state or waypoint, else at the progress interval.
    private void Report(bool force)
    {
        var now = _time.GetUtcNow();
        if (!force && _guidance.Active == _reportedActive && now - _reportedAt < TimeSpan.FromMilliseconds(_options.RouteProgressMs)) return;
        _reportedActive = _guidance.Active;
        _reportedAt = now;
        _emit(new OperateServerMessage
        {
            Route = new OperateRoute { Element = _element, State = _state, Active = _guidance.Active, DistanceM = _guidance.DistanceM, Reason = _reason },
        });
    }

    private TimeSpan FixTimeout => TimeSpan.FromMilliseconds(_options.RouteFixTimeoutMs);

    public async ValueTask DisposeAsync()
    {
        End("stopped", "close", neutral: false);
        await _run.ConfigureAwait(false);
        if (_lost is not null) await _lost.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
