// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Mocking;
using Microsoft.AspNetCore.Http;

namespace Kuestenlogik.Bowire.Mock.State;

/// <summary>
/// The REST routes over the mock's data buckets (#1096): a collection path
/// and a record path under it, answering as a small backend would, so a
/// <c>POST</c> followed by a <c>GET</c> returns what was just created.
/// </summary>
/// <remarks>
/// <list type="table">
///   <listheader><term>Request</term><description>Answer</description></listheader>
///   <item><term><c>GET /path</c></term><description>200, the records, filtered, sorted and paged (<see cref="MockCollectionQuery"/>), with <c>X-Total-Count</c> and <c>X-Filtered-Count</c></description></item>
///   <item><term><c>POST /path</c></term><description>201 and <c>Location</c>, the record with its id (one is given when missing); 409 when the id is taken</description></item>
///   <item><term><c>PUT /path</c></term><description>200, the bucket replaced by the array sent</description></item>
///   <item><term><c>DELETE /path</c></term><description>204, the bucket emptied</description></item>
///   <item><term><c>GET /path/{id}</c></term><description>200, the record; 404 when there is none</description></item>
///   <item><term><c>PUT /path/{id}</c></term><description>200, the record replaced, its id kept</description></item>
///   <item><term><c>PATCH /path/{id}</c></term><description>200, the body merged in (JSON Merge Patch), its id kept</description></item>
///   <item><term><c>DELETE /path/{id}</c></term><description>204, the record removed</description></item>
/// </list>
/// An object bucket answers <c>GET</c>, <c>PUT</c>, <c>PATCH</c> and <c>DELETE</c> on
/// <c>/path</c> itself. A method a path does not take gets 405 with <c>Allow</c>.
/// </remarks>
public sealed class MockCrudRoutes
{
    private const string JsonType = "application/json; charset=utf-8";
    private readonly MockBucketStore _store;
    private readonly List<(string Path, string Bucket)> _routes;
    private readonly List<(string Path, string Bucket)> _declared;

    // #1100 — the routes switched off while the mock runs, by path.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _disabled = new(StringComparer.Ordinal);

    /// <summary>The routes of a configuration over <paramref name="store"/>.</summary>
    public MockCrudRoutes(MockBucketStore store, IEnumerable<MockCrudRoute> routes)
        : this(store, routes, carryFrom: null)
    {
    }

