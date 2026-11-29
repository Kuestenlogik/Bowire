// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kuestenlogik.Bowire.Mock.State;

/// <summary>
/// A collection read over a bucket (#1096): filter, sort, page.
/// </summary>
/// <remarks>
/// <para>Query parameters, in the shape json-server and Mockoon users know:</para>
/// <list type="bullet">
///   <item><c>field=value</c> — equal; <c>field_op=value</c> with <c>op</c> one of
///   <c>eq</c>, <c>ne</c>, <c>gt</c>, <c>gte</c>, <c>lt</c>, <c>lte</c>, <c>like</c>
///   (contains, ignoring case), <c>start</c>, <c>end</c>. <c>field</c> may be a dotted
///   path into the record (<c>address.city</c>). Several values of one parameter
///   match any of them; different parameters must all match.</item>
///   <item><c>_sort=a,b</c> with <c>_order=asc,desc</c> — by those fields, ascending
///   unless said otherwise.</item>
///   <item><c>_page</c> (from 1) and <c>_limit</c> — one page; without <c>_limit</c>
///   every match.</item>
/// </list>
/// <para>
/// Values compare as numbers when both sides read as numbers, else as text.
/// </para>
/// </remarks>
internal static class MockCollectionQuery
{
    private static readonly string[] Operators = ["eq", "ne", "gte", "gt", "lte", "lt", "like", "start", "end"];

    /// <summary>The outcome of a read: the page, and the counts for the headers.</summary>
    public sealed record Result(IReadOnlyList<JsonNode?> Page, int Total, int Filtered);

    /// <summary>Read <paramref name="records"/> as <paramref name="query"/> asks.</summary>
    public static Result Apply(JsonArray records, IEnumerable<KeyValuePair<string, IReadOnlyList<string>>> query)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(query);

        var filters = new List<(string Path, string Op, IReadOnlyList<string> Values)>();
        string? sort = null, order = null, page = null, limit = null;
        foreach (var (key, values) in query)
        {
            if (values.Count == 0) continue;
            switch (key)
            {
                case "_sort": sort = values[0]; continue;
                case "_order": order = values[0]; continue;
                case "_page": page = values[0]; continue;
                case "_limit": limit = values[0]; continue;
            }
            if (key.StartsWith('_')) continue;   // reserved for later controls
            var (path, op) = SplitOperator(key);
            filters.Add((path, op, values));
        }

        var matches = records.Where(r => filters.All(f => f.Values.Any(v => Matches(Resolve(r, f.Path), f.Op, v)))).ToList();
        if (!string.IsNullOrWhiteSpace(sort)) matches = Sort(matches, sort, order);

        var filtered = matches.Count;
        if (int.TryParse(limit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size) && size >= 0)
        {
            var number = int.TryParse(page, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p > 1 ? p : 1;
            matches = matches.Skip((int)Math.Min(int.MaxValue, (long)(number - 1) * size)).Take(size).ToList();
        }
        return new Result(matches, records.Count, filtered);
    }

    internal static (string Path, string Op) SplitOperator(string key)
    {
        foreach (var op in Operators)
        {
            var suffix = "_" + op;
            if (key.Length > suffix.Length && key.EndsWith(suffix, StringComparison.Ordinal))
                return (key[..^suffix.Length], op);
        }
        return (key, "eq");
    }

    /// <summary>The value at a dotted path in a record, or null.</summary>
    internal static JsonNode? Resolve(JsonNode? record, string path)
    {
        var node = record;
        foreach (var segment in path.Split('.'))
        {
            node = node switch
            {
                JsonObject o => o.TryGetPropertyValue(segment, out var v) ? v : null,
                JsonArray a when int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < a.Count => a[i],
                _ => null,
            };
            if (node is null) return null;
        }
        return node;
    }

    private static string? Text(JsonNode? value) => value?.GetValueKind() switch
    {
        null => null,
        JsonValueKind.String => value.GetValue<string>(),
        JsonValueKind.Object or JsonValueKind.Array => value.ToJsonString(),
        JsonValueKind.Null => null,
        _ => value.ToJsonString(),   // numbers and booleans in their JSON form
    };

    private static bool Matches(JsonNode? field, string op, string wanted)
    {
        var text = Text(field);
        if (op == "ne") return !Equal(text, wanted);
        if (text is null) return false;
        return op switch
        {
            "eq" => Equal(text, wanted),
            "like" => text.Contains(wanted, StringComparison.OrdinalIgnoreCase),
            "start" => text.StartsWith(wanted, StringComparison.OrdinalIgnoreCase),
            "end" => text.EndsWith(wanted, StringComparison.OrdinalIgnoreCase),
            "gt" => Compare(text, wanted) > 0,
            "gte" => Compare(text, wanted) >= 0,
            "lt" => Compare(text, wanted) < 0,
            "lte" => Compare(text, wanted) <= 0,
            _ => false,
        };
    }

    private static bool Equal(string? text, string wanted) =>
        text is not null && (string.Equals(text, wanted, StringComparison.Ordinal)
            || (TryNumber(text, out var a) && TryNumber(wanted, out var b) && a == b));

    private static int Compare(string? a, string? b)
    {
        if (a is null || b is null) return a is null ? (b is null ? 0 : -1) : 1;
        if (TryNumber(a, out var x) && TryNumber(b, out var y)) return x.CompareTo(y);
        return string.Compare(a, b, StringComparison.Ordinal);
    }

    private static bool TryNumber(string s, out double value) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static List<JsonNode?> Sort(List<JsonNode?> records, string sort, string? order)
    {
        var fields = sort.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var orders = (order ?? "").Split(',', StringSplitOptions.TrimEntries);
        IOrderedEnumerable<JsonNode?>? sorted = null;
        for (var i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            var descending = i < orders.Length && string.Equals(orders[i], "desc", StringComparison.OrdinalIgnoreCase);
            var comparer = Comparer<string?>.Create(Compare);
            Func<JsonNode?, string?> key = r => Text(Resolve(r, field));
            sorted = sorted is null
                ? (descending ? records.OrderByDescending(key, comparer) : records.OrderBy(key, comparer))
                : (descending ? sorted.ThenByDescending(key, comparer) : sorted.ThenBy(key, comparer));
        }
        return sorted?.ToList() ?? records;
    }
}
