// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json.Nodes;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1228: what a feed derives from what it reads (a value's rate, the ground
/// speed and course from successive positions), computed on the server
/// exactly as the panel computes it in the browser (<c>bowireControlDerive</c>
/// and <c>bowireControlTakenAt</c> in control-derive.js and control-feeds.js),
/// so a session the server holds reports what the instrument would show. Both
/// are held to the same cases by <c>Fixtures/control/derive-cases.json</c>.
/// </summary>
/// <remarks>
/// Each derivation is taken over a window of time, not over two neighbouring
/// messages: a stream that reports 60 times a second would make it jitter.
/// Between windows it keeps the last value taken.
/// </remarks>
internal static class FeedDerivation
{
    public const string Rate = "rate";
    public const string GroundSpeed = "ground_speed";
    public const string Course = "course";

    /// <summary>The time (ms) a derivation is taken over, as <c>BOWIRE_CONTROL_DERIVE_WINDOW_MS</c>.</summary>
    public const double WindowMs = 500;

    /// <summary>The mean earth radius (m).</summary>
    private const double EarthRadiusM = 6371008.8;

    /// <summary>Closer than this (m), a position has not moved: a hovering drone has no course.</summary>
    private const double HoverM = 0.05;

    /// <summary>The derivations the panel knows.</summary>
    public static bool IsKnown(string derive) => derive is Rate or GroundSpeed or Course;

    /// <summary>Whether <paramref name="derive"/> reads a position (latitude and longitude) rather than one value.</summary>
    public static bool ReadsPosition(string derive) => derive is GroundSpeed or Course;

    /// <summary>One sample: when (ms), and the value or the position. A part that is not a number is null.</summary>
    public readonly record struct Sample(double At, double? Value = null, double? Lat = null, double? Lon = null);

    /// <summary>What a derivation keeps between samples: the sample it measures from, and the value shown.</summary>
    public sealed record State(Sample Anchor, double? Value);

    /// <summary>
    /// One sample through a derivation. Returns the state to keep for the next
    /// sample and the value to show; null until there is one.
    /// </summary>
    public static (State? State, double? Value) Derive(string derive, State? state, Sample sample)
    {
        if (string.IsNullOrEmpty(derive)) return (null, sample.Value);
        var usable = ReadsPosition(derive)
            ? IsNumber(sample.Lat) && IsNumber(sample.Lon)
            : IsNumber(sample.Value);
        var shown = state?.Value;
        if (!usable || !double.IsFinite(sample.At)) return (state, shown);
        if (state is null) return (new State(sample, null), null);
        var anchor = state.Anchor;
        var dt = sample.At - anchor.At;
        if (dt < WindowMs) return (state, shown);
        double? value;
        if (derive == Rate)
        {
            value = (sample.Value!.Value - anchor.Value!.Value) / (dt / 1000);
        }
        else
        {
            var (distance, course) = Leg(anchor.Lat!.Value, anchor.Lon!.Value, sample.Lat!.Value, sample.Lon!.Value);
            if (derive == GroundSpeed) value = distance / (dt / 1000);
            else value = distance < HoverM ? shown : course;
        }
        return (new State(sample, value), value);
    }

    /// <summary>Distance (m) and initial course (degrees from north, clockwise) between two positions, on a sphere.</summary>
    internal static (double Distance, double Course) Leg(double lat1, double lon1, double lat2, double lon2)
    {
        var p1 = Radians(lat1);
        var p2 = Radians(lat2);
        var dp = p2 - p1;
        var dl = Radians(lon2 - lon1);
        var a = Math.Sin(dp / 2) * Math.Sin(dp / 2) + Math.Cos(p1) * Math.Cos(p2) * Math.Sin(dl / 2) * Math.Sin(dl / 2);
        var distance = 2 * EarthRadiusM * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        var y = Math.Sin(dl) * Math.Cos(p2);
        var x = Math.Cos(p1) * Math.Sin(p2) - Math.Sin(p1) * Math.Cos(p2) * Math.Cos(dl);
        var course = ((Math.Atan2(y, x) * 180 / Math.PI) + 360) % 360;
        return (distance, course);
    }

    /// <summary>
    /// When a message says it was taken (ms since the epoch), from what a
    /// feed's time path reads: ISO 8601 text, or seconds and nanoseconds in any
    /// letter case (numbers or numeric text). Null when it says nothing usable.
    /// Text without an offset is read as UTC.
    /// </summary>
    public static double? TakenAt(JsonNode? value)
    {
        switch (value)
        {
            case JsonValue v when v.TryGetValue<string>(out var text):
                return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var when)
                    ? when.ToUnixTimeMilliseconds()   // whole milliseconds, as Date.parse
                    : null;
            case JsonObject o:
                double? seconds = null;
                double nanos = 0;
                foreach (var (key, part) in o)
                {
                    if (string.Equals(key, "seconds", StringComparison.OrdinalIgnoreCase)) seconds = Number(part);
                    else if (string.Equals(key, "nanos", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(key, "nanoseconds", StringComparison.OrdinalIgnoreCase)) nanos = Number(part) ?? 0;
                }
                return seconds is { } s ? s * 1000 + nanos / 1e6 : null;
            default:
                return null;
        }
    }

    /// <summary>A JSON number as a finite double; null for anything else (the browser's <c>typeof v === 'number'</c>).</summary>
    public static double? NumberOf(JsonNode? node)
        => node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number && v.TryGetValue<double>(out var d) && double.IsFinite(d)
            ? d
            : null;

    /// <summary>A number or numeric text, as the browser's <c>Number(v)</c> reads it for seconds and nanos.</summary>
    private static double? Number(JsonNode? node)
    {
        if (NumberOf(node) is { } d) return d;
        if (node is JsonValue v && v.TryGetValue<string>(out var text)
            && double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
            return parsed;
        return null;
    }

    private static bool IsNumber(double? v) => v is { } d && double.IsFinite(d);

    private static double Radians(double degrees) => degrees * Math.PI / 180;
}
