// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1207/#1208 — a route being flown in an operation session: by guidance on the
/// panel's sticks (<see cref="RouteFlight"/>) or by the target as a mission
/// (<see cref="RouteMission"/>). Progress goes out as OperateRoute.
/// </summary>
internal interface IRouteRun : IAsyncDisposable
{
    /// <summary>Running: a second route waits until this one ends.</summary>
    bool Holding { get; }

    /// <summary>Whether the run moves this binding, so that the panel moving it takes over.</summary>
    bool Holds(string bindingId);

    void Pause();

    void Resume();

    /// <summary>
    /// Ends the run as <paramref name="state"/>. A flight puts its bindings to
    /// neutral when <paramref name="neutral"/>; a mission calls its abort.
    /// Nothing when it has ended already.
    /// </summary>
    void End(string state, string reason, bool neutral);

    /// <summary>
    /// #1241: ends the run for another session to fly it on: no neutral, no
    /// mission abort; reported stopped, taken over. The active waypoint and
    /// whether it was paused, or null when there is nothing to hand over.
    /// </summary>
    (int Active, bool Paused)? HandOver();
}
