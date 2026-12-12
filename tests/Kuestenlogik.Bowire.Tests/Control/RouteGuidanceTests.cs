// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control;

namespace Kuestenlogik.Bowire.Tests.Control;

/// <summary>
/// #1207 — guidance along a route against a simulated vehicle that does what
/// the sticks say, as the onboardapi digital twin does: forward and lateral
/// move it along and across its heading, yaw turns it, vertical climbs. Time
/// steps are fixed, so every run is the same.
/// </summary>
public sealed class RouteGuidanceTests
{
    // The twin at full deflection: 32 m/s, 90 °/s, 16 m/s.
    private static readonly RouteTuning Twin = new(FullSpeedMps: 32, FullYawDegPerS: 90, FullClimbMps: 16,
        SpeedLimitMps: 12, ArrivalToleranceM: 4, SlowdownM: 25, YawFullAtDeg: 45);

    private const double Step = 0.1;

    /// <summary>A vehicle at a place and a heading that follows the commands exactly.</summary>
    private sealed class Vehicle(double latitude, double longitude, double heading, double altitude = 100)
    {
        public double Latitude = latitude, Longitude = longitude, Heading = heading, Altitude = altitude;
        public double MaxSpeed;

        public void Fly(RouteCommand c, RouteTuning t, double dt)
        {
            var forward = c.Forward * t.FullSpeedMps;
            var lateral = c.Lateral * t.FullSpeedMps;
            MaxSpeed = Math.Max(MaxSpeed, Math.Sqrt(forward * forward + lateral * lateral));
            var h = Heading * Math.PI / 180;
            var north = (forward * Math.Cos(h) - lateral * Math.Sin(h)) * dt;
            var east = (forward * Math.Sin(h) + lateral * Math.Cos(h)) * dt;
            Latitude += north / 111_320.0;
            Longitude += east / (111_320.0 * Math.Cos(Latitude * Math.PI / 180));
            Heading = ((Heading + c.Yaw * t.FullYawDegPerS * dt) % 360 + 360) % 360;
            Altitude += c.Vertical * t.FullClimbMps * dt;
        }
    }

    private static (List<int> Reached, RouteCommand Last, double Seconds) Fly(RouteGuidance guidance, Vehicle vehicle, double limitSeconds = 300)
    {
        var start = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        var reached = new List<int>();
        var active = guidance.Active;
        var last = default(RouteCommand);
        var t = 0.0;
        while (!guidance.Done && t < limitSeconds)
        {
            last = guidance.Step(new RouteFix(vehicle.Latitude, vehicle.Longitude, vehicle.Altitude, start.AddSeconds(t)));
            if (guidance.Active != active) { reached.Add(active); active = guidance.Active; }
            vehicle.Fly(last, Twin, Step);
            t += Step;
        }
        return (reached, last, t);
    }

    private static BowireControlWaypoint North(double metres, double east = 0, double? altitude = null)
        => new(47.05 + metres / 111_320.0, 8.31 + east / (111_320.0 * Math.Cos(47.05 * Math.PI / 180)), altitude);

    [Fact]
    public void FliesEveryWaypointInOrder_AndStopsAtTheEnd()
    {
        var guidance = new RouteGuidance([North(80), North(80, 80), North(0, 80)], Twin);

        var (reached, last, seconds) = Fly(guidance, new Vehicle(47.05, 8.31, heading: 0));

        Assert.True(guidance.Done, $"not done after {seconds:0} s");
        Assert.Equal([0, 1, 2], reached);
        Assert.Equal(default, last);
    }

    [Fact]
    public void StartingFacingAway_ItFindsItsHeadingAndStillArrives()
    {
        // The twin reports no attitude: guidance learns the heading from how the vehicle moves.
        var guidance = new RouteGuidance([North(60)], Twin);

        var (reached, _, seconds) = Fly(guidance, new Vehicle(47.05, 8.31, heading: 200));

        Assert.True(guidance.Done, $"not done after {seconds:0} s");
        Assert.Equal([0], reached);
    }

    [Fact]
    public void NeverFliesFasterThanTheSpeedLimit()
    {
        var guidance = new RouteGuidance([North(200)], Twin);
        var vehicle = new Vehicle(47.05, 8.31, heading: 0);

        Fly(guidance, vehicle);

        Assert.InRange(vehicle.MaxSpeed, 0.1, Twin.SpeedLimitMps + 1e-9);
    }

    [Fact]
    public void ClimbsToAWaypointsAltitude_AndKeepsItsOwnWhereNoneIsGiven()
    {
        var climbing = new Vehicle(47.05, 8.31, heading: 0, altitude: 100);
        Fly(new RouteGuidance([North(40, altitude: 130)], Twin), climbing);
        Assert.InRange(climbing.Altitude, 126, 134);

        var level = new Vehicle(47.05, 8.31, heading: 0, altitude: 100);
        Fly(new RouteGuidance([North(40)], Twin), level);
        Assert.Equal(100, level.Altitude, 6);
    }

    [Fact]
    public void AnEmptyRoute_IsDoneAtOnce_AndCommandsNothing()
    {
        var guidance = new RouteGuidance([], Twin);

        var command = guidance.Step(new RouteFix(47.05, 8.31, null, DateTimeOffset.UnixEpoch));

        Assert.True(guidance.Done);
        Assert.Equal(default, command);
    }
}
