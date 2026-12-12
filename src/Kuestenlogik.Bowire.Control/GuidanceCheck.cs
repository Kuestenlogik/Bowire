// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Kuestenlogik.Bowire.Control.V1;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1207 — whether guidance can fly: forward and yaw moved, every input one the
/// panel has, the vehicle's answer and the limits positive. Saving a cockpit and
/// starting a flight check the same.
/// </summary>
internal static class GuidanceCheck
{
    /// <summary>What keeps it from flying, or null.</summary>
    public static string? Problem(ControlGuidance g, IReadOnlySet<string> inputs)
    {
        if (g.Forward is null || g.Forward.Input.Length == 0) return "it needs a forward input";
        if (g.Yaw is null || g.Yaw.Input.Length == 0) return "it needs a yaw input";
        foreach (var (name, axis) in new[] { ("forward", g.Forward), ("lateral", g.Lateral), ("yaw", g.Yaw), ("vertical", g.Vertical) })
        {
            if (axis is null || axis.Input.Length == 0) continue;
            if (!inputs.Contains(axis.Input))
                return $"its {name} input '{axis.Input}' is none of the panel's ({string.Join(", ", inputs.Order(StringComparer.Ordinal))})";
        }
        var positive = new List<(string, double)>
        {
            ("full speed", g.FullSpeedMps), ("full yaw rate", g.FullYawDegPerS), ("speed limit", g.SpeedLimitMps),
            ("arrival tolerance", g.ArrivalToleranceM), ("slowdown distance", g.SlowdownM), ("full-yaw heading error", g.YawFullAtDeg),
        };
        if (g.Vertical is { Input.Length: > 0 }) positive.Add(("full climb rate", g.FullClimbMps));
        foreach (var (name, value) in positive)
        {
            if (!double.IsFinite(value) || value <= 0)
                return $"its {name} ({value.ToString(CultureInfo.InvariantCulture)}) must be above 0";
        }
        return null;
    }

    /// <summary>The tuning guidance flies with.</summary>
    public static RouteTuning Tuning(ControlGuidance g) => new(g.FullSpeedMps, g.FullYawDegPerS, g.FullClimbMps,
        g.SpeedLimitMps, g.ArrivalToleranceM, g.SlowdownM, g.YawFullAtDeg);
}
