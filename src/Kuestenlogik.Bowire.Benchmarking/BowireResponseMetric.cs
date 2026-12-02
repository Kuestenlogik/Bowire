// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;

namespace Kuestenlogik.Bowire.Benchmarking;

/// <summary>#621 — how a response metric's values over a run are summed up for a threshold.</summary>
public enum BowireMetricAggregation
{
    /// <summary>The total over every call that reported it.</summary>
    Sum,
    /// <summary>The mean.</summary>
    Avg,
    /// <summary>The smallest value.</summary>
    Min,
    /// <summary>The largest value.</summary>
    Max,
    /// <summary>The median (nearest rank).</summary>
    P50,
    /// <summary>The 90th percentile (nearest rank).</summary>
    P90,
    /// <summary>The 95th percentile (nearest rank).</summary>
    P95,
    /// <summary>The 99th percentile (nearest rank).</summary>
    P99,
    /// <summary>How many calls reported it.</summary>
    Count,
}

/// <summary>
/// #621 — a value each response reports, declared for a run as
/// <c>name=expression</c>: <c>tokens-out=usage.completion_tokens</c>,
/// <c>cost=usage.prompt_tokens * rate.input + usage.completion_tokens * rate.output</c>.
/// It is evaluated per completed call and aggregated like a latency, so a
/// threshold reads <c>cost-sum &lt; 0.05</c> or <c>tokens-out-p95 &lt; 2000</c>.
/// </summary>
public sealed class BowireResponseMetric
{
    private BowireResponseMetric(string name, BowireMetricExpression expression)
    {
        Name = name;
        Expression = expression;
    }

    /// <summary>The metric's name: lower-case letters, digits, '-' and '_', starting with a letter.</summary>
    public string Name { get; }

    /// <summary>What is evaluated per response.</summary>
    public BowireMetricExpression Expression { get; }

    /// <summary>Parse <c>name=expression</c>; false with a readable <paramref name="error"/>.</summary>
    public static bool TryParse(string? spec, out BowireResponseMetric? metric, out string? error)
    {
        metric = null;
        error = null;
        var eq = spec?.IndexOf('=', StringComparison.Ordinal) ?? -1;
        if (spec is null || eq <= 0)
        {
            error = $"'{spec}' is not name=expression";
            return false;
        }
        var name = spec[..eq].Trim();
        if (!IsValidName(name))
        {
            error = $"'{name}' is not a metric name: lower-case letters, digits, '-' and '_', starting with a letter";
            return false;
        }
        if (IsReserved(name))
        {
            error = $"'{name}' is taken by a built-in metric (its thresholds would read as {name}-p95 …); choose another name";
            return false;
        }
        if (!BowireMetricExpression.TryParse(spec[(eq + 1)..], out var expression, out error)) return false;
        metric = new BowireResponseMetric(name, expression!);
        return true;
    }

    /// <summary>The spelling of an aggregation in a threshold: <c>sum</c>, <c>p95</c> ….</summary>
    public static string AggregationName(BowireMetricAggregation aggregation) => aggregation switch
    {
        BowireMetricAggregation.Sum => "sum",
        BowireMetricAggregation.Avg => "avg",
        BowireMetricAggregation.Min => "min",
        BowireMetricAggregation.Max => "max",
        BowireMetricAggregation.P50 => "p50",
        BowireMetricAggregation.P90 => "p90",
        BowireMetricAggregation.P95 => "p95",
        BowireMetricAggregation.P99 => "p99",
        BowireMetricAggregation.Count => "count",
        _ => aggregation.ToString(),
    };

    /// <summary>Split <c>tokens-out-p95</c> into the metric's name and its aggregation.</summary>
    public static bool TrySplitThresholdMetric(string text, out string name, out BowireMetricAggregation aggregation)
    {
        name = "";
        aggregation = default;
        var dash = text.LastIndexOf('-');
        if (dash <= 0) return false;
        var suffix = text[(dash + 1)..].ToUpperInvariant();
        BowireMetricAggregation? found = suffix switch
        {
            "SUM" or "TOTAL" => BowireMetricAggregation.Sum,
            "AVG" or "MEAN" => BowireMetricAggregation.Avg,
            "MIN" => BowireMetricAggregation.Min,
            "MAX" => BowireMetricAggregation.Max,
            "P50" or "MED" or "MEDIAN" => BowireMetricAggregation.P50,
            "P90" => BowireMetricAggregation.P90,
            "P95" => BowireMetricAggregation.P95,
            "P99" => BowireMetricAggregation.P99,
            "COUNT" => BowireMetricAggregation.Count,
            _ => null,
        };
        if (found is null || !IsValidName(text[..dash])) return false;
        name = text[..dash];
        aggregation = found.Value;
        return true;
    }

    private static bool IsValidName(string name) =>
        name.Length > 0 && name[0] is >= 'a' and <= 'z'
        && name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_');

