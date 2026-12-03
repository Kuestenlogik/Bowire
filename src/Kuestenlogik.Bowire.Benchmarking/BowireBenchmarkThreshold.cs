// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;

namespace Kuestenlogik.Bowire.Benchmarking;

/// <summary>A metric a threshold can be set on (#360).</summary>
public enum BowireBenchmarkMetric
{
    /// <summary>Median latency, milliseconds.</summary>
    P50,

    /// <summary>90th-percentile latency, milliseconds.</summary>
    P90,

    /// <summary>95th-percentile latency, milliseconds.</summary>
    P95,

    /// <summary>99th-percentile latency, milliseconds.</summary>
    P99,

    /// <summary>Mean latency, milliseconds.</summary>
    Avg,

    /// <summary>Fastest call, milliseconds.</summary>
    Min,

    /// <summary>Slowest call, milliseconds.</summary>
    Max,

    /// <summary>Failed calls as a fraction of all calls (0..1).</summary>
    ErrorRate,

    /// <summary>Completed calls per second.</summary>
    Throughput,

    /// <summary>#620 — median time to first chunk of a streamed call, milliseconds.</summary>
    TtfcP50,

    /// <summary>#620 — 90th-percentile time to first chunk, milliseconds.</summary>
    TtfcP90,

    /// <summary>#620 — 95th-percentile time to first chunk, milliseconds.</summary>
    TtfcP95,

    /// <summary>#620 — 99th-percentile time to first chunk, milliseconds.</summary>
    TtfcP99,

    /// <summary>#620 — mean time to first chunk, milliseconds.</summary>
    TtfcAvg,

    /// <summary>#620 — fastest first chunk, milliseconds.</summary>
    TtfcMin,

    /// <summary>#620 — slowest first chunk, milliseconds.</summary>
    TtfcMax,

    /// <summary>#624 — a hold's first connections that lasted to the end, as a fraction (0..1).</summary>
    Survival,

    /// <summary>#624 — shortest connection lifetime of a hold, seconds.</summary>
    LifetimeMin,

    /// <summary>#624 — median connection lifetime of a hold, seconds.</summary>
    LifetimeP50,

    /// <summary>#624 — 95th-percentile connection lifetime of a hold, seconds.</summary>
    LifetimeP95,

    /// <summary>#624 — replacements a hold opened to keep its connections up.</summary>
    Reconnects,

    /// <summary>#624 — connections of a hold that ended before it did.</summary>
    Dropped,

    /// <summary>#624 — connections of a hold that stayed open but went silent.</summary>
    Quiet,

    /// <summary>#624 — median gap between chunks on a held connection, milliseconds.</summary>
    GapP50,

    /// <summary>#624 — 95th-percentile gap between chunks, milliseconds.</summary>
    GapP95,

    /// <summary>#624 — longest gap between chunks, milliseconds.</summary>
    GapMax,
}

/// <summary>Comparison a threshold applies between the measured value and the budget.</summary>
public enum BowireThresholdOperator
{
    /// <summary>Measured value must be below the budget.</summary>
    LessThan,

    /// <summary>Measured value must be at most the budget.</summary>
    LessThanOrEqual,

    /// <summary>Measured value must exceed the budget.</summary>
    GreaterThan,

    /// <summary>Measured value must be at least the budget.</summary>
    GreaterThanOrEqual,
}

/// <summary>
/// A latency / error / throughput budget a benchmark run must satisfy
/// (#360) — k6's threshold concept, expressed the same way flow
/// expectations are, so an operator learns one grammar.
/// <para>
/// Written as <c>metric operator budget</c>: <c>p95 &lt; 200</c>,
/// <c>error-rate &lt; 0.01</c>, <c>throughput &gt;= 50</c>. Whitespace is
/// optional and k6's own <c>p(95)</c> spelling parses too, so a budget
/// copied out of a k6 script keeps working.
/// </para>
/// </summary>
public sealed class BowireBenchmarkThreshold
{
    private BowireBenchmarkThreshold() { }

