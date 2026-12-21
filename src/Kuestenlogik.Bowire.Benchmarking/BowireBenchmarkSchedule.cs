// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Serialization;
using Cronos;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.Benchmarking;

/// <summary>
/// A benchmark that fires on a cron schedule (#232).
/// <para>
/// The schedule carries the whole request rather than pointing at a
/// workbench envelope on purpose: envelopes live in the browser's
/// localStorage, and a hosted service running in the server process cannot
/// read those. Persisting what to call — and how hard — next to the cron
/// expression is what lets a schedule survive a restart and run with no
/// operator present, which is the point of the ticket.
/// </para>
/// </summary>
public sealed class BowireBenchmarkSchedule
{
    /// <summary>Stable id — the file name in the store and the CLI / API handle.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>Human-readable name for the workbench list.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>Standard 5-field cron expression (minute hour day month day-of-week).</summary>
    [JsonPropertyName("cron")]
    public string Cron { get; set; } = "";

    /// <summary>
    /// IANA timezone id the cron expression is interpreted in (e.g.
    /// <c>Europe/Berlin</c>). Empty means UTC — never the host's local zone,
    /// which would make the same schedule fire at different wall-clock times
    /// on a developer laptop and a CI runner.
    /// </summary>
    [JsonPropertyName("timezone")]
    public string Timezone { get; set; } = "";

    /// <summary>Whether the schedule fires. A paused schedule is kept, not deleted.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>Target server URL.</summary>
    [JsonPropertyName("serverUrl")]
    public string ServerUrl { get; set; } = "";

    /// <summary>Protocol plugin id (rest, grpc, …).</summary>
    [JsonPropertyName("protocol")]
    public string Protocol { get; set; } = "";

    /// <summary>Service to call.</summary>
    [JsonPropertyName("service")]
    public string Service { get; set; } = "";

    /// <summary>Method to call.</summary>
    [JsonPropertyName("method")]
    public string Method { get; set; } = "";

    /// <summary>Request body, if the method takes one.</summary>
    [JsonPropertyName("body")]
    public string? Body { get; set; }

    /// <summary>Calls per run.</summary>
    [JsonPropertyName("iterations")]
    public int Iterations { get; set; } = 50;

    /// <summary>Calls in flight at once.</summary>
    [JsonPropertyName("concurrency")]
    public int Concurrency { get; set; } = 1;

    /// <summary>Calls made and discarded before measuring.</summary>
    [JsonPropertyName("warmup")]
    public int Warmup { get; set; }

    /// <summary>Threshold specs (<c>p95 &lt; 200</c>) evaluated after each run.</summary>
    [JsonPropertyName("thresholds")]
    public List<string> Thresholds { get; init; } = [];

    /// <summary>
    /// #1123 — declared response metrics (<c>name=expression</c>), as
    /// <c>bowire bench run --metric</c> takes them. Each run aggregates them and
    /// a threshold may name them (<c>cost-sum &lt; 0.50</c>).
    /// </summary>
    [JsonPropertyName("metrics")]
    public List<string> Metrics { get; init; } = [];

