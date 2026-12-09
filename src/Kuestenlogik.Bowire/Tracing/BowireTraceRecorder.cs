// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Semantics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Tracing;

/// <summary>
/// #1052 — how the invoke endpoints take part in tracing: a call that brings
/// no trace context gets one (<c>Bowire:Traces:StampCalls</c>, on by
/// default), so the request can be followed through the systems it reaches;
/// and every call and every frame with a trace context lands in the
/// <see cref="BowireTraceLog"/>.
/// </summary>
internal static class BowireTraceRecorder
{
    /// <summary>
    /// <paramref name="metadata"/> with a <c>traceparent</c>: the caller's,
    /// or a fresh one when stamping is on. The second value is the
    /// <c>traceparent</c> the call goes out with, if any.
    /// </summary>
    public static (Dictionary<string, string>? Metadata, string? TraceParent) Stamp(
        HttpContext ctx, Dictionary<string, string>? metadata)
        => Stamp(ctx.RequestServices, metadata);

    /// <inheritdoc cref="Stamp(HttpContext, Dictionary{string, string}?)"/>
    public static (Dictionary<string, string>? Metadata, string? TraceParent) Stamp(
        IServiceProvider services, Dictionary<string, string>? metadata)
    {
        var existing = BowireTraceContext.Find(metadata);
        if (existing is not null) return (metadata, existing);
        var config = services.GetService<IConfiguration>();
        if (config?.GetValue("Bowire:Traces:StampCalls", true) == false) return (metadata, null);
        var stamped = metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        var traceParent = BowireTraceContext.NewTraceParent();
        stamped[BowireTraceContext.HeaderName] = traceParent;
        return (stamped, traceParent);
    }

    /// <summary>
    /// Log a call under the trace it went out with, or else the one its
    /// response names. Returns the trace id, or null when it has none.
    /// </summary>
    public static string? Call(
        HttpContext ctx, string? traceParent, IEnumerable<KeyValuePair<string, string>>? responseMetadata,
        string protocol, string service, string method, string? serverUrl,
        long startedAtMs, long? durationMs, string? status, string? response)
        => Call(ctx.RequestServices, traceParent, responseMetadata, protocol, service, method, serverUrl,
            startedAtMs, durationMs, status, response);

    /// <inheritdoc cref="Call(HttpContext, string?, IEnumerable{KeyValuePair{string, string}}?, string, string, string, string?, long, long?, string?, string?)"/>
    public static string? Call(
        IServiceProvider services, string? traceParent, IEnumerable<KeyValuePair<string, string>>? responseMetadata,
        string protocol, string service, string method, string? serverUrl,
        long startedAtMs, long? durationMs, string? status, string? response)
    {
        string? traceId = null, spanId = null;
        if (BowireTraceContext.TryParse(traceParent, out var t, out var s)) (traceId, spanId) = (t, s);
        else if (BowireTraceContext.TryParse(BowireTraceContext.Find(responseMetadata), out t, out s)) (traceId, spanId) = (t, s);
        if (traceId is null) return null;
        BowireTraceLog.For(services).Add(new BowireTraceEntry(
            0, traceId, spanId, null, "call", protocol, service, method, serverUrl,
            startedAtMs, durationMs, status, response));
        return traceId;
    }

    /// <summary>
    /// Log a stream frame that carries a trace context, at a field tagged
    /// <c>trace.parent</c> or the top-level <c>traceparent</c>. Returns its
    /// trace id, or null when the frame carries none.
    /// </summary>
    public static string? Frame(
        HttpContext ctx, IAnnotationStore? annotations, string protocol, string service, string method,
        string? serverUrl, string? frameJson)
        => Frame(ctx.RequestServices, annotations, protocol, service, method, serverUrl, frameJson);

    /// <inheritdoc cref="Frame(HttpContext, IAnnotationStore?, string, string, string, string?, string?)"/>
    public static string? Frame(
        IServiceProvider services, IAnnotationStore? annotations, string protocol, string service, string method,
        string? serverUrl, string? frameJson)
    {
        var paths = annotations?.EnumerateEffective()
            .Where(a => a.Semantic == BuiltInSemanticTags.TraceParent
                && string.Equals(a.Key.ServiceId, service, StringComparison.Ordinal)
                && string.Equals(a.Key.MethodId, method, StringComparison.Ordinal))
            .Select(a => a.Key.JsonPath)
            .ToList();
        if (!BowireTraceContext.TryParse(BowireTraceContext.FindInFrame(frameJson, paths), out var traceId, out var spanId))
            return null;
        BowireTraceLog.For(services).Add(new BowireTraceEntry(
            0, traceId, spanId, null, "frame", protocol, service, method, serverUrl,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, null, frameJson));
        return traceId;
    }
}
