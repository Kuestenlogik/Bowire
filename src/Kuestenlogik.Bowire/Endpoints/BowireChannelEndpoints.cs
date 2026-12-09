// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Semantics.Detectors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Endpoints;

/// <summary>
/// Maps the four protocol-agnostic channel endpoints used for duplex
/// and client-streaming calls — open, send, close, and the SSE stream
/// of incoming responses. State for the open channels lives in
/// <see cref="ChannelStore"/>.
/// </summary>
internal static class BowireChannelEndpoints
{
    public static IEndpointRouteBuilder MapBowireChannelEndpoints(
        this IEndpointRouteBuilder endpoints, BowireOptions options, string basePath)
    {
        // Open a channel
        endpoints.MapPost($"{basePath}/api/channel/open", async (HttpContext ctx) =>
        {
            var body = await JsonSerializer.DeserializeAsync<ChannelOpenRequest>(
                ctx.Request.Body, BowireEndpointHelpers.JsonOptions, ctx.RequestAborted);

            if (body is null || string.IsNullOrEmpty(body.Service) || string.IsNullOrEmpty(body.Method))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Channel open requires 'service' and 'method'",
                    status: 400,
                    instance: "/api/channel/open");

            var serverUrl = ctx.Request.Query["serverUrl"].FirstOrDefault()
                ?? BowireEndpointHelpers.ResolveServerUrl(options, ctx.Request);
            try
            {
                var opened = await BowireInvocationPipeline.ForRequest(options, ctx).OpenChannelAsync(
                    new BowireInvocation(serverUrl, body.Protocol, body.Service, body.Method, [], body.Metadata)
                    {
                        MethodType = body.MethodType,
                    },
                    ctx.RequestAborted).ConfigureAwait(false);
                var channel = opened.Channel;
                ChannelStore.Add(channel, opened.Service, opened.Method);

                return Results.Json(new
                {
                    channelId = channel.Id,
                    clientStreaming = channel.IsClientStreaming,
                    serverStreaming = channel.IsServerStreaming,
                    // Null for protocols that don't negotiate one.
                    subProtocol = channel.NegotiatedSubProtocol
                }, BowireEndpointHelpers.JsonOptions);
            }
            catch (BowireInvocationException ex)
            {
                return BowireInvokeEndpoints.ToProblem(ex, "/api/channel/open");
            }
        }).ExcludeFromDescription();

        // Send a message to an open channel
        endpoints.MapPost($"{basePath}/api/channel/{{id}}/send", async (string id, HttpContext ctx) =>
        {
            var body = await JsonSerializer.DeserializeAsync<ChannelSendRequest>(
                ctx.Request.Body, BowireEndpointHelpers.JsonOptions, ctx.RequestAborted);

            if (body is null || string.IsNullOrEmpty(body.Message))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Channel send requires a 'message' field",
                    status: 400,
                    instance: $"/api/channel/{id}/send");

            var channel = ChannelStore.Get(id);
            if (channel is null)
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:channel:not-found",
                    title: $"Channel {id} not found",
                    status: 404,
                    detail: "The channel may have been closed or never existed. Re-open via POST /api/channel/open.",
                    instance: $"/api/channel/{id}/send",
                    extensions: new Dictionary<string, object?> { ["channelId"] = id });

            if (channel.IsClosed)
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:channel:closed",
                    title: $"Channel {id} is closed",
                    status: 400,
                    instance: $"/api/channel/{id}/send",
                    extensions: new Dictionary<string, object?> { ["channelId"] = id });

            try
            {
                var sent = await channel.SendAsync(body.Message, ctx.RequestAborted);
                return Results.Json(new { sent, sequence = channel.SentCount }, BowireEndpointHelpers.JsonOptions);
            }
            // Plugin SendAsync calls into 3rd-party transports —
            // unbounded failure surface. See open-channel catch above.
#pragma warning disable CA1031 // Do not catch general exception types
            catch (Exception ex)
