// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kuestenlogik.Bowire.Mocking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Interceptor;

/// <summary>
/// Workbench-facing endpoints for the in-process interceptor (#153).
/// Pair with <c>app.UseBowireInterceptor()</c>: the middleware captures
/// flows into the singleton <see cref="InterceptedFlowStore"/>, and
/// these endpoints expose them to the workbench's "Intercepted" rail
/// — listing, live SSE stream, detail fetch, send-to-recording.
/// </summary>
/// <remarks>
/// The shape intentionally mirrors <c>BowireProxyEndpoints</c> in
/// <c>Kuestenlogik.Bowire.Tool</c>: the workbench shares the same
/// detail-pane renderer between the proxy rail (standalone CLI) and
/// the intercepted rail (embedded middleware). Field names match —
/// <c>method</c>, <c>url</c>, <c>scheme</c>, <c>responseStatus</c>,
/// <c>latencyMs</c>, <c>requestHeaders</c>, &amp;c — so the renderer
/// doesn't need to branch on the source.
/// </remarks>
public static class BowireInterceptorEndpoints
{
    private static readonly JsonSerializerOptions s_jsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Maps the captured-traffic and mock endpoints twice, under
    /// <c>{basePath}/api/intercepted</c> and under <c>{basePath}/api/traffic</c>.
    /// Both prefixes serve the same handlers.
    /// </summary>
    /// <param name="endpoints">The route builder to add the endpoints to.</param>
    /// <param name="basePath">The workbench mount path the routes are prefixed with; empty for the root.</param>
    /// <returns><paramref name="endpoints"/>, for chaining.</returns>
    public static IEndpointRouteBuilder MapBowireInterceptorEndpoints(
        this IEndpointRouteBuilder endpoints, string basePath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // #315 — Mount the same endpoint set twice, once under the legacy
        // /api/intercepted/* prefix and once under the canonical
        // /api/traffic/* prefix introduced with the unified Traffic rail.
        // The Traffic rail prefers /api/traffic/* for new code; existing
        // operators / scripts that hit /api/intercepted/* keep working.
        // No behavioural difference between the two prefixes.
        MapTrafficEndpoints(endpoints, basePath, "/api/intercepted");
        MapTrafficEndpoints(endpoints, basePath, "/api/traffic");

        return endpoints;
    }