    // A name whose thresholds would parse as a built-in metric's ('ttfc-p95', 'error-rate').
    private static bool IsReserved(string name) =>
        Enum.GetValues<BowireMetricAggregation>().Any(a => BowireBenchmarkThreshold.TryParse(
            name + "-" + AggregationName(a) + "<1", out var t, out _) && t!.ResponseMetric is null)
        || BowireBenchmarkThreshold.TryParse(name + "<1", out var bare, out _) && bare!.ResponseMetric is null;
}

/// <summary>#621 — what one response gave a declared metric: its value, or why there is none.</summary>
/// <param name="Name">The metric's name.</param>
/// <param name="Value">The value; null when the response did not yield one.</param>
/// <param name="Missing">Why it did not, e.g. <c>usage.prompt_tokens is missing</c>.</param>
public sealed record BowireResponseMetricValue(string Name, double? Value, string? Missing)
{
    /// <summary>Evaluate every metric against one response.</summary>
    public static IReadOnlyList<BowireResponseMetricValue> EvaluateAll(
        IReadOnlyList<BowireResponseMetric> metrics, string? body,
        IReadOnlyDictionary<string, string>? headers, IReadOnlyDictionary<string, double>? rates)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        if (metrics.Count == 0) return [];
        var context = BowireMetricContext.For(body, headers, rates);
        var values = new BowireResponseMetricValue[metrics.Count];
        for (var i = 0; i < metrics.Count; i++)
        {
            var value = metrics[i].Expression.Evaluate(context, out var missing);
            values[i] = new BowireResponseMetricValue(metrics[i].Name, value, missing);
        }
        return values;
    }
}

/// <summary>
/// #621 — a response metric over a run: the aggregations of the values the
/// calls reported, and how many did not report it, with the first reason.
/// </summary>
public sealed class BowireResponseMetricStats
{
    /// <summary>The metric's name.</summary>
    public required string Name { get; init; }

    /// <summary>Its expression as written.</summary>
    public required string Expression { get; init; }

    /// <summary>Calls that reported a value.</summary>
    public int Count { get; init; }

    /// <summary>Completed calls whose response did not yield a value.</summary>
    public int Missing { get; init; }

    /// <summary>Why the first of them did not, e.g. <c>usage.prompt_tokens is missing</c>.</summary>
    public string? MissingReason { get; init; }

    /// <summary>The total.</summary>
    public double Sum { get; init; }

    /// <summary>The mean; NaN without values.</summary>
    public double Avg { get; init; } = double.NaN;

    /// <summary>The smallest; NaN without values.</summary>
    public double Min { get; init; } = double.NaN;

    /// <summary>The largest; NaN without values.</summary>
    public double Max { get; init; } = double.NaN;

    /// <summary>The median; NaN without values.</summary>
    public double P50 { get; init; } = double.NaN;

    /// <summary>The 90th percentile; NaN without values.</summary>
    public double P90 { get; init; } = double.NaN;

    /// <summary>The 95th percentile; NaN without values.</summary>
    public double P95 { get; init; } = double.NaN;

    /// <summary>The 99th percentile; NaN without values.</summary>
    public double P99 { get; init; } = double.NaN;

    /// <summary>The value of one aggregation.</summary>
    public double Value(BowireMetricAggregation aggregation) => aggregation switch
    {
        BowireMetricAggregation.Sum => Sum,
        BowireMetricAggregation.Avg => Avg,
        BowireMetricAggregation.Min => Min,
        BowireMetricAggregation.Max => Max,
        BowireMetricAggregation.P50 => P50,
        BowireMetricAggregation.P90 => P90,
        BowireMetricAggregation.P95 => P95,
        BowireMetricAggregation.P99 => P99,
        BowireMetricAggregation.Count => Count,
        _ => double.NaN,
    };

    /// <summary>Aggregate the values a run's calls reported.</summary>
    public static BowireResponseMetricStats From(string name, string expression, IEnumerable<double> values, int missing, string? missingReason)
    {
        ArgumentNullException.ThrowIfNull(values);
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0)
        {
            return new BowireResponseMetricStats { Name = name, Expression = expression, Missing = missing, MissingReason = missingReason };
        }
        return new BowireResponseMetricStats
        {
            Name = name,
            Expression = expression,
            Count = sorted.Length,
            Missing = missing,
            MissingReason = missingReason,
            Sum = sorted.Sum(),
            Avg = sorted.Average(),
            Min = sorted[0],
            Max = sorted[^1],
            P50 = Rank(sorted, 50),
            P90 = Rank(sorted, 90),
            P95 = Rank(sorted, 95),
            P99 = Rank(sorted, 99),
        };
    }

    // Nearest rank, the same arithmetic as the latency percentiles.
    private static double Rank(double[] sorted, int percentile)
    {
        var rank = (int)Math.Ceiling(percentile / 100.0 * sorted.Length);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
    }

    /// <summary>A value for display: up to six significant decimals, invariant.</summary>
    public static string Format(double value) =>
        double.IsNaN(value) ? "-" : value.ToString("0.######", CultureInfo.InvariantCulture);
}
