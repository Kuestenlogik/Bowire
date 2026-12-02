// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kuestenlogik.Bowire.Endpoints;

/// <summary>
/// #1071 — an MCP App run without the workbench around it: a harness page
/// (<c>/api/ui/mcp-apps/harness?session=…</c>) hosts the app with the tool's
/// input and result, exactly as the response pane does, and reports every
/// message it exchanges with the app to a session here. A test then waits for
/// the message it expects (<c>POST …/sessions/{id}/expect</c>): the wait ends
/// when the app sends it, or at the timeout, with every message the app did send.
/// </summary>
/// <remarks>
/// One mechanism for both browsers: <c>bowire test</c> opens the harness in a
/// headless (or visible) Chromium, the workbench's flow runner in the browser it
/// runs in. A session can carry a recorded exchange instead of a server: the
/// harness then answers the app's <c>tools/call</c> and <c>resources/read</c>
/// from it, so a recorded app session replays with the server stopped.
/// </remarks>
public static class BowireMcpAppHarnessEndpoints
{
    private const int MaxSessions = 64;
    internal const int MaxMessagesPerSession = 2000;
    private static readonly TimeSpan s_lifetime = TimeSpan.FromHours(1);
    private static readonly ConcurrentDictionary<string, McpAppHarnessSession> s_sessions = new(StringComparer.Ordinal);

    /// <summary>Map the harness page and its session API under <paramref name="basePath"/>.</summary>
    public static IEndpointRouteBuilder MapBowireMcpAppHarnessEndpoints(this IEndpointRouteBuilder endpoints, string basePath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet($"{basePath}/api/ui/mcp-apps/harness", (HttpContext ctx) =>
        {
            var html = ReadResource("Kuestenlogik.Bowire.wwwroot.mcp-app-harness.harness.html");
            if (html is null) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "no-store";
            // Its own scripts and calls, the app's view framed from here, and
            // framed itself only by this origin (the workbench's flow runner).
            ctx.Response.Headers["Content-Security-Policy"] =
                "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; frame-src 'self'; frame-ancestors 'self'; base-uri 'none'; form-action 'none'";
            ctx.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
            return Results.Content(html.Replace("{{basePath}}", basePath, StringComparison.Ordinal), "text/html; charset=utf-8", Encoding.UTF8);
        }).ExcludeFromDescription();

        endpoints.MapGet($"{basePath}/api/ui/mcp-apps/harness.js", () =>
        {
            var js = ReadResource("Kuestenlogik.Bowire.wwwroot.mcp-app-harness.harness.js");
            return js is null ? Results.NotFound() : Results.Content(js, "text/javascript; charset=utf-8", Encoding.UTF8);
        }).ExcludeFromDescription();

        endpoints.MapPost($"{basePath}/api/ui/mcp-apps/sessions", async (HttpContext ctx) =>
        {
            JsonNode? spec;
            try { spec = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted).ConfigureAwait(false); }
            catch (JsonException ex) { return Results.BadRequest(new { error = "Body is not JSON: " + ex.Message }); }
            if (spec is not JsonObject obj || string.IsNullOrWhiteSpace(obj["tool"]?.GetValue<string>()))
                return Results.BadRequest(new { error = "A session names the tool whose app it runs ('tool')." });
            var session = Create(obj);
            return Results.Ok(new { id = session.Id, url = $"{basePath}/api/ui/mcp-apps/harness?session={session.Id}" });
        }).ExcludeFromDescription();

        endpoints.MapGet($"{basePath}/api/ui/mcp-apps/sessions/{{id}}", (string id) =>
            Find(id) is { } s ? Results.Content(s.Spec.ToJsonString(), "application/json") : Results.NotFound()).ExcludeFromDescription();