    private static void MapTrafficEndpoints(
        IEndpointRouteBuilder endpoints, string basePath, string apiPrefix)
    {
        // R3b — Capability probe used by the Intercept rail to choose
        // between the normal sub-tab content and the v2.2 "interceptor
        // not running" activation empty-state. Embedded hosts flip
        // enabled=true via app.UseBowireInterceptor(); standalone
        // Bowire reaches enabled=true once any reverse-proxy is
        // running. Mock-servers sub-tab is intentionally unaffected
        // (it works regardless of interceptor state) — the rail
        // consumes the source field to know which embedded-vs-
        // standalone copy to render.
        endpoints.MapGet($"{basePath}{apiPrefix}/status", (HttpContext ctx) =>
        {
            var activation = ctx.RequestServices.GetService<InterceptorActivation>();
            var registry = ctx.RequestServices.GetService<ReverseProxyRegistry>();
            var middlewareActive = activation?.Activated ?? false;
            var reverseProxyCount = registry?.Snapshot().Count ?? 0;
            var enabled = middlewareActive || reverseProxyCount > 0;
            string source = middlewareActive
                ? "embedded"
                : (reverseProxyCount > 0 ? "standalone" : "none");
            return Results.Json(new
            {
                enabled,
                source,
                middlewareActive,
                reverseProxyCount,
            }, s_jsonOpts);
        }).ExcludeFromDescription();

        // GET {prefix}/flows — newest-first snapshot for the rail listing.
        endpoints.MapGet($"{basePath}{apiPrefix}/flows", (HttpContext ctx) =>
        {
            var store = ctx.RequestServices.GetService<InterceptedFlowStore>();
            if (store is null) return Results.Json(new { flows = Array.Empty<object>() }, s_jsonOpts);
            var snapshot = store.Snapshot().Select(ProjectSummary).ToArray();
            return Results.Json(new { flows = snapshot }, s_jsonOpts);
        }).ExcludeFromDescription();

        // GET /api/intercepted/flows/{id} — full flow (headers + bodies) for detail pane.
        endpoints.MapGet($"{basePath}{apiPrefix}/flows/{{id:long}}", (long id, HttpContext ctx) =>
        {
            var store = ctx.RequestServices.GetService<InterceptedFlowStore>();
            if (store is null) return Results.NotFound();
            var flow = store.Get(id);
            return flow is null ? Results.NotFound() : Results.Json(ProjectFull(flow), s_jsonOpts);
        }).ExcludeFromDescription();

        // DELETE /api/intercepted/flows — workbench "Clear all" button.
        endpoints.MapDelete($"{basePath}{apiPrefix}/flows", (HttpContext ctx) =>
        {
            var store = ctx.RequestServices.GetService<InterceptedFlowStore>();
            store?.Clear();
            return Results.NoContent();
        }).ExcludeFromDescription();

        // GET /api/intercepted/stream — SSE live feed of new flows.
        endpoints.MapGet($"{basePath}{apiPrefix}/stream", async (HttpContext ctx) =>
        {
            var store = ctx.RequestServices.GetService<InterceptedFlowStore>();
            if (store is null)
            {
                ctx.Response.StatusCode = 404;
                return;
            }

            ctx.Response.Headers["Content-Type"] = "text/event-stream";
            ctx.Response.Headers["Cache-Control"] = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";

            var reader = store.Subscribe(ctx.RequestAborted);
            try
            {
                await foreach (var flow in reader.ReadAllAsync(ctx.RequestAborted).ConfigureAwait(false))
                {
                    var payload = JsonSerializer.Serialize(ProjectSummary(flow), s_jsonOpts);
                    await ctx.Response.WriteAsync($"event: flow\ndata: {payload}\n\n", ctx.RequestAborted).ConfigureAwait(false);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { /* client disconnected */ }
        }).ExcludeFromDescription();

        // POST /api/intercepted/flows/{id}/recording — convert an intercepted
        // flow into a Bowire recording (same shape the proxy endpoints emit, so
        // the workbench's "Send to recording" flow stays uniform).
        endpoints.MapPost($"{basePath}{apiPrefix}/flows/{{id:long}}/recording", (long id, HttpContext ctx) =>
        {
            var store = ctx.RequestServices.GetService<InterceptedFlowStore>();
            if (store is null) return Results.NotFound();
            var flow = store.Get(id);
            if (flow is null) return Results.NotFound();

            var recording = ToRecording(flow);
            return Results.Json(recording, s_jsonOpts);
        }).ExcludeFromDescription();

        // ----- Phase D — mock-injection rules (#308) -----

        // GET /api/intercepted/mocks — list rules + master toggle for the rail UI.
        endpoints.MapGet($"{basePath}{apiPrefix}/mocks", (HttpContext ctx) =>
        {
            var store = ctx.RequestServices.GetService<InterceptorMockStore>();
            var opts = ResolveOptions(ctx);
            var rules = store?.Snapshot().Select(ProjectRule).ToArray() ?? Array.Empty<object>();
            return Results.Json(new { enabled = opts?.MocksEnabled ?? true, rules }, s_jsonOpts);
        }).ExcludeFromDescription();

        // POST /api/intercepted/mocks — create a rule, or upsert when an id is supplied.
        endpoints.MapPost($"{basePath}{apiPrefix}/mocks", async (HttpContext ctx) =>
        {
            var store = ctx.RequestServices.GetService<InterceptorMockStore>();
            if (store is null) return Results.StatusCode(503);

            MockRuleDto? dto;
            try
            {
                dto = await JsonSerializer.DeserializeAsync<MockRuleDto>(
                    ctx.Request.Body, s_jsonOpts, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException) { return Results.BadRequest(new { error = "invalid JSON body" }); }
            if (dto is null) return Results.BadRequest(new { error = "missing rule body" });

            var rule = store.Add(dto.ToRule());
            return Results.Json(ProjectRule(rule), s_jsonOpts);
        }).ExcludeFromDescription();

        // DELETE /api/intercepted/mocks/{id} — remove a rule by id.
        endpoints.MapDelete($"{basePath}{apiPrefix}/mocks/{{id}}", (string id, HttpContext ctx) =>
        {
            var store = ctx.RequestServices.GetService<InterceptorMockStore>();
            if (store is null) return Results.NotFound();
            return store.Remove(id) ? Results.NoContent() : Results.NotFound();
        }).ExcludeFromDescription();

        // DELETE /api/intercepted/mocks — drop every rule (workbench "Clear all" button).
        endpoints.MapDelete($"{basePath}{apiPrefix}/mocks", (HttpContext ctx) =>
        {
            ctx.RequestServices.GetService<InterceptorMockStore>()?.Clear();
            return Results.NoContent();
        }).ExcludeFromDescription();

        // PUT /api/intercepted/mocks/enabled — master toggle for the
        // mock-injection feature without touching individual rules.
        // Body: { "enabled": true|false }
        endpoints.MapPut($"{basePath}{apiPrefix}/mocks/enabled", async (HttpContext ctx) =>
        {
            var opts = ResolveOptions(ctx);
            if (opts is null) return Results.StatusCode(503);

            EnabledDto? dto;
            try
            {
                dto = await JsonSerializer.DeserializeAsync<EnabledDto>(
                    ctx.Request.Body, s_jsonOpts, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException) { return Results.BadRequest(new { error = "invalid JSON body" }); }

            opts.MocksEnabled = dto?.Enabled ?? false;
            return Results.Json(new { enabled = opts.MocksEnabled }, s_jsonOpts);
        }).ExcludeFromDescription();

        // POST /api/intercepted/flows/{id}/mock — seed a mock rule from a captured flow.
        // Body (optional): { "pathPattern": "...", "method": "..." } to override defaults.
        endpoints.MapPost($"{basePath}{apiPrefix}/flows/{{id:long}}/mock", async (long id, HttpContext ctx) =>
        {
            var flowStore = ctx.RequestServices.GetService<InterceptedFlowStore>();
            var mockStore = ctx.RequestServices.GetService<InterceptorMockStore>();
            if (flowStore is null || mockStore is null) return Results.NotFound();
            var flow = flowStore.Get(id);
            if (flow is null) return Results.NotFound();

            MockSeedDto? overrides = null;
            if (ctx.Request.ContentLength is null or > 0)
            {
                try
                {
                    overrides = await JsonSerializer.DeserializeAsync<MockSeedDto>(
                        ctx.Request.Body, s_jsonOpts, ctx.RequestAborted).ConfigureAwait(false);
                }
                catch (JsonException) { /* tolerate empty / missing body */ }
            }

            var rule = mockStore.Add(SeedRuleFromFlow(flow, overrides));
            return Results.Json(ProjectRule(rule), s_jsonOpts);
        }).ExcludeFromDescription();
    }

    private static BowireInterceptorOptions? ResolveOptions(HttpContext ctx)
    {
        var opts = ctx.RequestServices.GetService<Microsoft.Extensions.Options.IOptions<BowireInterceptorOptions>>();
        return opts?.Value;
    }

    private static object ProjectRule(InterceptorMockRule rule) => new
    {
        id = rule.Id,
        name = rule.Name,
        pathPattern = rule.PathPattern,
        method = rule.Method,
        responseStatus = rule.ResponseStatus,
        responseHeaders = rule.ResponseHeaders,
        responseBody = rule.ResponseBody,
        responseBodyBase64 = rule.ResponseBodyBase64,
        delayMs = rule.DelayMs,
        enabled = rule.Enabled,
    };

    private static InterceptorMockRule SeedRuleFromFlow(InterceptedFlow flow, MockSeedDto? overrides)
    {
        var path = flow.Path ?? "/";
        // Strip the query so a seeded rule matches the route, not the
        // specific querystring the operator happened to capture.
        var q = path.IndexOf('?', StringComparison.Ordinal);
        if (q >= 0) path = path[..q];

        var headers = flow.ResponseHeaders
            .Where(static h => !string.Equals(h.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(h.Key, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        return new InterceptorMockRule
        {
            Name = overrides?.Name ?? $"mock-of-{flow.Id}",
            PathPattern = string.IsNullOrEmpty(overrides?.PathPattern) ? path : overrides!.PathPattern!,
            Method = string.IsNullOrEmpty(overrides?.Method) ? flow.Method : overrides!.Method!,
            ResponseStatus = flow.ResponseStatus > 0 ? flow.ResponseStatus : 200,
            ResponseHeaders = headers,
            ResponseBody = flow.ResponseBody,
            ResponseBodyBase64 = flow.ResponseBodyBase64,
            Enabled = true,
        };
    }

    private sealed class MockRuleDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? PathPattern { get; set; }
        public string? Method { get; set; }
        public int ResponseStatus { get; set; } = 200;
        public IList<HeaderDto>? ResponseHeaders { get; set; }
        public string? ResponseBody { get; set; }
        public string? ResponseBodyBase64 { get; set; }
        public int DelayMs { get; set; }
        public bool Enabled { get; set; } = true;

        public InterceptorMockRule ToRule() => new()
        {
            Id = Id ?? "",
            Name = Name ?? "",
            PathPattern = string.IsNullOrEmpty(PathPattern) ? "*" : PathPattern,
            Method = string.IsNullOrEmpty(Method) ? "*" : Method,
            ResponseStatus = ResponseStatus,
            ResponseHeaders = ResponseHeaders is null
                ? Array.Empty<KeyValuePair<string, string>>()
                : ResponseHeaders.Select(h => new KeyValuePair<string, string>(h.Key ?? "", h.Value ?? "")).ToArray(),
            ResponseBody = ResponseBody,
            ResponseBodyBase64 = ResponseBodyBase64,
            DelayMs = DelayMs,
            Enabled = Enabled,
        };
    }

    private sealed class HeaderDto
    {
        public string? Key { get; set; }
        public string? Value { get; set; }
    }

    private sealed class MockSeedDto
    {
        public string? Name { get; set; }
        public string? PathPattern { get; set; }
        public string? Method { get; set; }
    }

    private sealed class EnabledDto
    {
        public bool Enabled { get; set; }
    }

    private static object ProjectSummary(InterceptedFlow flow) => new
    {
        id = flow.Id,
        capturedAt = flow.CapturedAt,
        method = flow.Method,
        url = flow.Url,
        path = flow.Path,
        scheme = flow.Scheme,
        responseStatus = flow.ResponseStatus,
        latencyMs = flow.LatencyMs,
        error = flow.Error,
        streaming = flow.Streaming,
        mocked = flow.Mocked,
        mockRuleId = flow.MockRuleId,
        requestBodySize = (flow.RequestBody?.Length)
            ?? (flow.RequestBodyBase64 is null ? 0 : flow.RequestBodyBase64.Length * 3 / 4),
        responseBodySize = (flow.ResponseBody?.Length)
            ?? (flow.ResponseBodyBase64 is null ? 0 : flow.ResponseBodyBase64.Length * 3 / 4),
        requestBodyTruncated = flow.RequestBodyTruncated,
        responseBodyTruncated = flow.ResponseBodyTruncated,
    };

    // #979 - `{ key, value }`, the shape the detail pane reads. A
    // KeyValuePair serialises as `{ "Key", "Value" }`, which rendered every
    // header as "undefined:".
    private static object[] ProjectHeaders(IEnumerable<KeyValuePair<string, string>> headers) =>
        headers.Select(h => (object)new { key = h.Key, value = h.Value }).ToArray();

    private static object ProjectFull(InterceptedFlow flow) => new
    {
        id = flow.Id,
        capturedAt = flow.CapturedAt,
        method = flow.Method,
        url = flow.Url,
        path = flow.Path,
        scheme = flow.Scheme,
        requestHeaders = ProjectHeaders(flow.RequestHeaders),
        requestBody = flow.RequestBody,
        requestBodyBase64 = flow.RequestBodyBase64,
        requestBodyTruncated = flow.RequestBodyTruncated,
        responseStatus = flow.ResponseStatus,
        responseHeaders = ProjectHeaders(flow.ResponseHeaders),
        responseBody = flow.ResponseBody,
        responseBodyBase64 = flow.ResponseBodyBase64,
        responseBodyTruncated = flow.ResponseBodyTruncated,
        streaming = flow.Streaming,
        latencyMs = flow.LatencyMs,
        error = flow.Error,
        mocked = flow.Mocked,
        mockRuleId = flow.MockRuleId,
    };

    /// <summary>
    /// Project an intercepted flow into the on-disk Bowire-recording shape.
    /// Same surface as
    /// <c>BowireProxyEndpoints.ToRecording</c> so the workbench's
    /// import path doesn't have to branch on the source rail.
    /// </summary>
    private static BowireRecording ToRecording(InterceptedFlow flow)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in flow.RequestHeaders)
        {
            if (!headers.ContainsKey(k)) headers[k] = v;
        }

        Uri.TryCreate(flow.Url, UriKind.Absolute, out var parsed);
        var httpPath = parsed is null ? flow.Path : parsed.PathAndQuery;

        var step = new BowireRecordingStep
        {
            Id = Guid.NewGuid().ToString("N"),
            CapturedAt = flow.CapturedAt.ToUnixTimeMilliseconds(),
            Protocol = "rest",
            Service = parsed?.Host ?? "",
            Method = flow.Method,
            MethodType = "Unary",
            ServerUrl = parsed is null ? null : $"{parsed.Scheme}://{parsed.Authority}",
            HttpVerb = flow.Method,
            HttpPath = httpPath,
            Body = flow.RequestBody,
            Status = flow.ResponseStatus == 0
                ? "Error"
                : flow.ResponseStatus.ToString(CultureInfo.InvariantCulture),
            DurationMs = flow.LatencyMs,
            Response = flow.ResponseBody,
            Metadata = headers,
        };

        var recording = new BowireRecording
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"intercepted-{flow.Id}",
            Description = $"Captured by Bowire interceptor at {flow.CapturedAt:O}",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        recording.Steps.Add(step);
        return recording;
    }
}