    /// <summary>
    /// The routes of a configuration applied to a running mock: a path that was
    /// switched off in <paramref name="carryFrom"/> stays off (#1100).
    /// </summary>
    internal MockCrudRoutes(MockBucketStore store, IEnumerable<MockCrudRoute> routes, MockCrudRoutes? carryFrom)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(routes);
        _store = store;
        _declared = [];
        foreach (var r in routes)
        {
            var path = Normalise(r.Path);
            if (path.Length < 2) throw new ArgumentException($"A CRUD route needs a path, not '{r.Path}'.");
            if (!store.Contains(r.Bucket)) throw new ArgumentException($"The CRUD route '{r.Path}' names no bucket called '{r.Bucket}'.");
            _declared.Add((path, r.Bucket));
            if (carryFrom is not null && carryFrom._disabled.ContainsKey(path)) _disabled[path] = 0;
        }
        // Longest first, so /api/users/roles is not read as a user of /api/users.
        _routes = [.. _declared];
        _routes.Sort((a, b) => b.Path.Length.CompareTo(a.Path.Length));
    }

    /// <summary>Every route with its bucket and whether it is on, in configuration order (#1100).</summary>
    public IReadOnlyList<MockCrudRouteInfo> Describe() =>
        _declared.Select(r => new MockCrudRouteInfo(r.Path, r.Bucket, !_disabled.ContainsKey(r.Path))).ToArray();

    /// <summary>
    /// Switch a route on or off while the mock runs (#1100). A route that is off
    /// answers nothing; its requests go on to the recording or schema. False
    /// when no route has that path.
    /// </summary>
    public bool SetEnabled(string path, bool enabled)
    {
        var normalised = Normalise(path);
        if (!_declared.Any(r => string.Equals(r.Path, normalised, StringComparison.Ordinal))) return false;
        if (enabled) _disabled.TryRemove(normalised, out _);
        else _disabled[normalised] = 0;
        return true;
    }

    /// <summary>Whether any route is configured.</summary>
    public bool Any => _routes.Count > 0;

    /// <summary>The paths of the configured routes, normalised (#1101).</summary>
    public IReadOnlyCollection<string> Paths => _declared.Select(r => r.Path).ToArray();

    private static string Normalise(string? path) => Chaos.MockRouteFaults.NormalisePath(path);

    /// <summary>
    /// The path of the route that answers a request to <paramref name="requestPath"/>,
    /// its collection or one of its records; null when no route that is on covers it (#1101).
    /// </summary>
    public string? RouteFor(string? requestPath) => Resolve(Normalise(requestPath)).Route;

    private (string? Route, string? Bucket, string? Id) Resolve(string path)
    {
        foreach (var (route, bucket) in _routes)
        {
            if (_disabled.ContainsKey(route)) continue;
            if (string.Equals(path, route, StringComparison.Ordinal)) return (route, bucket, null);
            if (path.StartsWith(route + "/", StringComparison.Ordinal))
            {
                var id = Uri.UnescapeDataString(path[(route.Length + 1)..]);
                if (id.Contains('/', StringComparison.Ordinal)) continue;
                return (route, bucket, id);
            }
        }
        return (null, null, null);
    }

    /// <summary>Answer the request if a route covers its path; false leaves it to the rest of the mock.</summary>
    public async Task<bool> TryHandleAsync(HttpContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var (route, bucket, id) = Resolve(Normalise(ctx.Request.Path.Value));
        if (route is null) return false;
        if (id is null) await CollectionAsync(ctx, route, bucket!);
        else await RecordAsync(ctx, bucket!, id);
        return true;
    }

    private async Task CollectionAsync(HttpContext ctx, string route, string bucket)
    {
        var method = ctx.Request.Method;
        var body = method is "POST" or "PUT" or "PATCH" ? await ReadBodyAsync(ctx) : null;
        if (body is { Error: { } error })
        {
            await WriteAsync(ctx, 400, Error(error));
            return;
        }

        var (status, answer, location, allow) = _store.With(bucket, b =>
        {
            if (b.Content is JsonObject whole)
                return ObjectBucket(b, whole, method, body?.Node);

            var records = (JsonArray)b.Content;
            switch (method)
            {
                case "GET":
                case "HEAD":
                {
                    var query = ctx.Request.Query.Select(q =>
                        new KeyValuePair<string, IReadOnlyList<string>>(q.Key, q.Value.Where(v => v is not null).Select(v => v!).ToList()));
                    var result = MockCollectionQuery.Apply(records, query);
                    ctx.Response.Headers["X-Total-Count"] = result.Total.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    ctx.Response.Headers["X-Filtered-Count"] = result.Filtered.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return (200, (JsonNode?)new JsonArray(result.Page.Select(n => n?.DeepClone()).ToArray()), (string?)null, (string?)null);
                }
                case "POST":
                {
                    if (body!.Node is not JsonObject record) return (400, Error("POST takes a JSON object."), null, null);
                    var id = MockBucketStore.IdText(record, b.IdProperty);
                    if (id is null)
                    {
                        record[b.IdProperty] = MockBucketStore.NewId(records, b.IdProperty);
                        id = MockBucketStore.IdText(record, b.IdProperty);
                    }
                    else if (Find(records, b.IdProperty, id) >= 0)
                    {
                        return (409, Error($"A record with {b.IdProperty} '{id}' exists."), null, null);
                    }
                    records.Add(record.DeepClone());
                    return (201, record, route + "/" + Uri.EscapeDataString(id!), null);
                }
                case "PUT":
                    if (body!.Node is not JsonArray all) return (400, Error("PUT on a collection takes a JSON array."), null, null);
                    b.Replace(all.DeepClone());
                    return (200, all, null, null);
                case "DELETE":
                    b.Replace(new JsonArray());
                    return (204, null, null, null);
                default:
                    return (405, Error($"{method} is not taken here."), null, "GET, HEAD, POST, PUT, DELETE");
            }
        });

        if (location is not null) ctx.Response.Headers.Location = location;
        if (allow is not null) ctx.Response.Headers.Allow = allow;
        await WriteAsync(ctx, status, method == "HEAD" ? null : answer);
    }

    private static (int, JsonNode?, string?, string?) ObjectBucket(MockBucketStore.BucketAccess b, JsonObject whole, string method, JsonNode? body)
    {
        switch (method)
        {
            case "GET":
            case "HEAD":
                return (200, whole.DeepClone(), null, null);
            case "PUT":
                if (body is not JsonObject replacement) return (400, Error("PUT takes a JSON object."), null, null);
                b.Replace(replacement.DeepClone());
                return (200, replacement, null, null);
            case "PATCH":
                if (body is not JsonObject patch) return (400, Error("PATCH takes a JSON object."), null, null);
                MergePatch(whole, patch);
                return (200, whole.DeepClone(), null, null);
            case "DELETE":
                b.Replace(new JsonObject());
                return (204, null, null, null);
            default:
                return (405, Error($"{method} is not taken here."), null, "GET, HEAD, PUT, PATCH, DELETE");
        }
    }

    private async Task RecordAsync(HttpContext ctx, string bucket, string id)
    {
        var method = ctx.Request.Method;
        var body = method is "PUT" or "PATCH" ? await ReadBodyAsync(ctx) : null;
        if (body is { Error: { } error })
        {
            await WriteAsync(ctx, 400, Error(error));
            return;
        }

        var (status, answer, allow) = _store.With(bucket, b =>
        {
            if (b.Content is not JsonArray records) return (404, (JsonNode?)Error("This resource has no records."), (string?)null);
            var index = Find(records, b.IdProperty, id);
            switch (method)
            {
                case "GET":
                case "HEAD":
                    return index < 0 ? (404, NotFound(b.IdProperty, id), null) : (200, records[index]!.DeepClone(), null);
                case "PUT":
                {
                    if (index < 0) return (404, NotFound(b.IdProperty, id), null);
                    if (body!.Node is not JsonObject replacement) return (400, Error("PUT takes a JSON object."), null);
                    var kept = ((JsonObject)records[index]!)[b.IdProperty]!.DeepClone();
                    var record = (JsonObject)replacement.DeepClone();
                    record[b.IdProperty] = kept;
                    records[index] = record;
                    return (200, record.DeepClone(), null);
                }
                case "PATCH":
                {
                    if (index < 0) return (404, NotFound(b.IdProperty, id), null);
                    if (body!.Node is not JsonObject patch) return (400, Error("PATCH takes a JSON object."), null);
                    var record = (JsonObject)records[index]!;
                    var kept = record[b.IdProperty]!.DeepClone();
                    MergePatch(record, patch);
                    record[b.IdProperty] = kept;
                    return (200, record.DeepClone(), null);
                }
                case "DELETE":
                    if (index < 0) return (404, NotFound(b.IdProperty, id), null);
                    records.RemoveAt(index);
                    return (204, null, null);
                default:
                    return (405, Error($"{method} is not taken here."), "GET, HEAD, PUT, PATCH, DELETE");
            }
        });

        if (allow is not null) ctx.Response.Headers.Allow = allow;
        await WriteAsync(ctx, status, method == "HEAD" ? null : answer);
    }

    private static int Find(JsonArray records, string idProperty, string id)
    {
        for (var i = 0; i < records.Count; i++)
        {
            if (string.Equals(MockBucketStore.IdText(records[i], idProperty), id, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    /// <summary>JSON Merge Patch (RFC 7396): null removes a property, an object merges, anything else replaces.</summary>
    internal static void MergePatch(JsonObject target, JsonObject patch)
    {
        foreach (var (name, value) in patch.ToList())
        {
            if (value is null)
            {
                target.Remove(name);
            }
            else if (value is JsonObject nested && target[name] is JsonObject existing)
            {
                MergePatch(existing, nested);
            }
            else
            {
                target[name] = value.DeepClone();
            }
        }
    }

    private sealed record Body(JsonNode? Node, string? Error);

    private static async Task<Body> ReadBodyAsync(HttpContext ctx)
    {
        if (ctx.Request.Body.CanSeek) ctx.Request.Body.Position = 0;
        using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var text = await reader.ReadToEndAsync(ctx.RequestAborted);
        if (ctx.Request.Body.CanSeek) ctx.Request.Body.Position = 0;
        if (string.IsNullOrWhiteSpace(text)) return new Body(null, "The request has no JSON body.");
        try
        {
            return new Body(JsonNode.Parse(text), null);
        }
        catch (JsonException ex)
        {
            return new Body(null, "The body is not JSON: " + ex.Message);
        }
    }

    private static JsonObject Error(string message) => new() { ["error"] = message };

    private static JsonObject NotFound(string idProperty, string id) => Error($"No record with {idProperty} '{id}'.");

    private static async Task WriteAsync(HttpContext ctx, int status, JsonNode? body)
    {
        ctx.Response.StatusCode = status;
        if (body is null) return;
        ctx.Response.ContentType = JsonType;
        await ctx.Response.WriteAsync(body.ToJsonString(), ctx.RequestAborted);
    }
}
