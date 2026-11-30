// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace Kuestenlogik.Bowire.Mock.State;

/// <summary>
/// The admin surface over a running mock's data (#1100): read, set and reset a
/// bucket, switch a CRUD route on and off, reload the configuration's buckets
/// and routes, so a test starts from a state it names. One implementation
/// behind the mock's own token-gated control surface
/// (<c>/__bowire/mock/…</c>) and the workbench's management API
/// (<c>/api/mocks/{mockId}/data/…</c>).
/// </summary>
/// <remarks>
/// <list type="table">
///   <listheader><term>Request (relative)</term><description>Answer</description></listheader>
///   <item><term><c>GET buckets</c></term><description>200, <c>{ buckets: [{ name, idProperty, kind, count }] }</c></description></item>
///   <item><term><c>POST buckets/reset</c></term><description>200, every bucket back at its seed</description></item>
///   <item><term><c>GET buckets/{name}</c></term><description>200, the content; 404 for an unknown bucket</description></item>
///   <item><term><c>PUT buckets/{name}</c></term><description>200, the content replaced; 400 when it is not of the bucket's shape</description></item>
///   <item><term><c>POST buckets/{name}/reset</c></term><description>200, the bucket back at its seed</description></item>
///   <item><term><c>GET routes</c></term><description>200, <c>{ routes: [{ path, bucket, enabled }] }</c></description></item>
///   <item><term><c>POST routes/enabled</c></term><description><c>{ path, enabled }</c>: 200 with the routes; 404 for an unknown path</description></item>
///   <item><term><c>POST reload</c></term><description>200, buckets and routes read again from the configuration file; 409 when the mock has none</description></item>
/// </list>
/// </remarks>
public static class MockDataAdmin
{
    private const string JsonType = "application/json; charset=utf-8";

