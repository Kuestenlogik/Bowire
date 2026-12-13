// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1223: a feed's value path and filter, read on the server exactly as the
/// panel reads them in the browser (<c>bowireControlReadPath</c>,
/// <c>bowireControlMatches</c> in control-feeds.js), so the check finds what
/// the instrument will show. Dotted names; <c>[n]</c> picks a list entry by
/// position, <c>[Field=value]</c> the first entry whose field reads so.
/// </summary>
internal static partial class FeedPath
{
    [GeneratedRegex(@"^([^\[\]]*)((?:\[[^\]]+\])*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Segment();

    /// <summary>The value at <paramref name="path"/>; false when a name or entry is not there. JSON null is a value.</summary>
    public static bool TryRead(JsonNode? root, string path, out JsonNode? value)
    {
        value = null;
        var current = root;
        foreach (var part in (path ?? "").Split('.'))
        {
            var m = Segment().Match(part);
            if (!m.Success) return false;
            if (m.Groups[1].Value is { Length: > 0 } name)
            {
                if (current is not JsonObject o || !o.TryGetPropertyValue(name, out current)) return false;
            }
            var picks = m.Groups[2].Value;
            if (picks.Length == 0) continue;
            foreach (var pick in picks[1..^1].Split("]["))
            {
                if (current is not JsonArray list || !TryPick(list, pick, out current)) return false;
            }
        }
        value = current;
        return true;
    }

    /// <summary>Whether a message is one the feed reads: its filter "KeyId=Drone_1", or every message without one.</summary>
    public static bool Matches(JsonNode? message, string? match)
    {
        var filter = (match ?? "").Trim();
        var eq = filter.IndexOf('=', StringComparison.Ordinal);
        if (eq <= 0) return true;
        return TryRead(message, filter[..eq].Trim(), out var value) && Text(value) == filter[(eq + 1)..].Trim();
    }

    /// <summary>A value as the browser's <c>String(value)</c> writes it, for picks and filters.</summary>
    public static string Text(JsonNode? value) => value switch
    {
        null => "null",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<double>(out var d) => d.ToString(CultureInfo.InvariantCulture),
        JsonValue v => v.ToJsonString(),
        JsonArray a => string.Join(',', a.Select(Text)),
        _ => "[object Object]",
    };

    private static bool TryPick(JsonArray list, string pick, out JsonNode? entry)
    {
        entry = null;
        if (pick.All(char.IsAsciiDigit))
        {
            if (!int.TryParse(pick, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= list.Count) return false;
            entry = list[index];
            return true;
        }
        var eq = pick.IndexOf('=', StringComparison.Ordinal);
        if (eq <= 0) return false;
        var field = pick[..eq];
        var wanted = pick[(eq + 1)..];
        foreach (var candidate in list)
        {
            if (TryRead(candidate, field, out var v) && Text(v) == wanted)
            {
                entry = candidate;
                return true;
            }
        }
        return false;
    }
}
