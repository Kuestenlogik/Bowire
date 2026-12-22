// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.Benchmarking;

/// <summary>
/// #621 — the rates a run's cost expressions use, as they were when the run
/// started: from configuration, or fetched from a provider that serves its
/// own. Recorded in the report beside the cost they produced, so a figure is
/// only ever compared with one made at the same rates.
/// </summary>
public sealed record BowirePriceProfile
{
    /// <summary>The profile's name in configuration.</summary>
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>The rates, by name (<c>input</c>, <c>output</c>, <c>cache-read</c> …).</summary>
    [JsonPropertyName("rates")]
    public required IReadOnlyDictionary<string, double> Rates { get; init; }

    /// <summary>Where they came from: <c>configuration</c>, or the URL they were fetched from.</summary>
    [JsonPropertyName("source")]
    public required string Source { get; init; }

    /// <summary>When they were read.</summary>
    [JsonPropertyName("resolvedAt")]
    public DateTimeOffset ResolvedAt { get; init; }
}

/// <summary>
/// #621 — price profiles from configuration, under
/// <c>Bowire:Benchmark:PriceProfiles:&lt;name&gt;</c>:
/// <code>
/// "model-a":  { "Rates": { "input": 0.0000030, "output": 0.0000150 } }
/// "router-b": { "Url": "https://router.example/api/v1/models",
///               "Rates": { "input": "data[id=model-b].pricing.prompt",
///                          "output": "data[id=model-b].pricing.completion" } }
/// </code>
/// With a <c>Url</c> the rates are paths into the provider's answer (the
/// syntax of a metric expression's references), read once when the run starts.
/// </summary>
public static class BowirePriceProfiles
{
    /// <summary>The configuration section the profiles live in.</summary>
    public const string Section = "Bowire:Benchmark:PriceProfiles";

    /// <summary>The names of the configured profiles.</summary>
    public static IReadOnlyList<string> Names(IConfiguration? configuration) =>
        configuration is null ? [] : [.. configuration.GetSection(Section).GetChildren().Select(c => c.Key).Order(StringComparer.Ordinal)];

    /// <summary>
    /// #1123 — the names of the rates the profile <paramref name="name"/>
    /// declares, without resolving them (no request to a provider); null when
    /// no such profile is configured.
    /// </summary>
    public static IReadOnlyList<string>? RateNames(IConfiguration? configuration, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var section = configuration?.GetSection(Section).GetSection(name);
        if (section is null || !section.Exists()) return null;
        return [.. section.GetSection("Rates").GetChildren().Select(c => c.Key).Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Resolve the profile <paramref name="name"/>. Throws
    /// <see cref="InvalidOperationException"/> with a readable message when it
    /// is not configured, a rate is not a number, or the provider's rates cannot be read.
    /// </summary>
    public static async Task<BowirePriceProfile> ResolveAsync(
        IConfiguration? configuration, string name, HttpClient http, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(http);
        var section = configuration?.GetSection(Section).GetSection(name);
        if (section is null || !section.Exists())
        {
            var known = Names(configuration);
            throw new InvalidOperationException($"no price profile '{name}' in {Section}"
                + (known.Count > 0 ? $" (configured: {string.Join(", ", known)})" : " (none is configured)"));
        }

        var rates = section.GetSection("Rates").GetChildren().ToList();
        if (rates.Count == 0) throw new InvalidOperationException($"the price profile '{name}' has no Rates");
        var url = section["Url"];
        var resolved = new SortedDictionary<string, double>(StringComparer.Ordinal);

        if (string.IsNullOrWhiteSpace(url))
        {
            foreach (var rate in rates)
            {
                if (!double.TryParse(rate.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    throw new InvalidOperationException($"the rate '{rate.Key}' of the price profile '{name}' is not a number: '{rate.Value}'");
                resolved[rate.Key] = value;
            }
            return new BowirePriceProfile { Name = name, Rates = resolved, Source = "configuration", ResolvedAt = DateTimeOffset.UtcNow };
        }

        JsonElement root;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            foreach (var header in section.GetSection("Headers").GetChildren())
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"the price profile '{name}' could not read its rates from {url}: HTTP {(int)response.StatusCode}");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            root = doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"the price profile '{name}' could not read its rates from {url}: {ex.Message}", ex);
        }

        foreach (var rate in rates)
        {
            if (!BowireMetricExpression.TryResolve(root, rate.Value ?? "", out var value, out var reason))
                throw new InvalidOperationException($"the rate '{rate.Key}' of the price profile '{name}' is not in the answer of {url}: {reason}");
            resolved[rate.Key] = value;
        }
        return new BowirePriceProfile { Name = name, Rates = resolved, Source = url, ResolvedAt = DateTimeOffset.UtcNow };
    }
}