    /// <summary>
    /// Answer an admin request for <paramref name="handler"/>.
    /// <paramref name="subPath"/> is the path after the surface's prefix, such
    /// as <c>buckets/users/reset</c>.
    /// </summary>
    public static async Task HandleAsync(HttpContext ctx, MockHandler handler, string subPath)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(handler);
        var parts = (subPath ?? "").Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).ToArray();
        var method = ctx.Request.Method;
        var store = handler.Buckets;
        var routes = handler.CrudRoutes;

        switch (parts)
        {
            case ["buckets"]:
                if (method != "GET") { await NotAllowedAsync(ctx, "GET"); return; }
                await WriteAsync(ctx, 200, BucketList(handler));
                return;

            case ["buckets", "reset"]:
                if (method != "POST") { await NotAllowedAsync(ctx, "POST"); return; }
                store?.ResetAll();
                await WriteAsync(ctx, 200, BucketList(handler));
                return;

            case ["buckets", var name]:
                if (method == "GET")
                {
                    var content = store?.Read(name);
                    await (content is null ? NoBucketAsync(ctx, name) : WriteAsync(ctx, 200, content));
                    return;
                }
                if (method == "PUT")
                {
                    if (store is null || !store.Contains(name)) { await NoBucketAsync(ctx, name); return; }
                    var (body, error) = await ReadBodyAsync(ctx);
                    if (error is not null) { await WriteAsync(ctx, 400, Error(error)); return; }
                    try
                    {
                        store.Write(name, body!);
                    }
                    catch (ArgumentException ex)
                    {
                        await WriteAsync(ctx, 400, Error(ex.Message));
                        return;
                    }
                    await WriteAsync(ctx, 200, store.Read(name));
                    return;
                }
                await NotAllowedAsync(ctx, "GET, PUT");
                return;

            case ["buckets", var name, "reset"]:
                if (method != "POST") { await NotAllowedAsync(ctx, "POST"); return; }
                if (store is null || !store.Reset(name)) { await NoBucketAsync(ctx, name); return; }
                await WriteAsync(ctx, 200, store.Read(name));
                return;

            case ["routes"]:
                if (method != "GET") { await NotAllowedAsync(ctx, "GET"); return; }
                await WriteAsync(ctx, 200, RouteList(handler));
                return;

            case ["routes", "enabled"]:
            {
                if (method != "POST") { await NotAllowedAsync(ctx, "POST"); return; }
                var (body, error) = await ReadBodyAsync(ctx);
                if (error is not null) { await WriteAsync(ctx, 400, Error(error)); return; }
                if (body is not JsonObject request
                    || request["path"] is not JsonValue pathValue || !pathValue.TryGetValue<string>(out var path)
                    || request["enabled"] is not JsonValue enabledValue || !enabledValue.TryGetValue<bool>(out var enabled))
                {
                    await WriteAsync(ctx, 400, Error("The body is { \"path\": \"/route\", \"enabled\": true | false }."));
                    return;
                }
                if (routes is null || !routes.SetEnabled(path, enabled))
                {
                    await WriteAsync(ctx, 404, Error($"No CRUD route on '{path}'."));
                    return;
                }
                await WriteAsync(ctx, 200, RouteList(handler));
                return;
            }

            case ["reload"]:
                if (method != "POST") { await NotAllowedAsync(ctx, "POST"); return; }
                bool reloaded;
                try
                {
                    reloaded = await handler.ReloadDataAsync(ctx.RequestAborted);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                {
                    await WriteAsync(ctx, 400, Error("The configuration was not reloaded: " + ex.Message));
                    return;
                }
                if (!reloaded)
                {
                    await WriteAsync(ctx, 409, Error("This mock was not started from a configuration file, so there is nothing to reload."));
                    return;
                }
                var both = BucketList(handler);
                both["routes"] = RouteList(handler)["routes"]!.DeepClone();
                await WriteAsync(ctx, 200, both);
                return;

            default:
                await WriteAsync(ctx, 404, Error("Unknown mock data endpoint."));
                return;
        }
    }

    private static JsonObject BucketList(MockHandler handler) => new()
    {
        ["buckets"] = new JsonArray((handler.Buckets?.Describe() ?? []).Select(b => (JsonNode)new JsonObject
        {
            ["name"] = b.Name,
            ["idProperty"] = b.IdProperty,
            ["kind"] = b.Kind,
            ["count"] = b.Count,
        }).ToArray()),
    };

    private static JsonObject RouteList(MockHandler handler) => new()
    {
        ["routes"] = new JsonArray((handler.CrudRoutes?.Describe() ?? []).Select(r => (JsonNode)new JsonObject
        {
            ["path"] = r.Path,
            ["bucket"] = r.Bucket,
            ["enabled"] = r.Enabled,
        }).ToArray()),
    };

    private static async Task<(JsonNode? Body, string? Error)> ReadBodyAsync(HttpContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var text = await reader.ReadToEndAsync(ctx.RequestAborted);
        if (string.IsNullOrWhiteSpace(text)) return (null, "The request has no JSON body.");
        try
        {
            var node = JsonNode.Parse(text);
            return node is null ? (null, "The request has no JSON body.") : (node, null);
        }
        catch (JsonException ex)
        {
            return (null, "The body is not JSON: " + ex.Message);
        }
    }

    private static JsonObject Error(string message) => new() { ["error"] = message };

    private static Task NoBucketAsync(HttpContext ctx, string name) =>
        WriteAsync(ctx, 404, Error($"No bucket named '{name}'."));

    private static Task NotAllowedAsync(HttpContext ctx, string allow)
    {
        ctx.Response.Headers.Allow = allow;
        return WriteAsync(ctx, 405, Error($"{ctx.Request.Method} is not taken here."));
    }

    private static async Task WriteAsync(HttpContext ctx, int status, JsonNode? body)
    {
        ctx.Response.StatusCode = status;
        if (body is null) return;
        ctx.Response.ContentType = JsonType;
        await ctx.Response.WriteAsync(body.ToJsonString(), ctx.RequestAborted);
    }
}
