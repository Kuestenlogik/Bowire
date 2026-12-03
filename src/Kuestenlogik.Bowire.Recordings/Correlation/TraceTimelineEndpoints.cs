// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.Tracing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Recordings.Correlation;

/// <summary>
/// #1052 — one trace on the correlated timeline (#539):
/// <c>GET {basePath}/api/traces/{traceId}/timeline</c> reads everything the
/// <see cref="BowireTraceLog"/> holds of the trace — calls, frames, OTLP
/// spans — as the steps of a recording, one lane per protocol, and runs the
/// same analysis a saved recording gets, keyed on the trace id.
/// </summary>
internal static class TraceTimelineEndpoints
{
    private static readonly JsonSerializerOptions s_json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static IEndpointRouteBuilder MapBowireTraceTimelineEndpoints(this IEndpointRouteBuilder endpoints, string basePath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet($"{basePath}/api/traces/{{traceId}}/timeline", (string traceId, HttpContext ctx) =>
        {
            if (!BowireTraceContext.TryParse($"00-{traceId}-0000000000000001-01", out var id, out _))
                return Results.Json(new { error = "A trace id is 32 hex digits, not all zero." }, s_json, statusCode: 400);
            var entries = BowireTraceLog.For(ctx.RequestServices).All(id);
            var recording = RecordingOf(id, entries);
            var timeline = RecordingCorrelationAnalyzer.Analyze(recording,
                new RecordingCorrelationKey(BowireTraceContext.HeaderName, id, RecordingCorrelationKey.SourceHeader));
            return Results.Json(new { recording, timeline }, s_json);
        }).ExcludeFromDescription();
        return endpoints;
    }

    /// <summary>
    /// The entries of one trace as a recording: each call, frame and span a
    /// step on its protocol's lane, carrying the trace context it was seen with.
    /// </summary>
    internal static BowireRecording RecordingOf(string traceId, IReadOnlyList<BowireTraceEntry> entries)
    {
        var recording = new BowireRecording
        {
            Id = "trace-" + traceId,
            Name = "Trace " + traceId,
            Description = "Everything this Bowire saw of the trace: calls, frames and OTLP spans.",
        };
        foreach (var entry in entries.OrderBy(e => e.StartedAtMs).ThenBy(e => e.Sequence))
        {
            recording.Steps.Add(new BowireRecordingStep
            {
                Id = entry.Kind + "-" + entry.Sequence.ToString(CultureInfo.InvariantCulture),
                CapturedAt = entry.StartedAtMs,
                Protocol = entry.Protocol,
                Service = entry.Service,
                Method = entry.Method,
                MethodType = entry.Kind switch { "frame" => "Frame", "span" => "Span", _ => "Unary" },
                ServerUrl = entry.ServerUrl,
                Status = entry.Status ?? "OK",
                DurationMs = entry.DurationMs ?? 0,
                Response = entry.Body,
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [BowireTraceContext.HeaderName] = $"00-{traceId}-{entry.SpanId ?? "0000000000000001"}-01",
                },
            });
        }
        return recording;
    }
}