        endpoints.MapPost($"{basePath}/api/ui/mcp-apps/sessions/{{id}}/events", async (string id, HttpContext ctx) =>
        {
            if (Find(id) is not { } session) return Results.NotFound();
            JsonNode? evt;
            try { evt = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted).ConfigureAwait(false); }
            catch (JsonException ex) { return Results.BadRequest(new { error = "Body is not JSON: " + ex.Message }); }
            if (evt is not JsonObject e) return Results.BadRequest(new { error = "An event is an object." });
            session.Add(e);
            return Results.NoContent();
        }).ExcludeFromDescription();

        endpoints.MapGet($"{basePath}/api/ui/mcp-apps/sessions/{{id}}/events", (string id) =>
            Find(id) is { } s ? Results.Content(s.Snapshot().ToJsonString(), "application/json") : Results.NotFound()).ExcludeFromDescription();

        endpoints.MapPost($"{basePath}/api/ui/mcp-apps/sessions/{{id}}/expect", async (string id, HttpContext ctx) =>
        {
            if (Find(id) is not { } session) return Results.NotFound();
            JsonNode? body;
            try { body = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted).ConfigureAwait(false); }
            catch (JsonException ex) { return Results.BadRequest(new { error = "Body is not JSON: " + ex.Message }); }
            var method = body?["method"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(method)) return Results.BadRequest(new { error = "'method' is required." });
            var timeout = TimeSpan.FromMilliseconds(Math.Clamp(body?["timeoutMs"]?.GetValue<int>() ?? 10_000, 1, 600_000));
            var outcome = await session.ExpectAsync(method, body?["params"], timeout, ctx.RequestAborted).ConfigureAwait(false);
            return Results.Content(outcome.ToJsonString(), "application/json");
        }).ExcludeFromDescription();

        endpoints.MapDelete($"{basePath}/api/ui/mcp-apps/sessions/{{id}}", (string id) =>
            s_sessions.TryRemove(id, out _) ? Results.NoContent() : Results.NotFound()).ExcludeFromDescription();

        return endpoints;
    }

    /// <summary>Open a session for <paramref name="spec"/> (tool, serverUrl, arguments, result, optional replay); for a host in-process.</summary>
    public static McpAppHarnessSession Create(JsonObject spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        Prune();
        var session = new McpAppHarnessSession(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), spec);
        s_sessions[session.Id] = session;
        return session;
    }

    /// <summary>The session with <paramref name="id"/>, or null when it is unknown or expired.</summary>
    public static McpAppHarnessSession? Find(string id) =>
        s_sessions.TryGetValue(id, out var s) && DateTimeOffset.UtcNow - s.Created <= s_lifetime ? s : null;

    /// <summary>Forget a session.</summary>
    public static void Remove(string id) => s_sessions.TryRemove(id, out _);

    private static void Prune()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, s) in s_sessions)
        {
            if (now - s.Created > s_lifetime) s_sessions.TryRemove(key, out _);
        }
        while (s_sessions.Count >= MaxSessions)
        {
            var oldest = s_sessions.OrderBy(v => v.Value.Created).FirstOrDefault();
            if (oldest.Key is null || !s_sessions.TryRemove(oldest.Key, out _)) break;
        }
    }

    private static string? ReadResource(string name)
    {
        using var stream = typeof(BowireMcpAppHarnessEndpoints).Assembly.GetManifestResourceStream(name);
        if (stream is null) return null;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

}


/// <summary>One run of an app in the harness: its spec and what was exchanged.</summary>
public sealed class McpAppHarnessSession
{
    private readonly object _gate = new();
    private readonly List<JsonObject> _events = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal McpAppHarnessSession(string id, JsonObject spec)
    {
        Id = id;
        Spec = spec;
    }

    /// <summary>The session's id.</summary>
    public string Id { get; }

    /// <summary>What the harness runs: tool, serverUrl, arguments, result, replay.</summary>
    public JsonObject Spec { get; }