    /// <summary>The metric under budget.</summary>
    public BowireBenchmarkMetric Metric { get; private init; }

    /// <summary>How the measured value is compared to the budget.</summary>
    public BowireThresholdOperator Operator { get; private init; }

    /// <summary>The budget itself — milliseconds, a 0..1 rate, or calls/second.</summary>
    public double Budget { get; private init; }

    /// <summary>The spec as the operator wrote it, for messages and the k6 export.</summary>
    public string Source { get; private init; } = "";

    /// <summary>
    /// #621 — the declared response metric under budget (<c>cost</c> in
    /// <c>cost-sum &lt; 0.05</c>); null for a built-in <see cref="Metric"/>.
    /// </summary>
    public string? ResponseMetric { get; private init; }

    /// <summary>#621 — which aggregation of <see cref="ResponseMetric"/> is compared.</summary>
    public BowireMetricAggregation Aggregation { get; private init; }

    /// <summary>
    /// #623 — the part of the run the budget applies to:
    /// <c>error-rate-last-quarter &lt; 0.02</c> fails a run that ended badly
    /// even when its total passes.
    /// </summary>
    public BowireRunWindow Window { get; private init; }

    /// <summary>
    /// Parse a threshold spec. Returns false with a human-readable
    /// <paramref name="error"/> rather than throwing: these come from a
    /// command line, so a typo deserves a usage message, not a stack trace.
    /// </summary>
    public static bool TryParse(string? spec, out BowireBenchmarkThreshold? threshold, out string? error)
    {
        threshold = null;
        error = null;

        if (string.IsNullOrWhiteSpace(spec))
        {
            error = "empty threshold spec";
            return false;
        }

        var text = spec.Replace(" ", "", StringComparison.Ordinal);

        // Longest operators first: '<=' must win over '<'.
        var (op, opText) = text.Contains("<=", StringComparison.Ordinal) ? (BowireThresholdOperator.LessThanOrEqual, "<=")
            : text.Contains(">=", StringComparison.Ordinal) ? (BowireThresholdOperator.GreaterThanOrEqual, ">=")
            : text.Contains('<', StringComparison.Ordinal) ? (BowireThresholdOperator.LessThan, "<")
            : text.Contains('>', StringComparison.Ordinal) ? (BowireThresholdOperator.GreaterThan, ">")
            : (default, null);

        if (opText is null)
        {
            error = $"'{spec}' has no comparison — expected something like 'p95 < 200'";
            return false;
        }

        var parts = text.Split(opText, StringSplitOptions.None);
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            error = $"'{spec}' is not 'metric {opText} budget'";
            return false;
        }

