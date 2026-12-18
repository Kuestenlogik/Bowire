// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1207 — how a vehicle answers its sticks, and how guidance flies it.
/// </summary>
/// <param name="FullSpeedMps">Horizontal speed at forward (or lateral) 1.</param>
/// <param name="FullYawDegPerS">Turn rate at yaw 1.</param>
/// <param name="FullClimbMps">Climb rate at vertical 1.</param>
/// <param name="SpeedLimitMps">The fastest guidance flies.</param>
/// <param name="ArrivalToleranceM">A waypoint is reached within this distance (and height, where it names one).</param>
/// <param name="SlowdownM">Within this distance of a waypoint, guidance slows down towards it.</param>
/// <param name="YawFullAtDeg">A heading error of this many degrees turns at full rate; less turns slower.</param>
/// <param name="CourseFromSpeedMps">Moving straight at least this fast, the course over ground is taken as the heading.</param>
internal sealed record RouteTuning(
    double FullSpeedMps,
    double FullYawDegPerS,
    double FullClimbMps,
    double SpeedLimitMps,
    double ArrivalToleranceM,
    double SlowdownM,
    double YawFullAtDeg,
    double CourseFromSpeedMps = 0.5);

/// <summary>Where the vehicle is, as a position feed reports it.</summary>
internal readonly record struct RouteFix(double Latitude, double Longitude, double? Altitude, DateTimeOffset At);

/// <summary>What guidance puts on the sticks, each -1..1.</summary>
internal readonly record struct RouteCommand(double Forward, double Lateral, double Yaw, double Vertical);

/// <summary>
/// #1207 — flies a route with the sticks, for a target that takes only stick
/// input. Each position fix gives one command: turn towards the active
/// waypoint, fly forward when facing it (slower when close, never faster than
/// the limit), climb or sink to its altitude or hold the last one. A target
/// may report no heading (the onboardapi digital twin does not): the heading
/// is the course over ground while flying straight, carried forward by the
/// commanded turn rate in between, and found by a slow straight probe first.
/// </summary>
internal sealed class RouteGuidance(IReadOnlyList<BowireControlWaypoint> route, RouteTuning tuning)
{
    private const double MetresPerDegree = 111_320.0;
    // The probe that finds the heading: slow enough to stay near the start.
    private const double ProbeSpeedMps = 3;
    // A climb towards a height takes about this long, capped at half the vehicle's climb rate.
    private const double ClimbSeconds = 2;

    private RouteFix? _last;
    private double? _heading;
    private double? _holdAltitude;
    private RouteCommand _command;

    /// <summary>The waypoint being flown to, by its index; the route's length once done.</summary>
    public int Active { get; private set; }

    public bool Done => Active >= route.Count;

    /// <summary>#1241: fly on from <paramref name="index"/>, as a route handed over does.</summary>
    public void StartAt(int index) => Active = Math.Clamp(index, 0, route.Count);

    /// <summary>Metres to the active waypoint at the last fix.</summary>
    public double DistanceM { get; private set; }

    /// <summary>The command for this fix; nothing once the route is done.</summary>
    public RouteCommand Step(RouteFix fix)
    {
        if (Done) return _command = default;
        Estimate(fix);
        _holdAltitude ??= fix.Altitude;

        while (true)
        {
            var target = route[Active];
            DistanceM = Distance(fix.Latitude, fix.Longitude, target.Latitude, target.Longitude);
            if (!Arrived(fix, target)) break;
            if (target.Altitude is { } reached) _holdAltitude = reached;
            Active++;
            if (Done) return _command = default;
        }

        var waypoint = route[Active];
        var vertical = Vertical(fix, waypoint.Altitude ?? _holdAltitude);
        if (_heading is not { } heading)
            return _command = new RouteCommand(Math.Min(ProbeSpeedMps, tuning.SpeedLimitMps) / tuning.FullSpeedMps, 0, 0, vertical);

        var error = Wrap180(Bearing(fix.Latitude, fix.Longitude, waypoint.Latitude, waypoint.Longitude) - heading);
        var yaw = Math.Clamp(error / tuning.YawFullAtDeg, -1, 1);
        var speed = Math.Min(tuning.SpeedLimitMps, tuning.SpeedLimitMps * DistanceM / tuning.SlowdownM);
        var align = Math.Cos(error * Math.PI / 180);
        // Turn on the spot while facing away; fly while facing it.
        var forward = align > 0.5 ? speed * align / tuning.FullSpeedMps : 0;
        return _command = new RouteCommand(Math.Clamp(forward, 0, 1), 0, yaw, vertical);
    }

    private bool Arrived(RouteFix fix, BowireControlWaypoint target)
        => DistanceM <= tuning.ArrivalToleranceM
           && (target.Altitude is not { } altitude || fix.Altitude is not { } at || Math.Abs(altitude - at) <= tuning.ArrivalToleranceM);

    private double Vertical(RouteFix fix, double? altitude)
    {
        if (altitude is not { } target || fix.Altitude is not { } at) return 0;
        var cap = tuning.FullClimbMps / 2;
        return Math.Clamp((target - at) / ClimbSeconds, -cap, cap) / tuning.FullClimbMps;
    }

    /// <summary>The heading from how the vehicle moved since the last fix, or carried by the turn it was told.</summary>
    private void Estimate(RouteFix fix)
    {
        if (_last is { } last)
        {
            var dt = (fix.At - last.At).TotalSeconds;
            if (dt > 0)
            {
                var speed = Distance(last.Latitude, last.Longitude, fix.Latitude, fix.Longitude) / dt;
                var straight = _command.Forward > 0 && _command.Lateral == 0 && Math.Abs(_command.Yaw) < 0.25;
                if (straight && speed >= tuning.CourseFromSpeedMps)
                    _heading = Bearing(last.Latitude, last.Longitude, fix.Latitude, fix.Longitude);
                else if (_heading is { } h)
                    _heading = Wrap360(h + _command.Yaw * tuning.FullYawDegPerS * dt);
            }
        }
        _last = fix;
    }

    // Distances of a few kilometres: a local flat projection is metres-accurate.
    private static double Distance(double lat1, double lon1, double lat2, double lon2)
    {
        var (north, east) = Offset(lat1, lon1, lat2, lon2);
        return Math.Sqrt(north * north + east * east);
    }

    private static double Bearing(double lat1, double lon1, double lat2, double lon2)
    {
        var (north, east) = Offset(lat1, lon1, lat2, lon2);
        return Wrap360(Math.Atan2(east, north) * 180 / Math.PI);
    }

    private static (double North, double East) Offset(double lat1, double lon1, double lat2, double lon2)
    {
        var mid = (lat1 + lat2) / 2 * Math.PI / 180;
        return ((lat2 - lat1) * MetresPerDegree, (lon2 - lon1) * MetresPerDegree * Math.Cos(mid));
    }

    private static double Wrap360(double degrees) => ((degrees % 360) + 360) % 360;

    private static double Wrap180(double degrees)
    {
        var d = Wrap360(degrees);
        return d > 180 ? d - 360 : d;
    }
}
