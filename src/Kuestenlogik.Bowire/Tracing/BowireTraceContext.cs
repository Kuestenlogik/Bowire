// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using System.Text.Json;

namespace Kuestenlogik.Bowire.Tracing;

/// <summary>
/// #1052 — the W3C trace context (<c>traceparent</c>) as Bowire reads and
/// writes it. A call carries it as a header or metadata entry; a stream frame
/// carries it as a field tagged <c>trace.parent</c>, by default a top-level
/// <c>traceparent</c> that a plugin copies from wherever its protocol keeps
/// it (MQTT v5 user properties, Kafka headers, actor message metadata).
/// </summary>
public static class BowireTraceContext
{
    /// <summary>The header, metadata key and frame field name: <c>traceparent</c>.</summary>
    public const string HeaderName = "traceparent";

    /// <summary>
    /// The trace id and span id of a <c>traceparent</c> value
    /// (<c>00-&lt;32 hex&gt;-&lt;16 hex&gt;-&lt;2 hex&gt;</c>); false for
    /// anything else, an all-zero id included.
    /// </summary>
    public static bool TryParse(string? value, out string traceId, out string spanId)
    {
        traceId = spanId = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var parts = value.Trim().Split('-');
        if (parts.Length < 4) return false;
        if (!IsHex(parts[0], 2) || !IsHex(parts[1], 32) || !IsHex(parts[2], 16) || !IsHex(parts[3], 2)) return false;
        if (parts[0] == "ff" || parts[1].All(c => c == '0') || parts[2].All(c => c == '0')) return false;
        traceId = NormalizeId(parts[1]);
        spanId = NormalizeId(parts[2]);
        return true;
    }

    /// <summary>A fresh <c>traceparent</c> for a call that starts a trace: a new trace id, a new span id, sampled.</summary>
    public static string NewTraceParent() =>
        $"00-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}-01";

    /// <summary>The <c>traceparent</c> entry of a header or metadata map, its name matched without regard to case.</summary>
    public static string? Find(IEnumerable<KeyValuePair<string, string>>? metadata)
    {
        if (metadata is null) return null;
        foreach (var (name, value) in metadata)
        {
            if (string.Equals(name, HeaderName, StringComparison.OrdinalIgnoreCase)) return value;
        }
        return null;
    }

    /// <summary>The trace id of a header or metadata map, or null when it carries no valid <c>traceparent</c>.</summary>
    public static string? TraceIdOf(IEnumerable<KeyValuePair<string, string>>? metadata) =>
        TryParse(Find(metadata), out var traceId, out _) ? traceId : null;

    /// <summary>
    /// The <c>traceparent</c> a frame carries: at one of <paramref name="paths"/>
    /// (the frame's <c>trace.parent</c> annotations, <c>$.a.b</c> form), else
    /// at the top-level <c>traceparent</c> field.
    /// </summary>
    public static string? FindInFrame(string? frameJson, IEnumerable<string>? paths = null)
    {
        if (string.IsNullOrWhiteSpace(frameJson)) return null;
        var text = frameJson.AsSpan().TrimStart();
        if (text.Length == 0 || text[0] != '{') return null;
        try
        {
            using var doc = JsonDocument.Parse(frameJson);
            foreach (var path in paths ?? [])
            {
                if (Resolve(doc.RootElement, path) is { } atPath && TryParse(atPath, out _, out _)) return atPath;
            }
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, HeaderName, StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == JsonValueKind.String)
                {
                    return prop.Value.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON after all: a frame without a trace context.
        }
        return null;
    }

    private static string? Resolve(JsonElement root, string path)
    {
        var current = root;
        foreach (var segment in path.TrimStart('$').Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current)) return null;
        }
        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    /// <summary>
    /// A trace or span id in the form W3C writes it: lower-case hex. Ids
    /// are compared in this form, so an upper-case one from a lenient
    /// producer still finds its trace.
    /// </summary>
    public static string NormalizeId(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return string.Create(id.Length, id, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = c is >= 'A' and <= 'F' ? (char)(c + ('a' - 'A')) : c;
            }
        });
    }

    private static bool IsHex(string s, int length) =>
        s.Length == length && s.All(Uri.IsHexDigit);
}
