// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Net;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kuestenlogik.Bowire.Flows;

/// <summary>
/// #1051 — the workbench's replay step: <c>POST /api/flows/replay</c> with
/// the step's replay block (its recording inline, variables already
/// substituted by the browser) plays the recording back through the same
/// <see cref="FlowReplay"/> <c>bowire test</c> uses, and answers with how it
/// went. Every server URL a send dials passes this host's target policy.
/// </summary>
public sealed class BowireFlowReplayEndpoints : IBowireEndpointContribution
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints, string basePath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapPost($"{basePath}/api/flows/replay", async (HttpContext ctx) =>
        {
            FlowReplaySpec? spec;
            try
            {
                spec = await JsonSerializer.DeserializeAsync<FlowReplaySpec>(ctx.Request.Body, JsonOptions, ctx.RequestAborted);
            }
            catch (JsonException ex)
            {
                return Error("Invalid JSON: " + ex.Message, 400);
            }
            if (spec?.Recording is null)
                return Error("A replay needs its recording.", 400);

            var registry = ctx.RequestServices.GetService<BowireProtocolRegistry>() ?? BowireEndpointHelpers.GetRegistry();
            var sends = FlowReplay.SendsOf(spec.Recording, registry, spec, out var skipped);
            if (sends.Count == 0)
            {
                return Error(skipped > 0
                    ? $"None of the recording's {skipped} step(s) or frame(s) can be sent again."
                    : "The recording has no steps to play.", 400);
            }

            // #1168 — through the request's pipeline: the host's target policy
            // (with its own origin), trace stamp and error shape.
            var options = ctx.RequestServices.GetService<IOptions<BowireOptions>>()?.Value ?? new BowireOptions();
            var pipeline = new BowireInvocationPipeline(registry, options, BowireTargetPolicy.For(options, ctx.Request), ctx.RequestServices);
            var outcome = await FlowReplay.PlayAsync(sends, pipeline, FlowReplay.IsOriginalPace(spec.Pace),
                string.IsNullOrEmpty(spec.ServerUrl) ? null : spec.ServerUrl,
                resolve: null, skipped, ctx.RequestAborted);
            return Results.Json(new
            {
                completed = outcome.Completed,
                sent = outcome.Sent,
                total = outcome.Total,
                skipped = outcome.Skipped,
                durationMs = outcome.DurationMs,
                error = outcome.Error,
            }, JsonOptions);
        }).ExcludeFromDescription();
    }

    private static IResult Error(string message, int status) =>
        Results.Json(new { error = message }, JsonOptions, statusCode: status);
}
