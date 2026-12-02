// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Benchmarking;

/// <summary>#621 — mounts the response-metric API the Benchmarks rail evaluates through.</summary>
public sealed class BowireResponseMetricEndpointContribution : IBowireEndpointContribution
{
    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints, string basePath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapBowireResponseMetricEndpoints(basePath);
    }
}

/// <summary>#621 — a run's declared metrics and the price profile they read.</summary>
/// <param name="Metrics">The metrics as <c>name=expression</c>.</param>
/// <param name="PriceProfile">The price profile's name, if the expressions use rates.</param>
public sealed record BowireResponseMetricPrepareRequest(IReadOnlyList<string>? Metrics, string? PriceProfile);

/// <summary>#621 — one response to evaluate: its body and its headers.</summary>
/// <param name="Body">The response body.</param>
/// <param name="Headers">The response headers / metadata.</param>
public sealed record BowireResponseMetricSample(string? Body, Dictionary<string, string>? Headers);

/// <summary>#621 — a batch of responses to evaluate against the run's metrics, at the run's pinned rates.</summary>
/// <param name="Metrics">The metrics as <c>name=expression</c>.</param>
/// <param name="Rates">The rates the run pinned when it started.</param>
/// <param name="Responses">The responses, in call order.</param>
public sealed record BowireResponseMetricEvaluateRequest(
    IReadOnlyList<string>? Metrics, Dictionary<string, double>? Rates, IReadOnlyList<BowireResponseMetricSample>? Responses);

/// <summary>
/// #621 — the HTTP surface behind the rail's response metrics. The rail
/// runs its calls in the browser; the expressions are evaluated here, by the
/// same code <c>bowire bench run</c> uses, so a metric reads the same in both.
/// </summary>
public static class BowireResponseMetricEndpoints
{
    /// <summary>The most responses one evaluate request may carry.</summary>
    public const int MaxResponsesPerRequest = 500;

    /// <summary>Map the endpoints under <paramref name="basePath"/>.</summary>
    public static IEndpointRouteBuilder MapBowireResponseMetricEndpoints(this IEndpointRouteBuilder endpoints, string basePath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // The configured profiles, by name: the rail offers them in a picker.
        endpoints.MapGet($"{basePath}/api/benchmarks/price-profiles", (HttpContext http) =>
                Results.Ok(new { profiles = BowirePriceProfiles.Names(http.RequestServices.GetService<IConfiguration>()) }))
            .ExcludeFromDescription();

        // Before a run: the metrics parse, and the profile's rates are read
        // once and returned, so the run evaluates at rates it can report.
        endpoints.MapPost($"{basePath}/api/benchmarks/response-metrics/prepare",
            async (BowireResponseMetricPrepareRequest body, HttpContext http, CancellationToken ct) =>
            {
                if (!TryParseAll(body?.Metrics, out var metrics, out var error)) return Results.BadRequest(new { error });
                BowirePriceProfile? profile = null;
                if (!string.IsNullOrWhiteSpace(body?.PriceProfile))
                {
                    try
                    {
                        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                        profile = await BowirePriceProfiles.ResolveAsync(
                            http.RequestServices.GetService<IConfiguration>(), body.PriceProfile!, client, ct).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException ex)
                    {
                        return Results.BadRequest(new { error = ex.Message });
                    }
                }
                var unpriced = metrics.SelectMany(m => m.Expression.Rates).FirstOrDefault(r => profile is null || !profile.Rates.ContainsKey(r));
                if (unpriced is not null)
                {
                    return Results.BadRequest(new
                    {
                        error = profile is null
                            ? $"rate.{unpriced} needs a price profile that has it"
                            : $"the price profile '{profile.Name}' has no rate '{unpriced}'",
                    });
                }
                return Results.Ok(new
                {
                    metrics = metrics.Select(m => new { name = m.Name, expression = m.Expression.Source }),
                    priceProfile = profile,
                });
            })
            .ExcludeFromDescription();

        endpoints.MapPost($"{basePath}/api/benchmarks/response-metrics/evaluate",
            (BowireResponseMetricEvaluateRequest body) =>
            {
                if (!TryParseAll(body?.Metrics, out var metrics, out var error)) return Results.BadRequest(new { error });
                var responses = body?.Responses ?? [];
                if (responses.Count > MaxResponsesPerRequest)
                    return Results.BadRequest(new { error = $"at most {MaxResponsesPerRequest} responses per request" });
                var values = responses
                    .Select(r => BowireResponseMetricValue.EvaluateAll(metrics, r?.Body, r?.Headers, body?.Rates)
                        .Select(v => new { name = v.Name, value = v.Value, missing = v.Missing }))
                    .ToList();
                return Results.Ok(new { values });
            })
            .ExcludeFromDescription();

        return endpoints;
    }

    private static bool TryParseAll(IReadOnlyList<string>? specs, out List<BowireResponseMetric> metrics, out string? error)
    {
        metrics = [];
        error = null;
        foreach (var spec in specs ?? [])
        {
            if (!BowireResponseMetric.TryParse(spec, out var metric, out error)) return false;
            if (metrics.Any(m => m.Name == metric!.Name))
            {
                error = $"the metric '{metric!.Name}' is declared twice";
                return false;
            }
            metrics.Add(metric!);
        }
        if (metrics.Count == 0)
        {
            error = "no metric is declared";
            return false;
        }
        return true;
    }
}
