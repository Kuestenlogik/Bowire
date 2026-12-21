// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Net;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kuestenlogik.Bowire.Flows;

/// <summary>
/// #1050 — the workbench's half of a step's stream expectation. The browser
/// cannot hold a subscription across its own call, so it asks for one here
/// before the step (<c>POST /api/flows/stream-watch</c>, answered once the
/// subscription is in place), runs the step, and then asks whether the frames
/// arrived (<c>POST /api/flows/stream-watch/{id}/await</c>). The watch is the
/// one <c>bowire test</c> uses, so the result reads the same in both.
/// </summary>
/// <remarks>
/// A watch is ended by its await, by <c>DELETE /api/flows/stream-watch/{id}</c>
/// when the step fails before it, or, if neither comes, after
/// <c>Bowire:Flows:StreamWatchLifetimeMs</c> (10 minutes by default).
/// </remarks>
public sealed class BowireFlowStreamEndpoints : IBowireEndpointContribution
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
    };

    private static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(10);

    private static readonly ConcurrentDictionary<string, OpenWatch> Watches = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints, string basePath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapPost($"{basePath}/api/flows/stream-watch", async (HttpContext ctx) =>
        {
            StreamWatchRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<StreamWatchRequest>(ctx.Request.Body, JsonOptions, ctx.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Error("Invalid JSON: " + ex.Message, 400);
            }
            if (request is null || string.IsNullOrWhiteSpace(request.Method))
                return Error("A stream method is required.", 400);

            var options = ctx.RequestServices.GetService<IOptions<BowireOptions>>()?.Value;
            var rawServerUrl = request.ServerUrl ?? string.Empty;
            if (BowireTargetPolicy.For(options, ctx.Request).Refuse(ctx, rawServerUrl) is { } refused)
                return refused;
            var (hint, serverUrl) = BowireServerUrl.Parse(rawServerUrl);

            var registry = ctx.RequestServices.GetService<BowireProtocolRegistry>() ?? BowireEndpointHelpers.GetRegistry();
            var protocolId = hint ?? request.Protocol;
            var protocol = string.IsNullOrEmpty(protocolId) ? registry.DefaultProtocol() : registry.GetById(protocolId);
            if (protocol is null)
                return Error($"Protocol '{protocolId ?? "<any>"}' is not loaded.", 400);

            // #1168 — the stream goes through the request's pipeline.
            var pipeline = new BowireInvocationPipeline(registry, options ?? new BowireOptions(),
                BowireTargetPolicy.For(options, ctx.Request), ctx.RequestServices);
            var watch = new FlowStreamWatch(protocol, pipeline);
            try
            {
                await watch.StartAsync(serverUrl, request.Service ?? string.Empty, request.Method, request.Body, null, ctx.RequestAborted);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
            {
                await watch.DisposeAsync();
                return Error($"The stream could not be subscribed: {ex.Message}", 502);
            }

            var id = Guid.NewGuid().ToString("N");
            var configuration = ctx.RequestServices.GetService<IConfiguration>();
            Watches[id] = new OpenWatch(watch, LifetimeOf(configuration?["Bowire:Flows:StreamWatchLifetimeMs"]), () => EndAsync(id));
            return Results.Json(new { id, confirmed = watch.Confirmed }, JsonOptions);
        }).ExcludeFromDescription();

        endpoints.MapPost($"{basePath}/api/flows/stream-watch/{{id}}/await", async (HttpContext ctx, string id) =>
        {
            FlowStreamExpectation? expectation;
            try
            {
                expectation = await JsonSerializer.DeserializeAsync<FlowStreamExpectation>(ctx.Request.Body, JsonOptions, ctx.RequestAborted);
            }
            catch (JsonException ex)
            {
                await EndAsync(id);
                return Error("Invalid JSON: " + ex.Message, 400);
            }
            if (!Watches.TryRemove(id, out var open))
                return Error($"No stream watch '{id}': it ended or was never opened.", 404);

            await using (open)
            {
                if (expectation is null) return Error("A stream expectation is required.", 400);
                var configured = ctx.RequestServices.GetService<IConfiguration>()?["Bowire:Flows:StreamTimeoutMs"];
                var result = await open.Watch.AwaitAsync(expectation, FlowStreamWatch.TimeoutOf(expectation, configured), ctx.RequestAborted);
                return Results.Json(new
                {
                    passed = result.Passed,
                    expected = result.Expected,
                    actual = result.Actual,
                    message = result.Message,
                    confirmed = open.Watch.Confirmed,
                }, JsonOptions);
            }
        }).ExcludeFromDescription();

        endpoints.MapDelete($"{basePath}/api/flows/stream-watch/{{id}}", async (string id) =>
        {
            await EndAsync(id);
            return Results.NoContent();
        }).ExcludeFromDescription();
    }

    private static IResult Error(string message, int status) =>
        Results.Json(new { error = message }, JsonOptions, statusCode: status);

    private static TimeSpan LifetimeOf(string? configuredMs) =>
        int.TryParse(configuredMs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) && ms > 0
            ? TimeSpan.FromMilliseconds(ms)
            : DefaultLifetime;

    private static async Task EndAsync(string id)
    {
        if (Watches.TryRemove(id, out var open)) await open.DisposeAsync();
    }

    /// <summary>What the workbench asks to watch: the step's stream expectation without its conditions.</summary>
    private sealed class StreamWatchRequest
    {
        public string? Protocol { get; set; }
        public string? ServerUrl { get; set; }
        public string? Service { get; set; }
        public string? Method { get; set; }
        public string? Body { get; set; }
    }

    /// <summary>A started watch, ended after its lifetime if nobody awaits or deletes it.</summary>
    private sealed class OpenWatch : IAsyncDisposable
    {
        private readonly CancellationTokenSource _expiry;
        private readonly CancellationTokenRegistration _onExpiry;

        public OpenWatch(FlowStreamWatch watch, TimeSpan lifetime, Func<Task> expire)
        {
            Watch = watch;
            _expiry = new CancellationTokenSource(lifetime);
            // Off the timer thread: ending the watch disposes this registration.
            _onExpiry = _expiry.Token.Register(() => _ = Task.Run(expire));
        }

        public FlowStreamWatch Watch { get; }

        public async ValueTask DisposeAsync()
        {
            await _onExpiry.DisposeAsync();
            _expiry.Dispose();
            await Watch.DisposeAsync();
        }
    }
}