    /// <summary>When it was opened.</summary>
    public DateTimeOffset Created { get; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Record an event of the harness: <c>{ kind: "message", direction: "in" | "out", at, message }</c>,
    /// <c>{ kind: "status", status }</c> or <c>{ kind: "error", error }</c>.
    /// </summary>
    public void Add(JsonObject evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        TaskCompletionSource changed;
        lock (_gate)
        {
            if (_events.Count < BowireMcpAppHarnessEndpoints.MaxMessagesPerSession) _events.Add(evt);
            changed = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    /// <summary>Every event so far, as a JSON array.</summary>
    public JsonArray Snapshot()
    {
        lock (_gate) return new JsonArray([.. _events.Select(e => e.DeepClone())]);
    }

    /// <summary>
    /// Wait until the app sends a message with <paramref name="method"/> whose
    /// params contain <paramref name="expectedParams"/>, the harness reports an
    /// error, or <paramref name="timeout"/> passes. The wait is a handshake on
    /// each arriving event; the timeout only bounds an app that never sends it.
    /// </summary>
    public Task<JsonObject> ExpectAsync(string method, JsonNode? expectedParams, TimeSpan timeout, CancellationToken ct) =>
        ExpectAsync(method, expectedParams, startTimeout: null, timeout, ct);

    /// <summary>
    /// #1112 — as <see cref="ExpectAsync(string, JsonNode?, TimeSpan, CancellationToken)"/>,
    /// but <paramref name="timeout"/> counts from the app's first message: the
    /// wait for the app to come up (a browser to start, its page to load) is
    /// bounded by <paramref name="startTimeout"/> instead, so a slow start does
    /// not eat the app's own time. Null starts the window at once. The outcome
    /// says in <c>started</c> whether the app sent anything.
    /// </summary>
    public async Task<JsonObject> ExpectAsync(string method, JsonNode? expectedParams, TimeSpan? startTimeout, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var started = startTimeout is null;
        limit.CancelAfter(startTimeout ?? timeout);
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                foreach (var e in _events)
                {
                    if (IsAppMessage(e, out var message))
                    {
                        if (!started)
                        {
                            started = true;
                            limit.CancelAfter(timeout);
                        }
                        if (McpAppMessageMatch.Matches(message, method, expectedParams))
                            return Outcome(true, message, null);
                    }
                    if (e["kind"]?.GetValue<string>() == "error")
                        return Outcome(false, null, e["error"]?.GetValue<string>());
                }
                changed = _changed.Task;
            }
            try
            {
                await changed.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Outcome(false, null, null);
            }
        }
    }

    private JsonObject Outcome(bool matched, JsonObject? message, string? error)
    {
        var sent = new JsonArray();
        lock (_gate)
        {
            foreach (var e in _events)
            {
                if (IsAppMessage(e, out var m)) sent.Add(m.DeepClone());
            }
        }
        return new JsonObject
        {
            ["matched"] = matched,
            ["message"] = message?.DeepClone(),
            ["error"] = error,
            ["sent"] = sent,
        };
    }

    private static bool IsAppMessage(JsonObject evt, out JsonObject message)
    {
        message = null!;
        if (evt["kind"]?.GetValue<string>() != "message" || evt["direction"]?.GetValue<string>() != "in") return false;
        if (evt["message"] is not JsonObject m) return false;
        message = m;
        return true;
    }
}

/// <summary>
/// #1071 — whether a JSON-RPC message an app sent is the one a test expects:
/// the same method, and params that contain every value the expectation names
/// (objects by their keys and arrays by their elements, recursively; scalars by equality).
/// </summary>
public static class McpAppMessageMatch
{
    /// <summary>True when <paramref name="message"/> has <paramref name="method"/> and its params contain <paramref name="expectedParams"/>.</summary>
    public static bool Matches(JsonObject message, string method, JsonNode? expectedParams)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!string.Equals(message["method"]?.GetValue<string>(), method, StringComparison.Ordinal)) return false;
        return expectedParams is null || Contains(message["params"], expectedParams);
    }

    private static bool Contains(JsonNode? actual, JsonNode expected)
    {
        if (expected is JsonObject eo)
        {
            if (actual is not JsonObject ao) return false;
            foreach (var (key, value) in eo)
            {
                if (value is null) { if (ao[key] is not null) return false; continue; }
                if (!ao.ContainsKey(key) || !Contains(ao[key], value)) return false;
            }
            return true;
        }
        if (expected is JsonArray ea)
        {
            // Every expected element is in some element of the actual array.
            if (actual is not JsonArray aa) return false;
            return ea.All(e => e is null ? aa.Any(x => x is null) : aa.Any(x => Contains(x, e)));
        }
        return JsonNode.DeepEquals(actual, expected);
    }
}
