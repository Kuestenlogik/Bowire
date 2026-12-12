// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Control.V1;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1207 — where the vehicle is, read out of the messages of a route element's
/// position feeds as the panel reads a feed: dotted paths whose list entries
/// are picked by position, <c>[0]</c>, or by a field, <c>[KeyId=Drone_1]</c>;
/// the latitude feed's filter; its time path, else the time the host received
/// the message.
/// </summary>
internal sealed class RoutePosition(ControlFeed latitude, ControlFeed longitude, ControlFeed? altitude)
{
    /// <summary>The fix a message gives; null when the message is not one the feeds read or lacks the position.</summary>
    public RouteFix? Read(string message, DateTimeOffset receivedAt)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(message);
        }
        catch (JsonException)
        {
            return null;
        }
        if (root is null || !Matches(root, latitude.Match)) return null;
        if (Number(Path(root, latitude.ValuePath)) is not { } lat || Number(Path(root, longitude.ValuePath)) is not { } lon) return null;
        var alt = altitude is null ? null : Number(Path(root, altitude.ValuePath));
        var at = latitude.TimePath.Length > 0 ? TakenAt(Path(root, latitude.TimePath)) : null;
        return new RouteFix(lat, lon, alt, at ?? receivedAt);
    }

    internal static bool Matches(JsonNode root, string filter)
    {
        var eq = filter.IndexOf('=', StringComparison.Ordinal);
        if (filter.Trim().Length == 0 || eq <= 0) return true;
        return Text(Path(root, filter[..eq].Trim())) == filter[(eq + 1)..].Trim();
    }

    /// <summary>A node by a dotted path; null when it is not there.</summary>
    internal static JsonNode? Path(JsonNode? node, string path)
    {
        foreach (var part in path.Split('.'))
        {
            var bracket = part.IndexOf('[', StringComparison.Ordinal);
            var name = bracket < 0 ? part : part[..bracket];
            if (name.Length > 0)
            {
                if (node is not JsonObject obj || !obj.TryGetPropertyValue(name, out node)) return null;
            }
            if (bracket < 0) continue;
            if (!part.EndsWith(']')) return null;
            foreach (var pick in part[(bracket + 1)..^1].Split("]["))
            {
                if (node is not JsonArray list) return null;
                node = Pick(list, pick);
                if (node is null) return null;
            }
        }
        return node;
    }

    private static JsonNode? Pick(JsonArray list, string pick)
    {
        if (int.TryParse(pick, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
            return index < list.Count ? list[index] : null;
        var eq = pick.IndexOf('=', StringComparison.Ordinal);
        if (eq <= 0) return null;
        var (field, wanted) = (pick[..eq], pick[(eq + 1)..]);
        return list.FirstOrDefault(entry => Text(Path(entry, field)) == wanted);
    }

    internal static string? Text(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v => v.ToJsonString(),
        _ => null,
    };

    internal static double? Number(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : null;

    /// <summary>When a message says it was taken: ISO text, or seconds and nanoseconds in any letter case.</summary>
    private static DateTimeOffset? TakenAt(JsonNode? node)
    {
        if (node is JsonValue text && text.TryGetValue<string>(out var iso))
        {
            return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
        }
        if (node is not JsonObject obj) return null;
        double? seconds = null;
        double nanos = 0;
        foreach (var (key, value) in obj)
        {
            if (key.Equals("seconds", StringComparison.OrdinalIgnoreCase)) seconds = NumberOrText(value);
            else if (key.Equals("nanos", StringComparison.OrdinalIgnoreCase) || key.Equals("nanoseconds", StringComparison.OrdinalIgnoreCase))
                nanos = NumberOrText(value) ?? 0;
        }
        return seconds is { } s ? DateTimeOffset.UnixEpoch.AddMilliseconds(s * 1000 + nanos / 1e6) : null;
    }

    // Protobuf JSON writes an int64 as text.
    private static double? NumberOrText(JsonNode? node)
        => Number(node) ?? (Text(node) is { } s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null);
}
