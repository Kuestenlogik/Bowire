// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kuestenlogik.Bowire.Benchmarking;

/// <summary>
/// Renders a run as k6-summary JSON (#234 shape, #360 thresholds).
/// <para>
/// The metric block mirrors what the workbench rail already exports
/// (<c>http_req_duration</c> / <c>http_reqs</c> / <c>iterations</c> /
/// <c>iteration_duration</c> / <c>http_req_failed</c> / <c>checks</c>), so a
/// dashboard that ingests a run exported from the UI ingests one written by
/// <c>bowire bench run</c> without a second code path.
/// </para>
/// <para>
/// Thresholds ride along the way k6 itself reports them: keyed by their
/// source text inside the metric they constrain, each with an <c>ok</c>
/// flag. That is what makes "downstream tooling agrees" true rather than
/// aspirational — a CI dashboard reading k6 summaries finds Bowire's
/// budgets exactly where it looks for k6's.
/// </para>
/// </summary>
public static class BowireK6Summary
{
    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };

    /// <summary>#620 — the k6 metric name time to first chunk is written under.</summary>
    public const string FirstChunkMetric = "bowire_time_to_first_chunk";

    /// <summary>
    /// Build the summary document for <paramref name="stats"/>, annotating
    /// each metric with any threshold that constrains it.
    /// </summary>
    public static JsonObject Build(BowireBenchmarkStats stats, IReadOnlyList<BowireThresholdResult>? thresholds = null)
        => Build(stats, thresholds, priceProfile: null);

    /// <summary>
    /// #621 — as <see cref="Build(BowireBenchmarkStats, IReadOnlyList{BowireThresholdResult}?)"/>,
    /// with each declared response metric as a trend of its own
    /// (<c>bowire_metric_&lt;name&gt;</c>, its <c>sum</c> and <c>missing</c> beside the
    /// percentiles) and the rates its cost figures were computed with under
    /// <c>bowire.priceProfile</c>.
    /// </summary>
    public static JsonObject Build(BowireBenchmarkStats stats, IReadOnlyList<BowireThresholdResult>? thresholds, BowirePriceProfile? priceProfile)
    {
        ArgumentNullException.ThrowIfNull(stats);

        var total = stats.Count + stats.Errors;
        var rate = stats.Throughput;

        var duration = Trend(stats);
        var iterationDuration = Trend(stats);

        var httpReqs = new JsonObject
        {
            ["type"] = "counter",
            ["contains"] = "default",
            ["values"] = new JsonObject { ["count"] = total, ["rate"] = rate },
        };

        var iterations = new JsonObject
        {
            ["type"] = "counter",
            ["contains"] = "default",
            ["values"] = new JsonObject { ["count"] = total, ["rate"] = rate },
        };

        // k6's http_req_failed counts failures as 'passes' of the failure
        // rate — the rail's export already follows that inversion, so the
        // CLI keeps it rather than quietly disagreeing.
        var httpReqFailed = new JsonObject
        {
            ["type"] = "rate",
            ["contains"] = "default",
            ["values"] = new JsonObject
            {
                ["rate"] = stats.ErrorRate,
                ["passes"] = stats.Errors,
                ["fails"] = stats.Count,
            },
        };

        var checks = new JsonObject
        {
            ["type"] = "rate",
            ["contains"] = "default",
            ["values"] = new JsonObject
            {
                ["rate"] = total > 0 ? (double)stats.Count / total : 0,
                ["passes"] = stats.Count,
                ["fails"] = stats.Errors,
            },
        };

        var metrics = new JsonObject
        {
            ["http_req_duration"] = duration,
            ["http_reqs"] = httpReqs,
            ["iterations"] = iterations,
            ["iteration_duration"] = iterationDuration,
            ["http_req_failed"] = httpReqFailed,
            ["checks"] = checks,
        };

        // #620 — a streamed run's time to first chunk as a trend of its
        // own; a run that did not stream has none rather than zeros.
        if (stats.FirstChunk is { } firstChunk) metrics[FirstChunkMetric] = Trend(firstChunk);

        foreach (var declared in stats.ResponseMetrics.Values) metrics[ResponseMetricName(declared.Name)] = Trend(declared);

        AttachThresholds(metrics, thresholds);

        var document = new JsonObject { ["metrics"] = metrics };
        var bowire = new JsonObject();
        if (priceProfile is not null)
        {
            var rates = new JsonObject();
            foreach (var (rateName, value) in priceProfile.Rates) rates[rateName] = value;
            bowire["priceProfile"] = new JsonObject
            {
                ["name"] = priceProfile.Name,
                ["source"] = priceProfile.Source,
                ["resolvedAt"] = priceProfile.ResolvedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["rates"] = rates,
            };
        }
        // #623 — the run's shape, which k6's summary has no place for.
        if (stats.Timeline is { Buckets.Count: > 0 } timeline) bowire["timeline"] = Timeline(timeline);
        if (bowire.Count > 0) document["bowire"] = bowire;
        return document;
    }

    /// <summary>
    /// #622 — several targets of one run in one summary. Each target's metrics
    /// are k6 submetrics tagged with it (<c>http_req_duration{target:gpt-4o}</c>,
    /// the way k6 writes a tagged threshold's submetric), with its thresholds
    /// attached there; each target's price profile sits under
    /// <c>bowire.targets.&lt;name&gt;.priceProfile</c>.
    /// </summary>
    public static JsonObject BuildTargets(IReadOnlyList<BowireK6Target> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var metrics = new JsonObject();
        var perTarget = new JsonObject();
        foreach (var target in targets)
        {
            var single = Build(target.Stats, target.Thresholds, target.PriceProfile);
            foreach (var (name, metric) in ((JsonObject)single["metrics"]!).ToList())
            {
                metrics[$"{name}{{target:{target.Name}}}"] = metric?.DeepClone();
            }
            var entry = new JsonObject();
            if (single["bowire"]?["priceProfile"] is { } profile) entry["priceProfile"] = profile.DeepClone();
            if (single["bowire"]?["timeline"] is { } timeline) entry["timeline"] = timeline.DeepClone();
            entry["ok"] = target.Thresholds?.All(t => t.Ok) ?? true;
            perTarget[target.Name] = entry;
        }
        return new JsonObject { ["metrics"] = metrics, ["bowire"] = new JsonObject { ["targets"] = perTarget } };
    }

    /// <summary>#622 — serialise <see cref="BuildTargets"/>'s document.</summary>
    public static string RenderTargets(IReadOnlyList<BowireK6Target> targets)
        => BuildTargets(targets).ToJsonString(WriteOpts);

    private static JsonObject Timeline(BowireBenchmarkTimeline timeline)
    {
        static JsonNode? Num(double v) => double.IsNaN(v) ? null : JsonValue.Create(Math.Round(v, 3));
        var buckets = new JsonArray();
        foreach (var b in timeline.Buckets)
        {
            buckets.Add(new JsonObject
            {
                ["start"] = Math.Round(b.StartMs, 3),
                ["end"] = Math.Round(b.EndMs, 3),
                ["calls"] = b.Calls,
                ["errors"] = b.Errors,
                ["errorRate"] = Num(b.ErrorRate),
                ["p50"] = Num(b.P50),
                ["p95"] = Num(b.P95),
            });
        }
        return new JsonObject { ["bucketMs"] = Math.Round(timeline.BucketMs, 3), ["buckets"] = buckets };
    }

    /// <summary>
    /// #624 — a connection hold in k6-summary shape. Lifetimes are a trend
    /// in seconds (<c>bowire_connection_lifetime</c>), gaps and first chunks
    /// trends in milliseconds, survival a rate, reconnects / dropped / quiet
    /// counters; each threshold sits on the metric it reads. Every
    /// connection, with how it ended, is listed under <c>bowire.connections</c>.
    /// </summary>
    public static JsonObject BuildHold(BowireHoldStats stats, IReadOnlyList<BowireThresholdResult>? thresholds = null)
    {
        ArgumentNullException.ThrowIfNull(stats);
        static JsonObject Counter(int count) => new()
        {
            ["type"] = "counter",
            ["contains"] = "default",
            ["values"] = new JsonObject { ["count"] = count },
        };
        var survived = (int)Math.Round(stats.Survival * stats.Slots);
        var metrics = new JsonObject
        {
            ["bowire_connection_lifetime"] = Trend(BowireBenchmarkStats.From(stats.Connections.Select(c => c.LifetimeMs / 1000), 0, 0)),
            ["bowire_connection_gap"] = Trend(stats.Gaps),
            [FirstChunkMetric] = Trend(stats.FirstChunk),
            ["bowire_connection_survival"] = new JsonObject
            {
                ["type"] = "rate",
                ["contains"] = "default",
                ["values"] = new JsonObject { ["rate"] = stats.Survival, ["passes"] = survived, ["fails"] = stats.Slots - survived },
            },
            ["bowire_connection_reconnects"] = Counter(stats.Reconnects),
            ["bowire_connection_dropped"] = Counter(stats.Dropped),
            ["bowire_connection_quiet"] = Counter(stats.Quiet),
        };
        ((JsonObject)metrics["bowire_connection_lifetime"]!)["contains"] = "default";

        foreach (var result in thresholds ?? [])
        {
            var name = result.Threshold.Metric switch
            {
                BowireBenchmarkMetric.Survival => "bowire_connection_survival",
                BowireBenchmarkMetric.LifetimeMin or BowireBenchmarkMetric.LifetimeP50 or BowireBenchmarkMetric.LifetimeP95 => "bowire_connection_lifetime",
                BowireBenchmarkMetric.GapP50 or BowireBenchmarkMetric.GapP95 or BowireBenchmarkMetric.GapMax => "bowire_connection_gap",
                BowireBenchmarkMetric.Reconnects => "bowire_connection_reconnects",
                BowireBenchmarkMetric.Dropped => "bowire_connection_dropped",
                BowireBenchmarkMetric.Quiet => "bowire_connection_quiet",
                _ => FirstChunkMetric,
            };
            var metric = (JsonObject)metrics[name]!;
            if (metric["thresholds"] is not JsonObject bucket)
            {
                bucket = [];
                metric["thresholds"] = bucket;
            }
            bucket[result.Threshold.ToString()] = new JsonObject { ["ok"] = result.Ok };
        }

        var connections = new JsonArray();
        foreach (var c in stats.Connections)
        {
            connections.Add(new JsonObject
            {
                ["slot"] = c.Slot,
                ["attempt"] = c.Attempt,
                ["openedAtMs"] = Math.Round(c.OpenedAtMs, 3),
                ["lifetimeMs"] = Math.Round(c.LifetimeMs, 3),
                ["firstChunkMs"] = c.FirstChunkMs is { } first ? Math.Round(first, 3) : null,
                ["chunks"] = c.Chunks,
                ["gapP95Ms"] = c.GapsMs.Count > 0 ? Math.Round(BowireBenchmarkStats.PercentileOfSorted([.. c.GapsMs.Order()], 95), 3) : null,
                ["gapMaxMs"] = c.GapsMs.Count > 0 ? Math.Round(c.GapsMs.Max(), 3) : null,
                ["end"] = EndName(c.End),
                ["error"] = c.Error,
                ["silentForMs"] = Math.Round(c.SilentForMs, 3),
                ["quiet"] = c.Quiet,
            });
        }
        return new JsonObject
        {
            ["metrics"] = metrics,
            ["bowire"] = new JsonObject
            {
                ["hold"] = new JsonObject
                {
                    ["connections"] = stats.Slots,
                    ["upAtEnd"] = stats.UpAtEnd,
                },
                ["connections"] = connections,
            },
        };
    }

    /// <summary>#624 — serialise <see cref="BuildHold"/>'s document.</summary>
    public static string RenderHold(BowireHoldStats stats, IReadOnlyList<BowireThresholdResult>? thresholds = null)
        => BuildHold(stats, thresholds).ToJsonString(WriteOpts);

    /// <summary>#624 — how a connection ended, as the reports write it: <c>closed-by-us</c>, <c>closed-by-peer</c>, <c>error</c>, <c>timeout</c>.</summary>
    public static string EndName(BowireConnectionEnd end) => end switch
    {
        BowireConnectionEnd.ClosedByUs => "closed-by-us",
        BowireConnectionEnd.ClosedByPeer => "closed-by-peer",
        BowireConnectionEnd.Error => "error",
        BowireConnectionEnd.Timeout => "timeout",
        _ => end.ToString(),
    };

    /// <summary>#621 — the k6 metric a declared response metric is written under.</summary>
    public static string ResponseMetricName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return "bowire_metric_" + name.Replace('-', '_');
    }

    /// <summary>#621 — serialise the document with response metrics and the price profile.</summary>
    public static string Render(BowireBenchmarkStats stats, IReadOnlyList<BowireThresholdResult>? thresholds, BowirePriceProfile? priceProfile)
        => Build(stats, thresholds, priceProfile).ToJsonString(WriteOpts);

    private static JsonObject Trend(BowireResponseMetricStats stats) => new()
    {
        ["type"] = "trend",
        ["contains"] = "default",
        ["values"] = new JsonObject
        {
            ["avg"] = Finite(stats.Avg),
            ["min"] = Finite(stats.Min),
            ["max"] = Finite(stats.Max),
            ["med"] = Finite(stats.P50),
            ["p(90)"] = Finite(stats.P90),
            ["p(95)"] = Finite(stats.P95),
            ["p(99)"] = Finite(stats.P99),
            ["sum"] = stats.Sum,
            ["count"] = stats.Count,
            ["missing"] = stats.Missing,
        },
    };

    // A metric no call reported has no mean: null, not a NaN JSON cannot hold.
    private static JsonValue? Finite(double value) => double.IsNaN(value) ? null : JsonValue.Create(value);

    /// <summary>Serialise <see cref="Build(BowireBenchmarkStats, IReadOnlyList{BowireThresholdResult}?)"/>'s document.</summary>
    public static string Render(BowireBenchmarkStats stats, IReadOnlyList<BowireThresholdResult>? thresholds = null)
        => Build(stats, thresholds).ToJsonString(WriteOpts);

    private static JsonObject Trend(BowireBenchmarkStats stats) => new()
    {
        ["type"] = "trend",
        ["contains"] = "time",
        ["values"] = new JsonObject
        {
            ["avg"] = stats.Avg,
            ["min"] = stats.Min,
            ["max"] = stats.Max,
            ["med"] = stats.P50,
            ["p(90)"] = stats.P90,
            ["p(95)"] = stats.P95,
            ["p(99)"] = stats.P99,
            ["count"] = stats.Count,
        },
    };

    /// <summary>
    /// Hang each threshold off the k6 metric it constrains. Latency and
    /// error-rate budgets belong to the metrics k6 names for them;
    /// throughput has no dedicated k6 metric, so it rides on
    /// <c>http_reqs</c>, whose <c>rate</c> value is that number.
    /// </summary>
    private static void AttachThresholds(JsonObject metrics, IReadOnlyList<BowireThresholdResult>? thresholds)
    {
        if (thresholds is null || thresholds.Count == 0) return;

        foreach (var result in thresholds)
        {
            var metricName = result.Threshold.ResponseMetric is { } declared ? ResponseMetricName(declared) : result.Threshold.Metric switch
            {
                BowireBenchmarkMetric.ErrorRate => "http_req_failed",
                BowireBenchmarkMetric.Throughput => "http_reqs",
                var m when BowireBenchmarkThreshold.IsFirstChunk(m) => FirstChunkMetric,
                _ => "http_req_duration",
            };
            if (metrics[metricName] is not JsonObject metric) continue;

            if (metric["thresholds"] is not JsonObject bucket)
            {
                bucket = [];
                metric["thresholds"] = bucket;
            }
            bucket[result.Threshold.ToString()] = new JsonObject { ["ok"] = result.Ok };
        }
    }
}

/// <summary>#622 — one target of a multi-target run, for <see cref="BowireK6Summary.BuildTargets"/>.</summary>
/// <param name="Name">The target's name.</param>
/// <param name="Stats">Its statistics.</param>
/// <param name="Thresholds">Its thresholds' results.</param>
/// <param name="PriceProfile">The rates its cost figures used, if any.</param>
public sealed record BowireK6Target(string Name, BowireBenchmarkStats Stats, IReadOnlyList<BowireThresholdResult>? Thresholds, BowirePriceProfile? PriceProfile);