        string? responseMetric = null;
        var aggregation = default(BowireMetricAggregation);
        // #623 — '<metric>-last-quarter' and its kin: a built-in metric over a part of the run.
        if (BowireBenchmarkTimeline.TrySplitWindow(parts[0], out var windowed, out var window)
            && TryParseMetric(windowed, out var windowMetric))
        {
            threshold = null;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var windowBudget))
            {
                error = $"'{parts[1]}' is not a number";
                return false;
            }
            threshold = new BowireBenchmarkThreshold
            {
                Metric = windowMetric,
                Operator = op,
                Budget = windowBudget,
                Source = spec.Trim(),
                Window = window,
            };
            return true;
        }
        if (!TryParseMetric(parts[0], out var metric))
        {
            // #621 — '<declared metric>-<aggregation>'; whether the metric is
            // declared is the run's to check, before the load starts.
            if (!BowireResponseMetric.TrySplitThresholdMetric(parts[0], out var name, out aggregation))
            {
                error = $"'{parts[0]}' is not a known metric — use p50 / p90 / p95 / p99 / avg / min / max / error-rate / throughput, ttfc-p50 … ttfc-max for streams, survival / lifetime-p50 / reconnects / dropped / quiet / gap-p95 … for 'bench hold', a declared --metric with -sum / -avg / -min / -max / -p50 … -p99 / -count, or a built-in metric over part of the run with -first-half / -last-half / -first-quarter / -last-quarter";
                return false;
            }
            responseMetric = name;
        }

        // Invariant culture on purpose: a threshold is machine input from a
        // CI file, so '0.01' must parse the same on a German-locale runner.
        if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var budget))
        {
            error = $"'{parts[1]}' is not a number";
            return false;
        }

        threshold = new BowireBenchmarkThreshold
        {
            Metric = metric,
            Operator = op,
            Budget = budget,
            Source = spec.Trim(),
            ResponseMetric = responseMetric,
            Aggregation = aggregation,
        };
        return true;
    }

    private static bool TryParseMetric(string text, out BowireBenchmarkMetric metric)
    {
        // k6 writes percentiles as p(95); '-' and '_' both appear in the
        // wild for error-rate. Normalise before matching so every spelling
        // an operator might reasonably type lands on the same metric.
        // Upper-cased rather than lower: casing down is lossy in some
        // cultures, which is what CA1308 guards against.
        var key = text.Replace("(", "", StringComparison.Ordinal)
                      .Replace(")", "", StringComparison.Ordinal)
                      .Replace("-", "", StringComparison.Ordinal)
                      .Replace("_", "", StringComparison.Ordinal)
                      .ToUpperInvariant();

        switch (key)
        {
            case "P50": case "MED": case "MEDIAN": metric = BowireBenchmarkMetric.P50; return true;
            case "P90": metric = BowireBenchmarkMetric.P90; return true;
            case "P95": metric = BowireBenchmarkMetric.P95; return true;
            case "P99": metric = BowireBenchmarkMetric.P99; return true;
            case "AVG": case "MEAN": metric = BowireBenchmarkMetric.Avg; return true;
            case "MIN": metric = BowireBenchmarkMetric.Min; return true;
            case "MAX": metric = BowireBenchmarkMetric.Max; return true;
            case "ERRORRATE": case "ERRORS": case "HTTPREQFAILED": metric = BowireBenchmarkMetric.ErrorRate; return true;
            case "THROUGHPUT": case "RPS": case "REQS": metric = BowireBenchmarkMetric.Throughput; return true;
            // #620 — 'ttfc' alone is the median, as 'med' is for latency.
            case "TTFC": case "TTFCP50": case "TTFCMED": case "TTFCMEDIAN": metric = BowireBenchmarkMetric.TtfcP50; return true;
            case "TTFCP90": metric = BowireBenchmarkMetric.TtfcP90; return true;
            case "TTFCP95": metric = BowireBenchmarkMetric.TtfcP95; return true;
            case "TTFCP99": metric = BowireBenchmarkMetric.TtfcP99; return true;
            case "TTFCAVG": case "TTFCMEAN": metric = BowireBenchmarkMetric.TtfcAvg; return true;
            case "TTFCMIN": metric = BowireBenchmarkMetric.TtfcMin; return true;
            case "TTFCMAX": metric = BowireBenchmarkMetric.TtfcMax; return true;
            // #624 — a connection hold's numbers.
            case "SURVIVAL": metric = BowireBenchmarkMetric.Survival; return true;
            case "LIFETIMEMIN": metric = BowireBenchmarkMetric.LifetimeMin; return true;
            case "LIFETIME": case "LIFETIMEP50": case "LIFETIMEMED": case "LIFETIMEMEDIAN": metric = BowireBenchmarkMetric.LifetimeP50; return true;
            case "LIFETIMEP95": metric = BowireBenchmarkMetric.LifetimeP95; return true;
            case "RECONNECTS": metric = BowireBenchmarkMetric.Reconnects; return true;
            case "DROPPED": metric = BowireBenchmarkMetric.Dropped; return true;
            case "QUIET": metric = BowireBenchmarkMetric.Quiet; return true;
            case "GAP": case "GAPP50": case "GAPMED": case "GAPMEDIAN": metric = BowireBenchmarkMetric.GapP50; return true;
            case "GAPP95": metric = BowireBenchmarkMetric.GapP95; return true;
            case "GAPMAX": metric = BowireBenchmarkMetric.GapMax; return true;
            default: metric = default; return false;
        }
    }

    /// <summary>Check the threshold against a run's statistics.</summary>
    public BowireThresholdResult Evaluate(BowireBenchmarkStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        var actual = ResponseMetric is not null
            ? stats.ResponseMetrics.TryGetValue(ResponseMetric, out var declared) ? declared.Value(Aggregation) : double.NaN
            : Window != BowireRunWindow.Whole
                ? stats.ForWindow(Window)?.Value(Metric) ?? double.NaN
                : stats.Value(Metric);
        // An absent metric (time to first chunk of a run that did not
        // stream) breaches its budget rather than passing it unseen.
        var ok = !double.IsNaN(actual) && Operator switch
        {
            BowireThresholdOperator.LessThan => actual < Budget,
            BowireThresholdOperator.LessThanOrEqual => actual <= Budget,
            BowireThresholdOperator.GreaterThan => actual > Budget,
            BowireThresholdOperator.GreaterThanOrEqual => actual >= Budget,
            _ => true,
        };
        return new BowireThresholdResult(this, actual, ok);
    }

    /// <summary>
    /// #624 — check the threshold against a connection hold. A metric a
    /// hold has no value for (a latency percentile, a declared response
    /// metric, a window) breaches, as an absent metric always does.
    /// </summary>
    public BowireThresholdResult Evaluate(BowireHoldStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        var actual = ResponseMetric is null && Window == BowireRunWindow.Whole ? stats.Value(Metric) : double.NaN;
        var ok = !double.IsNaN(actual) && Operator switch
        {
            BowireThresholdOperator.LessThan => actual < Budget,
            BowireThresholdOperator.LessThanOrEqual => actual <= Budget,
            BowireThresholdOperator.GreaterThan => actual > Budget,
            BowireThresholdOperator.GreaterThanOrEqual => actual >= Budget,
            _ => true,
        };
        return new BowireThresholdResult(this, actual, ok);
    }

    /// <summary>#624 — true for a metric only a connection hold measures.</summary>
    public static bool IsHold(BowireBenchmarkMetric metric) => metric
        is BowireBenchmarkMetric.Survival or BowireBenchmarkMetric.LifetimeMin or BowireBenchmarkMetric.LifetimeP50
        or BowireBenchmarkMetric.LifetimeP95 or BowireBenchmarkMetric.Reconnects or BowireBenchmarkMetric.Dropped
        or BowireBenchmarkMetric.Quiet or BowireBenchmarkMetric.GapP50 or BowireBenchmarkMetric.GapP95
        or BowireBenchmarkMetric.GapMax;

    /// <summary>#624 — whether a connection hold can evaluate this threshold: its own metrics and time to first chunk.</summary>
    public bool AppliesToHold => ResponseMetric is null && Window == BowireRunWindow.Whole && (IsHold(Metric) || IsFirstChunk(Metric));

    /// <summary>
    /// The canonical spelling, used in the TTY summary and as the key in
    /// the k6-summary export (k6 keys thresholds by their source text).
    /// </summary>
    public override string ToString()
    {
        var op = Operator switch
        {
            BowireThresholdOperator.LessThan => "<",
            BowireThresholdOperator.LessThanOrEqual => "<=",
            BowireThresholdOperator.GreaterThan => ">",
            BowireThresholdOperator.GreaterThanOrEqual => ">=",
            _ => "?",
        };
        return $"{DisplayName}{op}{Budget.ToString("G", CultureInfo.InvariantCulture)}";
    }

    /// <summary>The metric's name as a threshold writes it: <c>p95</c>, <c>ttfc-p95</c>, <c>cost-sum</c>.</summary>
    public string DisplayName => ResponseMetric is null
        ? MetricName(Metric) + BowireBenchmarkTimeline.WindowSuffix(Window)
        : ResponseMetric + "-" + BowireResponseMetric.AggregationName(Aggregation);

    /// <summary>Wire / display name of a metric.</summary>
    public static string MetricName(BowireBenchmarkMetric metric) => metric switch
    {
        BowireBenchmarkMetric.P50 => "p50",
        BowireBenchmarkMetric.P90 => "p90",
        BowireBenchmarkMetric.P95 => "p95",
        BowireBenchmarkMetric.P99 => "p99",
        BowireBenchmarkMetric.Avg => "avg",
        BowireBenchmarkMetric.Min => "min",
        BowireBenchmarkMetric.Max => "max",
        BowireBenchmarkMetric.ErrorRate => "error-rate",
        BowireBenchmarkMetric.Throughput => "throughput",
        BowireBenchmarkMetric.TtfcP50 => "ttfc-p50",
        BowireBenchmarkMetric.TtfcP90 => "ttfc-p90",
        BowireBenchmarkMetric.TtfcP95 => "ttfc-p95",
        BowireBenchmarkMetric.TtfcP99 => "ttfc-p99",
        BowireBenchmarkMetric.TtfcAvg => "ttfc-avg",
        BowireBenchmarkMetric.TtfcMin => "ttfc-min",
        BowireBenchmarkMetric.TtfcMax => "ttfc-max",
        BowireBenchmarkMetric.Survival => "survival",
        BowireBenchmarkMetric.LifetimeMin => "lifetime-min",
        BowireBenchmarkMetric.LifetimeP50 => "lifetime-p50",
        BowireBenchmarkMetric.LifetimeP95 => "lifetime-p95",
        BowireBenchmarkMetric.Reconnects => "reconnects",
        BowireBenchmarkMetric.Dropped => "dropped",
        BowireBenchmarkMetric.Quiet => "quiet",
        BowireBenchmarkMetric.GapP50 => "gap-p50",
        BowireBenchmarkMetric.GapP95 => "gap-p95",
        BowireBenchmarkMetric.GapMax => "gap-max",
        // Every member is named above; the arm exists only to satisfy the
        // compiler's exhaustiveness check for a cast-in enum value.
        _ => metric.ToString(),
    };

    /// <summary>True when the metric is a latency in milliseconds (for formatting).</summary>
    public static bool IsLatency(BowireBenchmarkMetric metric) => metric
        is BowireBenchmarkMetric.P50 or BowireBenchmarkMetric.P90 or BowireBenchmarkMetric.P95
        or BowireBenchmarkMetric.P99 or BowireBenchmarkMetric.Avg or BowireBenchmarkMetric.Min
        or BowireBenchmarkMetric.Max or BowireBenchmarkMetric.GapP50 or BowireBenchmarkMetric.GapP95
        or BowireBenchmarkMetric.GapMax
        || IsFirstChunk(metric);

    /// <summary>#620 — true when the metric is a time to first chunk, which only a streamed run has.</summary>
    public static bool IsFirstChunk(BowireBenchmarkMetric metric) => metric
        is BowireBenchmarkMetric.TtfcP50 or BowireBenchmarkMetric.TtfcP90 or BowireBenchmarkMetric.TtfcP95
        or BowireBenchmarkMetric.TtfcP99 or BowireBenchmarkMetric.TtfcAvg or BowireBenchmarkMetric.TtfcMin
        or BowireBenchmarkMetric.TtfcMax;
}

/// <summary>Outcome of checking one threshold against a run.</summary>
/// <param name="Threshold">The budget that was checked.</param>
/// <param name="Actual">The measured value.</param>
/// <param name="Ok">Whether the run stayed within budget.</param>
public sealed record BowireThresholdResult(BowireBenchmarkThreshold Threshold, double Actual, bool Ok);
