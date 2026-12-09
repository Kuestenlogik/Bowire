// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kuestenlogik.Bowire.Endpoints;

/// <summary>
/// The REST invoke routes, as thin adapters over <see cref="BowireInvocationPipeline"/>:
/// unary, prepare, and the SSE stream. Every step of a call lives in the pipeline.
/// </summary>
internal static class BowireInvokeEndpoints
{
    public static IEndpointRouteBuilder MapBowireInvokeEndpoints(
        this IEndpointRouteBuilder endpoints, BowireOptions options, string basePath)
    {
        endpoints.MapPost($"{basePath}/api/invoke", async (HttpContext ctx) =>
        {
            var (body, problem) = await ReadBodyAsync(ctx, "/api/invoke").ConfigureAwait(false);
            if (problem is not null) return problem;
            try
            {
                var outcome = await BowireInvocationPipeline.ForRequest(options, ctx)
                    .InvokeAsync(body!.ToInvocation(ServerUrl(options, ctx)), ctx.RequestAborted).ConfigureAwait(false);
                var result = outcome.Result;
                return Results.Json(new
                {
                    response = result.Response,
                    duration_ms = result.DurationMs,
                    status = result.Status,
                    metadata = result.Metadata,
                    trace_id = outcome.TraceId,
                    response_binary = result.ResponseBinary is { } rb ? Convert.ToBase64String(rb) : null,
                    discriminator = outcome.Discriminator,
                    interpretations = outcome.Interpretations,
                }, BowireEndpointHelpers.JsonOptions);
            }
            catch (BowireInvocationException ex)
            {
                return ToProblem(ex, "/api/invoke");
            }
        }).ExcludeFromDescription();

        // #1064 — the request a plugin would send, without sending it.
        endpoints.MapPost($"{basePath}/api/invoke/prepare", async (HttpContext ctx) =>
        {
            var (body, problem) = await ReadBodyAsync(ctx, "/api/invoke/prepare").ConfigureAwait(false);
            if (problem is not null) return problem;
            try
            {
                var prepared = await BowireInvocationPipeline.ForRequest(options, ctx)
                    .PrepareAsync(body!.ToInvocation(ServerUrl(options, ctx)), ctx.RequestAborted).ConfigureAwait(false);
                return Results.Json(new
                {
                    httpMethod = prepared.HttpMethod,
                    url = prepared.Url,
                    headers = prepared.Headers,
                    body = prepared.Body,
                }, BowireEndpointHelpers.JsonOptions);
            }
            catch (BowireInvocationException ex)
            {
                return ToProblem(ex, "/api/invoke/prepare");
            }
        }).ExcludeFromDescription();

        // SSE for server-streaming calls.
        endpoints.MapGet($"{basePath}/api/invoke/stream", async (HttpContext ctx) =>
        {
            var service = ctx.Request.Query["service"].ToString();
            var method = ctx.Request.Query["method"].ToString();
            if (string.IsNullOrEmpty(service) || string.IsNullOrEmpty(method))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync("Missing 'service' or 'method' query parameter.").ConfigureAwait(false);
                return;
            }

            var call = new BowireInvocation(
                ServerUrl(options, ctx), ctx.Request.Query["protocol"].FirstOrDefault(), service, method,
                ParseOrDefault<List<string>>(ctx.Request.Query["messages"].ToString()) ?? ["{}"],
                ParseOrDefault<Dictionary<string, string>>(ctx.Request.Query["metadata"].ToString()));

            var pipeline = BowireInvocationPipeline.ForRequest(options, ctx);
            // Before the SSE headers go out, so the refusal is a plain problem+json 403.
            if (!BowireTargetPolicy.For(options, ctx.Request).Allows(call.ServerUrl))
            {
                await BowireTargetPolicy.For(options, ctx.Request).Refuse(ctx, call.ServerUrl)!
                    .ExecuteAsync(ctx).ConfigureAwait(false);
                return;
            }

            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Connection = "keep-alive";

            var traceTask = Task.CompletedTask;
            try
            {
                await foreach (var frame in pipeline.StreamAsync(call,
                    traceId => traceTask = traceId is null
                        ? Task.CompletedTask
                        : WriteEventAsync(ctx, "trace", new { traceId }),
                    ctx.RequestAborted).ConfigureAwait(false))
                {
                    await traceTask.ConfigureAwait(false);
                    await WriteEventAsync(ctx, null, new
                    {
                        index = frame.Index,
                        data = frame.Data,
                        timestampMs = frame.TimestampMs,
                        responseBinary = frame.Binary is { } b ? Convert.ToBase64String(b.Span) : null,
                        discriminator = frame.Discriminator,
                        interpretations = frame.Interpretations,
                        error = frame.Error,
                        traceId = frame.TraceId,
                    }).ConfigureAwait(false);
                }
                await traceTask.ConfigureAwait(false);
                await ctx.Response.WriteAsync("event: done\ndata: {}\n\n", ctx.RequestAborted).ConfigureAwait(false);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (BowireInvocationException ex) when (ex.Failure == BowireInvocationFailure.Canceled)
            {
                // Client disconnected — normal for streaming.
            }
            catch (OperationCanceledException)
            {
                // Client disconnected — normal for streaming.
            }
            catch (BowireInvocationException ex)
            {
                await WriteEventAsync(ctx, "error", new { error = ex.Message }).ConfigureAwait(false);
            }
        }).ExcludeFromDescription();

        return endpoints;
    }

