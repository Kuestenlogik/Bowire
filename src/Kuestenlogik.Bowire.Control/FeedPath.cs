// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1223: a feed's value path and filter, read on the server exactly as the
/// panel reads them in the browser (<c>bowireControlReadPath</c>,
/// <c>bowireControlMatches</c> in control-feeds.js), so the check finds what
/// the instrument will show. Dotted names; <c>[n]</c> picks a list entry by
/// position, <c>[Field=value]</c> the first entry whose field reads so. A dot
/// inside a pick belongs to the value: <c>[Name=WhepUri.Daylight]</c>.
/// </summary>
/// <remarks>
/// #1245: a pick's value may name another value of the same element in
/// braces, <c>[Name=WhepUri.{channel}]</c>: the element's current
/// <c>channel</c> goes there. While that value is not known, the placeholder
/// matches any text, so the first entry that fits the rest is read.
/// </remarks>
internal static partial class FeedPath
{
    [GeneratedRegex(@"^([^\[\]]*)((?:\[[^\]]+\])*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Segment();

    [GeneratedRegex(@"\{([A-Za-z0-9_-]+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    /// <summary>The value at <paramref name="path"/>; false when a name or entry is not there. JSON null is a value.</summary>
    public static bool TryRead(JsonNode? root, string path, out JsonNode? value) => TryRead(root, path, null, out value);

    /// <summary>
    /// #1245: the value at <paramref name="path"/>, its placeholders filled
    /// from <paramref name="values"/> (the element's values as text); an
    /// unknown one matches any text.
    /// </summary>
    public static bool TryRead(JsonNode? root, string path, IReadOnlyDictionary<string, string>? values, out JsonNode? value)
    {
        value = null;
        var current = root;
        foreach (var part in Parts(path ?? ""))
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
                if (current is not JsonArray list || !TryPick(list, pick, values, out current)) return false;
            }
        }
        value = current;
        return true;
    }

    /// <summary>#1245: the names of the values a path's placeholders refer to.</summary>
    public static IReadOnlyList<string> Placeholders(string? path)
        => [.. Placeholder().Matches(path ?? "").Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal)];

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

    /// <summary>#1245: the path split at its dots, but not at a dot inside a pick.</summary>
    private static List<string> Parts(string path)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        foreach (var c in path)
        {
            if (c == '[') depth++;
            else if (c == ']') depth = Math.Max(0, depth - 1);
            if (c == '.' && depth == 0)
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }
        parts.Add(current.ToString());
        return parts;
    }

    private static bool TryPick(JsonArray list, string pick, IReadOnlyDictionary<string, string>? values, out JsonNode? entry)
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
        var wanted = Wanted(pick[(eq + 1)..], values);
        foreach (var candidate in list)
        {
            if (TryRead(candidate, field, values, out var v) && wanted(Text(v)))
            {
                entry = candidate;
                return true;
            }
        }
        return false;
    }

    /// <summary>#1245: what a pick's value accepts: the text itself, or with placeholders filled, an unknown one matching anything.</summary>
    private static Func<string, bool> Wanted(string wanted, IReadOnlyDictionary<string, string>? values)
    {
        if (!wanted.Contains('{', StringComparison.Ordinal)) return text => text == wanted;
        var pattern = new StringBuilder("^");
        var last = 0;
        foreach (Match m in Placeholder().Matches(wanted))
        {
            pattern.Append(Regex.Escape(wanted[last..m.Index]));
            pattern.Append(values is not null && values.TryGetValue(m.Groups[1].Value, out var known)
                ? Regex.Escape(known)
                : "[\\s\\S]*");
            last = m.Index + m.Length;
        }
        pattern.Append(Regex.Escape(wanted[last..])).Append('$');
        var regex = new Regex(pattern.ToString(), RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return regex.IsMatch;
    }
}
