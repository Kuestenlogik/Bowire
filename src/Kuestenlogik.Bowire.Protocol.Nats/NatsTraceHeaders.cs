// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using NATS.Client.Core;

namespace Kuestenlogik.Bowire.Protocol.Nats;

/// <summary>
/// #1125 — the W3C trace context on NATS. NATS carries it in message
/// headers (<c>traceparent</c>, <c>tracestate</c>): a publish or request
/// sends the call's, and a received message's headers land in its frame,
/// its <c>traceparent</c> as the frame's top-level <c>traceparent</c> field,
/// the frame-semantics convention for a trace context (#1052).
/// </summary>
internal static class NatsTraceHeaders
{
    private static readonly string[] s_names = ["traceparent", "tracestate"];

    /// <summary>The call's trace context as message headers, or null when it has none.</summary>
    public static NatsHeaders? From(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null) return null;
        NatsHeaders? headers = null;
        foreach (var (name, value) in metadata)
        {
            if (string.IsNullOrEmpty(value)) continue;
            var known = s_names.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (known is null) continue;
            headers ??= [];
            headers[known] = value;
        }
        return headers;
    }

    /// <summary>A received message's headers (the last value wins for a repeated name), or null when it has none.</summary>
    public static Dictionary<string, string>? Of(NatsHeaders? headers)
    {
        if (headers is not { Count: > 0 }) return null;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, values) in headers)
        {
            if (values.Count > 0) map[name] = values[values.Count - 1] ?? string.Empty;
        }
        return map.Count > 0 ? map : null;
    }

    /// <summary>The <c>traceparent</c> among <paramref name="headers"/>, its name matched without regard to case.</summary>
    public static string? TraceParentOf(Dictionary<string, string>? headers) =>
        headers?.FirstOrDefault(h => string.Equals(h.Key, "traceparent", StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>
    /// A core subscription's frame. The <c>headers</c> and the
    /// <c>traceparent</c> are there only for a message that has headers,
    /// so a frame without them stays as it was.
    /// </summary>
    public static Dictionary<string, object?> Frame(string subject, string payload, string? replyTo, int bytes, NatsHeaders? natsHeaders)
    {
        var frame = new Dictionary<string, object?>
        {
            ["subject"] = subject,
            ["payload"] = payload,
            ["reply_to"] = replyTo,
            ["bytes"] = bytes,
        };
        AddTrace(frame, natsHeaders);
        return frame;
    }

    /// <summary>Add a message's headers and its <c>traceparent</c> to a frame, when it has any.</summary>
    public static void AddTrace(Dictionary<string, object?> frame, NatsHeaders? natsHeaders)
    {
        if (Of(natsHeaders) is not { } headers) return;
        frame["headers"] = headers;
        if (TraceParentOf(headers) is { } traceParent) frame["traceparent"] = traceParent;
    }
}