    private static async Task WriteEventAsync(HttpContext ctx, string? name, object payload)
    {
        var data = JsonSerializer.Serialize(payload, BowireEndpointHelpers.JsonOptions);
        var text = name is null ? $"data: {data}\n\n" : $"event: {name}\ndata: {data}\n\n";
        await ctx.Response.WriteAsync(text, ctx.RequestAborted).ConfigureAwait(false);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted).ConfigureAwait(false);
    }

    private static T? ParseOrDefault<T>(string json) where T : class
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, BowireEndpointHelpers.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ServerUrl(BowireOptions options, HttpContext ctx)
        => ctx.Request.Query["serverUrl"].FirstOrDefault() ?? BowireEndpointHelpers.ResolveServerUrl(options, ctx.Request);

    private static async Task<(InvokeRequest? Body, IResult? Problem)> ReadBodyAsync(HttpContext ctx, string instance)
    {
        try
        {
            var body = await JsonSerializer.DeserializeAsync<InvokeRequest>(
                ctx.Request.Body, BowireEndpointHelpers.JsonOptions, ctx.RequestAborted).ConfigureAwait(false);
            return body is null
                ? (null, BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Request body is missing or malformed",
                    status: 400,
                    detail: "The invoke endpoints take a JSON body with { protocol, service, method, messages, ... }.",
                    instance: instance))
                : (body, null);
        }
        catch (JsonException ex)
        {
            return (null, BowireEndpointHelpers.Problem(
                type: "urn:bowire:invalid-input", title: "Request body isn't valid JSON",
                status: 400, detail: ex.Message, instance: instance));
        }
    }

    internal static IResult ToProblem(BowireInvocationException ex, string instance)
    {
        var (type, status) = ex.Failure switch
        {
            BowireInvocationFailure.InvalidInput => ("urn:bowire:invalid-input", 400),
            BowireInvocationFailure.TargetNotAllowed => (BowireTargetPolicy.RefusedProblemType, 403),
            BowireInvocationFailure.NoPlugin => ("urn:bowire:invoke:no-plugin", 502),
            BowireInvocationFailure.RestPluginRequired => ("urn:bowire:invoke:rest-plugin-required", 501),
            BowireInvocationFailure.NoPreview => ("urn:bowire:invoke:no-preview", 404),
            BowireInvocationFailure.ChannelUnsupported => ("urn:bowire:channel:unsupported", 400),
            BowireInvocationFailure.Canceled => ("urn:bowire:canceled", 502),
            _ => ("urn:bowire:invoke:upstream-error", 502),
        };
        return BowireEndpointHelpers.Problem(
            type: type,
            title: ex.Failure.ToString(),
            status: status,
            detail: ex.Message,
            instance: instance,
            extensions: ex.Details.ToDictionary(kv => kv.Key, kv => (object?)kv.Value, StringComparer.Ordinal));
    }

    private sealed record InvokeRequest(
        string Service,
        string Method,
        List<string>? Messages,
        Dictionary<string, string>? Metadata,
        string? Protocol)
    {
        public TranscodedMethodInfo? TranscodedMethod { get; init; }

        /// <summary>#290 — base64 binary request body.</summary>
        public string? BodyBinary { get; init; }

        public string? BodyBinaryContentType { get; init; }

        public string? BodyBinaryName { get; init; }

        public BowireInvocation ToInvocation(string serverUrl) =>
            new(serverUrl, Protocol, Service ?? "", Method ?? "", Messages ?? ["{}"], Metadata)
            {
                TranscodedMethod = TranscodedMethod,
                BodyBinary = string.IsNullOrEmpty(BodyBinary) ? default : Convert.FromBase64String(BodyBinary),
                BodyBinaryContentType = BodyBinaryContentType,
                BodyBinaryName = BodyBinaryName,
            };
    }
}