#pragma warning restore CA1031
            {
                BowireEndpointHelpers.GetLogger(ctx).LogWarning(ex,
                    "Channel send failed for channel {ChannelId}", BowireEndpointHelpers.SafeLog(id));
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:channel:send-failed",
                    title: $"Couldn't send on channel {id}",
                    status: 500,
                    detail: ex.Message,
                    instance: $"/api/channel/{id}/send",
                    extensions: new Dictionary<string, object?> {
                        ["channelId"] = id,
                        ["exceptionType"] = ex.GetType().Name,
                    });
            }
        }).ExcludeFromDescription();

        // Close the request stream
        endpoints.MapPost($"{basePath}/api/channel/{{id}}/close", async (string id) =>
        {
            var channel = ChannelStore.Get(id);
            if (channel is null)
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:channel:not-found",
                    title: $"Channel {id} not found",
                    status: 404,
                    instance: $"/api/channel/{id}/close",
                    extensions: new Dictionary<string, object?> { ["channelId"] = id });

            await channel.CloseAsync();
            return Results.Json(new { closed = true, sentCount = channel.SentCount }, BowireEndpointHelpers.JsonOptions);
        }).ExcludeFromDescription();

        // SSE stream of responses from the channel
        endpoints.MapGet($"{basePath}/api/channel/{{id}}/responses", async (string id, HttpContext ctx) =>
        {
            var channel = ChannelStore.Get(id);
            if (channel is null)
            {
                ctx.Response.StatusCode = 404;
                await ctx.Response.WriteAsync("Channel not found.");
                return;
            }

            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Connection = "keep-alive";

            // Flush the headers immediately so the browser's EventSource
            // transitions from CONNECTING to OPEN before we block on
            // ReadResponsesAsync. Without this flush, the SSE connection
            // stays in CONNECTING state and never receives messages.
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

            try
            {
                // timestampMs is the offset from the start of the SSE
                // subscription on the server clock. Paired with the sent-side
                // timestamps the client captures locally, this is enough for
                // Phase-2 mock replay to pace the duplex session at the
                // original cadence.
                var streamStartMs = Environment.TickCount64;
                var index = 0;

                // #1127 — received frames go through the frame-semantics
                // detectors like a server stream's, before the frame is sent,
                // so the viewers it calls for are known when the workbench
                // draws it. The prober keeps its own first-N limit.
                var prober = ctx.RequestServices.GetService<IFrameProber>();
                var route = ChannelStore.MethodOf(id);

                await foreach (var response in channel.ReadResponsesAsync(ctx.RequestAborted))
                {
                    if (route is { } r) FrameProbingMiddleware.Observe(prober, r.Service, r.Method, response);
                    var eventData = JsonSerializer.Serialize(new
                    {
                        index,
                        data = response,
                        timestampMs = Environment.TickCount64 - streamStartMs
                    }, BowireEndpointHelpers.JsonOptions);

                    await ctx.Response.WriteAsync($"data: {eventData}\n\n", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    index++;
                }

                // Channel completed
                var doneData = JsonSerializer.Serialize(new
                {
                    sentCount = channel.SentCount,
                    durationMs = channel.ElapsedMs
                }, BowireEndpointHelpers.JsonOptions);
                await ctx.Response.WriteAsync($"event: done\ndata: {doneData}\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // Client disconnected
            }
            // Plugin ReadResponsesAsync + Response.WriteAsync surface:
            // unbounded plugin failures + SSE write failures. Logged +
            // serialised back to the client as an error event before
            // the stream closes; must absorb literally anything.
#pragma warning disable CA1031 // Do not catch general exception types
            catch (Exception ex)
#pragma warning restore CA1031
            {
                BowireEndpointHelpers.GetLogger(ctx).LogWarning(ex,
                    "Channel response stream failed for channel {ChannelId}", BowireEndpointHelpers.SafeLog(id));
                var errorData = JsonSerializer.Serialize(new { error = ex.Message }, BowireEndpointHelpers.JsonOptions);
                await ctx.Response.WriteAsync($"event: error\ndata: {errorData}\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
            finally
            {
                ChannelStore.Remove(id);
                await channel.DisposeAsync();
            }
        }).ExcludeFromDescription();

        return endpoints;
    }

    private sealed record ChannelOpenRequest(
        string Service,
        string Method,
        string? Protocol,
        Dictionary<string, string>? Metadata,
        string? MethodType = null);

    /// <summary>
    /// #1002 - the method type the caller asked for, as the
    /// <see cref="BowireMetadataKeys.MethodType"/> marker; the metadata
    /// unchanged when it names none.
    /// </summary>
    private sealed record ChannelSendRequest(
        string Message);
}