    /// <summary>
    /// #1123 — the price profile (under <see cref="BowirePriceProfiles.Section"/>)
    /// whose rates <c>rate.name</c> in a metric reads. Resolved at each run;
    /// the rates the run used are recorded with it.
    /// </summary>
    [JsonPropertyName("priceProfile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PriceProfile { get; set; }

    /// <summary>
    /// #1123 — check the schedule's thresholds, metrics and price profile the
    /// way <c>bowire bench run</c> checks its flags before the load starts (the
    /// messages name the flags of <c>bowire bench schedule add</c>, which authors schedules):
    /// every spec parses, no metric is declared twice, a threshold names only
    /// declared metrics, and every <c>rate.name</c> is a rate of the price
    /// profile as <paramref name="configuration"/> has it. False with a
    /// readable <paramref name="error"/>; the parsed metrics otherwise.
    /// </summary>
    public bool TryPrepare(IConfiguration? configuration, out IReadOnlyList<BowireResponseMetric> metrics, out string? error)
    {
        metrics = [];
        var thresholds = new List<BowireBenchmarkThreshold>();
        foreach (var spec in Thresholds)
        {
            if (!BowireBenchmarkThreshold.TryParse(spec, out var threshold, out var thresholdError))
            {
                error = $"bad --threshold {thresholdError}";
                return false;
            }
            if (BowireBenchmarkThreshold.IsHold(threshold!.Metric))
            {
                error = $"--threshold {spec} measures held connections, which a scheduled run does not hold";
                return false;
            }
            thresholds.Add(threshold);
        }

        if (!TryPrepareMetrics(configuration, out var declared, out error)) return false;

        var undeclared = thresholds.FirstOrDefault(t => t.ResponseMetric is { } name && declared.All(d => d.Name != name));
        if (undeclared is not null)
        {
            error = $"--threshold {undeclared.Source} names the metric '{undeclared.ResponseMetric}', which no --metric declares";
            return false;
        }

        metrics = declared;
        return true;
    }

    /// <summary>
    /// #1123 — the metric half of <see cref="TryPrepare"/>, which a run checks
    /// against the configuration as it is then: every metric parses, none is
    /// declared twice, and the price profile has every rate they read. A bad
    /// threshold in a stored file does not stop a run (it is skipped and
    /// logged); a metric the run cannot evaluate does.
    /// </summary>
    public bool TryPrepareMetrics(IConfiguration? configuration, out IReadOnlyList<BowireResponseMetric> metrics, out string? error)
    {
        metrics = [];
        var declared = new List<BowireResponseMetric>();
        foreach (var spec in Metrics)
        {
            if (!BowireResponseMetric.TryParse(spec, out var metric, out var metricError))
            {
                error = $"bad --metric {metricError}";
                return false;
            }
            if (declared.Any(d => d.Name == metric!.Name))
            {
                error = $"--metric {metric!.Name} is declared twice";
                return false;
            }
            declared.Add(metric!);
        }

        var rateNames = declared.SelectMany(d => d.Expression.Rates).Distinct(StringComparer.Ordinal).ToList();
        IReadOnlyList<string>? priced = null;
        if (!string.IsNullOrWhiteSpace(PriceProfile))
        {
            priced = BowirePriceProfiles.RateNames(configuration, PriceProfile);
            if (priced is null)
            {
                var known = BowirePriceProfiles.Names(configuration);
                error = $"no price profile '{PriceProfile}' in {BowirePriceProfiles.Section}"
                    + (known.Count > 0 ? $" (configured: {string.Join(", ", known)})" : " (none is configured)");
                return false;
            }
        }
        var unpriced = rateNames.FirstOrDefault(r => priced is null || !priced.Contains(r, StringComparer.Ordinal));
        if (unpriced is not null)
        {
            error = priced is null
                ? $"rate.{unpriced} needs a --price-profile that has it (profiles live under {BowirePriceProfiles.Section})"
                : $"the price profile '{PriceProfile}' has no rate '{unpriced}' (it has {string.Join(", ", priced)})";
            return false;
        }

        metrics = declared;
        error = null;
        return true;
    }

    /// <summary>
    /// Parse <see cref="Cron"/>, returning false with a message rather than
    /// throwing — a bad expression in a stored file must not take down the
    /// hosted service on boot.
    /// </summary>
    public bool TryGetCronExpression(out CronExpression? expression, out string? error)
    {
        expression = null;
        error = null;
        if (string.IsNullOrWhiteSpace(Cron))
        {
            error = "empty cron expression";
            return false;
        }
        try
        {
            expression = CronExpression.Parse(Cron.Trim());
            return true;
        }
        catch (CronFormatException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Resolve <see cref="Timezone"/>, falling back to UTC when it is empty
    /// or the host doesn't know the id — an unknown zone should shift the
    /// firing time, not stop the schedule.
    /// </summary>
    public TimeZoneInfo ResolveTimeZone()
    {
        if (string.IsNullOrWhiteSpace(Timezone)) return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(Timezone); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    /// <summary>
    /// Next firing time after <paramref name="afterUtc"/>, or null when the
    /// schedule is disabled or its expression doesn't parse. Cronos handles
    /// the DST cases — a 02:30 daily schedule has no occurrence on a
    /// spring-forward night and two on the way back.
    /// </summary>
    public DateTime? NextOccurrenceUtc(DateTime afterUtc)
    {
        if (!Enabled) return null;
        if (!TryGetCronExpression(out var expression, out _)) return null;
        return expression!.GetNextOccurrence(
            new DateTimeOffset(DateTime.SpecifyKind(afterUtc, DateTimeKind.Utc)),
            ResolveTimeZone())?.UtcDateTime;
    }

    /// <summary>Project the schedule onto a runner request.</summary>
    public BowireBenchmarkRequest ToRequest() => ToRequest(null, null);

    /// <summary>
    /// #1123 — project the schedule onto a runner request that evaluates
    /// <paramref name="metrics"/> (from <see cref="TryPrepare"/>) at
    /// <paramref name="rates"/> (the resolved price profile's).
    /// </summary>
    public BowireBenchmarkRequest ToRequest(IReadOnlyList<BowireResponseMetric>? metrics, IReadOnlyDictionary<string, double>? rates) => new()
    {
        ServerUrl = ServerUrl,
        Service = Service,
        Method = Method,
        Body = Body,
        Iterations = Iterations,
        Concurrency = Concurrency,
        Warmup = Warmup,
        ResponseMetrics = metrics is { Count: > 0 } ? metrics : null,
        Rates = rates,
    };
}

/// <summary>One recorded execution of a scheduled benchmark (#232).</summary>
public sealed class BowireBenchmarkScheduleRun
{
    /// <summary>Schedule this run belongs to.</summary>
    [JsonPropertyName("scheduleId")]
    public string ScheduleId { get; set; } = "";

    /// <summary>When the run started (UTC).</summary>
    [JsonPropertyName("startedAt")]
    public DateTime StartedAt { get; set; }

    /// <summary>
    /// What caused the run — <c>schedule</c> for a cron firing, <c>manual</c>
    /// for an operator pressing Run. Kept so a history entry that looks
    /// surprising can be traced to its trigger.
    /// </summary>
    [JsonPropertyName("triggeredBy")]
    public string TriggeredBy { get; set; } = "schedule";

    /// <summary>Wall-clock duration of the run.</summary>
    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }

    /// <summary>Completed calls.</summary>
    [JsonPropertyName("count")]
    public int Count { get; set; }

    /// <summary>Failed calls.</summary>
    [JsonPropertyName("errors")]
    public int Errors { get; set; }

    /// <summary>Median latency, milliseconds.</summary>
    [JsonPropertyName("p50")]
    public double P50 { get; set; }

    /// <summary>95th-percentile latency, milliseconds.</summary>
    [JsonPropertyName("p95")]
    public double P95 { get; set; }

    /// <summary>99th-percentile latency, milliseconds.</summary>
    [JsonPropertyName("p99")]
    public double P99 { get; set; }

    /// <summary>Completed calls per second.</summary>
    [JsonPropertyName("throughput")]
    public double Throughput { get; set; }

    /// <summary>#620 — 95th-percentile time to first chunk, milliseconds; null when the method did not stream.</summary>
    [JsonPropertyName("ttfcP95")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TtfcP95 { get; set; }

    /// <summary>Threshold verdicts, newest run's own budgets.</summary>
    [JsonPropertyName("thresholds")]
    public List<BowireBenchmarkScheduleThreshold> Thresholds { get; init; } = [];

    /// <summary>#1123 — the aggregates of each declared metric, by name; null when the schedule declares none.</summary>
    [JsonPropertyName("metrics")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, BowireBenchmarkScheduleMetric>? Metrics { get; init; }

    /// <summary>#1123 — the price profile's rates this run used, so a cost is only compared with one made at known rates.</summary>
    [JsonPropertyName("priceProfile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BowireBenchmarkSchedulePrice? PriceProfile { get; set; }

    /// <summary>True when every threshold held.</summary>
    [JsonPropertyName("passed")]
    public bool Passed { get; set; } = true;

    /// <summary>First error observed, if any.</summary>
    [JsonPropertyName("firstError")]
    public string? FirstError { get; set; }
}

/// <summary>A threshold verdict recorded with a scheduled run.</summary>
public sealed class BowireBenchmarkScheduleThreshold
{
    /// <summary>The budget as written.</summary>
    [JsonPropertyName("spec")]
    public string Spec { get; set; } = "";

    /// <summary>What the run measured.</summary>
    [JsonPropertyName("actual")]
    public double Actual { get; set; }

    /// <summary>Whether the run stayed within budget.</summary>
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }
}

/// <summary>#1123 — a declared metric's aggregates in a scheduled run; a value is null where no call reported one.</summary>
public sealed class BowireBenchmarkScheduleMetric
{
    /// <summary>The expression as written.</summary>
    [JsonPropertyName("expression")]
    public string Expression { get; set; } = "";

    /// <summary>Calls that reported a value.</summary>
    [JsonPropertyName("count")]
    public int Count { get; set; }

    /// <summary>Completed calls whose response did not yield one.</summary>
    [JsonPropertyName("missing")]
    public int Missing { get; set; }

    /// <summary>Why the first of them did not.</summary>
    [JsonPropertyName("missingReason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MissingReason { get; set; }

    /// <summary>The total.</summary>
    [JsonPropertyName("sum")]
    public double Sum { get; set; }

    /// <summary>The mean.</summary>
    [JsonPropertyName("avg")]
    public double? Avg { get; set; }

    /// <summary>The smallest.</summary>
    [JsonPropertyName("min")]
    public double? Min { get; set; }

    /// <summary>The largest.</summary>
    [JsonPropertyName("max")]
    public double? Max { get; set; }

    /// <summary>The median.</summary>
    [JsonPropertyName("p50")]
    public double? P50 { get; set; }

    /// <summary>The 95th percentile.</summary>
    [JsonPropertyName("p95")]
    public double? P95 { get; set; }

    /// <summary>The 99th percentile.</summary>
    [JsonPropertyName("p99")]
    public double? P99 { get; set; }

    /// <summary>The record of <paramref name="stats"/>.</summary>
    public static BowireBenchmarkScheduleMetric From(BowireResponseMetricStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        return new()
        {
            Expression = stats.Expression,
            Count = stats.Count,
            Missing = stats.Missing,
            MissingReason = stats.MissingReason,
            Sum = stats.Sum,
            Avg = Value(stats.Avg),
            Min = Value(stats.Min),
            Max = Value(stats.Max),
            P50 = Value(stats.P50),
            P95 = Value(stats.P95),
            P99 = Value(stats.P99),
        };
    }

    private static double? Value(double value) => double.IsNaN(value) ? null : value;
}

/// <summary>#1123 — the rates a scheduled run used, and where they came from.</summary>
public sealed class BowireBenchmarkSchedulePrice
{
    /// <summary>The profile's name.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary><c>configuration</c>, or the URL the rates were read from.</summary>
    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    /// <summary>When the rates were resolved.</summary>
    [JsonPropertyName("resolvedAt")]
    public DateTimeOffset ResolvedAt { get; set; }

    /// <summary>The rates, by name.</summary>
    [JsonPropertyName("rates")]
    public Dictionary<string, double> Rates { get; init; } = new(StringComparer.Ordinal);

    /// <summary>The record of <paramref name="profile"/>.</summary>
    public static BowireBenchmarkSchedulePrice From(BowirePriceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var price = new BowireBenchmarkSchedulePrice { Name = profile.Name, Source = profile.Source, ResolvedAt = profile.ResolvedAt };
        foreach (var (name, rate) in profile.Rates) price.Rates[name] = rate;
        return price;
    }
}
