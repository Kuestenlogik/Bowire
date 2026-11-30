// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Scripting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Endpoints;

/// <summary>
/// #1059 — the workspace's method scripts over HTTP: <c>GET /api/scripts</c>
/// returns <c>{"scripts":{"service::method":{"preScript","postScript"}}}</c>,
/// <c>PUT /api/scripts</c> replaces it. Scoped like flows and collections by
/// <c>workspaceId</c> / <c>storageRoot</c>.
/// </summary>
internal static class BowireMethodScriptEndpoints
{
    public static IEndpointRouteBuilder MapBowireMethodScriptEndpoints(this IEndpointRouteBuilder endpoints, string basePath)
    {
        endpoints.MapGet($"{basePath}/api/scripts", (HttpContext ctx) =>
        {
            var scope = WorkspaceScopeQuery.From(ctx);
            if (scope.IsInvalid)
                return Results.Json(new { error = scope.Error }, BowireEndpointHelpers.JsonOptions, statusCode: 400);
            return Results.Content(MethodScriptStore.Load(scope.WorkspaceId, scope.StorageRoot), "application/json");
        }).ExcludeFromDescription();

        endpoints.MapPut($"{basePath}/api/scripts", async (HttpContext ctx) =>
        {
            var scope = WorkspaceScopeQuery.From(ctx);
            if (scope.IsInvalid)
                return Results.Json(new { error = scope.Error }, BowireEndpointHelpers.JsonOptions, statusCode: 400);
            using var reader = new StreamReader(ctx.Request.Body);
            var json = await reader.ReadToEndAsync(ctx.RequestAborted).ConfigureAwait(false);
            try
            {
                MethodScriptStore.Save(json, scope.WorkspaceId, scope.StorageRoot);
                return Results.Json(new { saved = true }, BowireEndpointHelpers.JsonOptions);
            }
            catch (JsonException ex)
            {
                BowireEndpointHelpers.GetLogger(ctx).LogWarning(ex, "Rejected invalid scripts JSON from PUT /api/scripts");
                return Results.Json(new { error = "Invalid JSON: " + ex.Message }, BowireEndpointHelpers.JsonOptions, statusCode: 400);
            }
            catch (ArgumentException ex)
            {
                return Results.Json(new { error = ex.Message }, BowireEndpointHelpers.JsonOptions, statusCode: 400);
            }
        }).ExcludeFromDescription();

        return endpoints;
    }
}
