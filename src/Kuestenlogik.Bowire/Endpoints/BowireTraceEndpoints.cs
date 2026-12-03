// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Kuestenlogik.Bowire.Tracing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Endpoints;

/// <summary>
/// #1052 — <c>GET {basePath}/api/traces/{traceId}</c>: what this Bowire saw of
/// one trace (calls, frames, OTLP spans), paged by sequence number
/// (<c>pageSize</c>, <c>pageToken</c>), so entries added while a client pages
/// are neither repeated nor skipped.
/// </summary>
internal static class BowireTraceEndpoints
{
    public static IEndpointRouteBuilder MapBowireTraceEndpoints(this IEndpointRouteBuilder endpoints, string basePath)
    {
        endpoints.MapGet($"{basePath}/api/traces/{{traceId}}", (string traceId, HttpContext ctx) =>
        {
            if (!BowireTraceContext.TryParse($"00-{traceId}-0000000000000001-01", out var id, out _))
            {
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Not a trace id",
                    status: 400,
                    detail: "A trace id is 32 hex digits, not all zero.",
                    instance: ctx.Request.Path);
            }
            var log = BowireTraceLog.For(ctx.RequestServices);
            var pageSize = int.TryParse(ctx.Request.Query["pageSize"], NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : 100;
            var page = log.Page(id, pageSize, ctx.Request.Query["pageToken"].FirstOrDefault());
            return Results.Json(new
            {
                traceId = id,
                entries = page.Entries,
                nextPageToken = page.NextPageToken,
            }, BowireEndpointHelpers.JsonOptions);
        }).ExcludeFromDescription();
        return endpoints;
    }
}
