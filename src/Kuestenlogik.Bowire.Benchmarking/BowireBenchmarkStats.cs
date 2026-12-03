// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Benchmarking;

/// <summary>
/// Aggregate latency statistics over one benchmark run (#360).
/// <para>
/// Percentiles use <b>nearest-rank</b> — <c>ceil(p/100 × n) − 1</c> into the
/// sorted sample — which is the method the workbench's benchmark rail has
/// always used (<c>_percentileSorted</c> in benchmarks.js). Matching it
/// matters more than picking a "better" interpolation: an operator who sees
/// p95 = 142 ms in the rail and then gates CI on <c>p95 &lt; 150</c> must not
/// get a different number from the CLI for the same sample.
/// </para>
/// </summary>
public sealed class BowireBenchmarkStats
{
    private BowireBenchmarkStats() { }

    /// <summary>Number of completed calls the sample covers.</summary>
    public int Count { get; private init; }

    /// <summary>Calls that failed (transport error or error status).</summary>
    public int Errors { get; private init; }

    /// <summary>Failed calls as a fraction of all calls (0..1) — k6's <c>http_req_failed</c> rate.</summary>
    public double ErrorRate { get; private init; }

    /// <summary>Completed calls per second over the run's wall clock.</summary>
    public double Throughput { get; private init; }

    /// <summary>Arithmetic mean latency in milliseconds.</summary>
    public double Avg { get; private init; }

    /// <summary>Fastest observed latency in milliseconds.</summary>
    public double Min { get; private init; }

    /// <summary>Slowest observed latency in milliseconds.</summary>
    public double Max { get; private init; }

    /// <summary>Median latency in milliseconds.</summary>
    public double P50 { get; private init; }

    /// <summary>90th-percentile latency in milliseconds.</summary>
    public double P90 { get; private init; }

    /// <summary>95th-percentile latency in milliseconds.</summary>
    public double P95 { get; private init; }

    /// <summary>99th-percentile latency in milliseconds.</summary>
    public double P99 { get; private init; }

    /// <summary>The sorted latency sample the percentiles were taken from.</summary>
    public IReadOnlyList<double> SortedLatencies { get; private init; } = [];

    /// <summary>
    /// #620 — time to first chunk over the streamed calls that produced
    /// one, as statistics of its own (<see cref="Count"/> is the calls with a
    /// first chunk; its errors and throughput are zero). Null when the run
    /// did not stream: absent, not a zero that reads as a very fast server.
    /// </summary>
    public BowireBenchmarkStats? FirstChunk { get; private init; }

    /// <summary>
    /// #621 — the response metrics declared for the run, by name: what each
    /// completed call reported, aggregated. Empty when none was declared.
    /// </summary>
    public IReadOnlyDictionary<string, BowireResponseMetricStats> ResponseMetrics { get; internal set; }
        = new Dictionary<string, BowireResponseMetricStats>(StringComparer.Ordinal);

    /// <summary>
    /// #623 — every call of the run with where it fell in it, in time order.
    /// Empty when the statistics were not computed from a timed run.
    /// </summary>
    public IReadOnlyList<BowireBenchmarkSample> Samples { get; internal set; } = [];

    /// <summary>#623 — the run's wall clock in milliseconds, which <see cref="Samples"/> are placed in.</summary>
    public double ElapsedMs { get; internal set; }

    /// <summary>#623 — the run bucketed over its wall clock; null without <see cref="Samples"/>.</summary>
    public BowireBenchmarkTimeline? Timeline { get; internal set; }

    /// <summary>
    /// #623 — attach the run's <paramref name="samples"/> and wall clock, and
    /// bucket them into <see cref="Timeline"/>.
    /// </summary>
    public BowireBenchmarkStats WithSamples(IReadOnlyList<BowireBenchmarkSample> samples, double elapsedMs)
    {
        ArgumentNullException.ThrowIfNull(samples);
        Samples = [.. samples.OrderBy(s => s.OffsetMs)];
        ElapsedMs = elapsedMs;
        Timeline = BowireBenchmarkTimeline.From(Samples, elapsedMs);
        return this;
    }

    /// <summary>
    /// #623 — the statistics of one part of the run: the calls that completed
    /// in it, with throughput over its share of the wall clock. Null when the
    /// run carries no samples or none fell into the window: an empty window
    /// is no evidence that the run ended well.
    /// </summary>
    public BowireBenchmarkStats? ForWindow(BowireRunWindow window)
    {
        if (window == BowireRunWindow.Whole) return this;
        if (Samples.Count == 0) return null;
        var span = Math.Max(ElapsedMs, Samples[^1].OffsetMs);
        var (start, end) = BowireBenchmarkTimeline.Bounds(window, span);
        var inside = Samples.Where(s => s.OffsetMs >= start && (s.OffsetMs < end || (end >= span && s.OffsetMs <= end))).ToList();
        if (inside.Count == 0) return null;
        var ok = inside.Where(s => s.Ok).ToList();
        return From(ok.Select(s => s.LatencyMs), inside.Count - ok.Count, (end - start) / 1000.0,
            FirstChunk is null ? null : ok.Where(s => s.FirstChunkMs is not null).Select(s => s.FirstChunkMs!.Value));
    }

    /// <summary>
    /// Compute the statistics for a run. <paramref name="latenciesMs"/> may
    /// arrive in any order — it is sorted here, once, so every percentile
    /// reads from the same canonical array.
    /// </summary>
    /// <param name="latenciesMs">Latency of each completed call, in milliseconds.</param>
    /// <param name="errors">How many calls failed.</param>
    /// <param name="elapsedSeconds">Wall-clock duration of the run, for throughput.</param>
    public static BowireBenchmarkStats From(IEnumerable<double> latenciesMs, int errors, double elapsedSeconds)
        => From(latenciesMs, errors, elapsedSeconds, null);

    /// <summary>
    /// #620 — the statistics of a run that may have streamed:
    /// <paramref name="firstChunksMs"/> holds the time to first chunk of each
    /// completed streamed call, or is null when the run did not stream.
    /// </summary>
    public static BowireBenchmarkStats From(
        IEnumerable<double> latenciesMs, int errors, double elapsedSeconds, IEnumerable<double>? firstChunksMs)
    {
        ArgumentNullException.ThrowIfNull(latenciesMs);

        var sorted = latenciesMs.ToArray();
        Array.Sort(sorted);

        // Errors are counted separately from the latency sample: a call that
        // never completed has no latency to fold in, but it still has to
        // move the error rate. Total = completed + failed.
        var total = sorted.Length + errors;

        return new BowireBenchmarkStats
        {
            Count = sorted.Length,
            Errors = errors,
            ErrorRate = total > 0 ? (double)errors / total : 0,
            Throughput = elapsedSeconds > 0 ? total / elapsedSeconds : 0,
            Avg = sorted.Length > 0 ? sorted.Average() : 0,
            Min = sorted.Length > 0 ? sorted[0] : 0,
            Max = sorted.Length > 0 ? sorted[^1] : 0,
            P50 = PercentileOfSorted(sorted, 50),
            P90 = PercentileOfSorted(sorted, 90),
            P95 = PercentileOfSorted(sorted, 95),
            P99 = PercentileOfSorted(sorted, 99),
            SortedLatencies = sorted,
            FirstChunk = firstChunksMs is null ? null : From(firstChunksMs, 0, 0, null),
        };
    }

    /// <summary>
    /// Nearest-rank percentile over an already-sorted sample. Mirrors
    /// <c>_percentileSorted</c> in the benchmark rail's JS, including the
    /// empty-sample answer of 0 and the clamp at both ends.
    /// </summary>
    public static double PercentileOfSorted(IReadOnlyList<double> sorted, double percentile)
    {
        ArgumentNullException.ThrowIfNull(sorted);
        if (sorted.Count == 0) return 0;
        var index = (int)Math.Ceiling(percentile / 100.0 * sorted.Count) - 1;
        return sorted[Math.Max(0, Math.Min(index, sorted.Count - 1))];
    }

    /// <summary>
    /// Read one metric by its <see cref="BowireBenchmarkMetric"/> id — the
    /// seam thresholds evaluate through, so adding a metric doesn't mean
    /// teaching the threshold evaluator about it separately. A first-chunk
    /// metric of a run that did not stream is <see cref="double.NaN"/>.
    /// </summary>
    public double Value(BowireBenchmarkMetric metric) => metric switch
    {
        BowireBenchmarkMetric.TtfcP50 => FirstChunk?.P50 ?? double.NaN,
        BowireBenchmarkMetric.TtfcP90 => FirstChunk?.P90 ?? double.NaN,
        BowireBenchmarkMetric.TtfcP95 => FirstChunk?.P95 ?? double.NaN,
        BowireBenchmarkMetric.TtfcP99 => FirstChunk?.P99 ?? double.NaN,
        BowireBenchmarkMetric.TtfcAvg => FirstChunk?.Avg ?? double.NaN,
        BowireBenchmarkMetric.TtfcMin => FirstChunk?.Min ?? double.NaN,
        BowireBenchmarkMetric.TtfcMax => FirstChunk?.Max ?? double.NaN,
        BowireBenchmarkMetric.P50 => P50,
        BowireBenchmarkMetric.P90 => P90,
        BowireBenchmarkMetric.P95 => P95,
        BowireBenchmarkMetric.P99 => P99,
        BowireBenchmarkMetric.Avg => Avg,
        BowireBenchmarkMetric.Min => Min,
        BowireBenchmarkMetric.Max => Max,
        BowireBenchmarkMetric.ErrorRate => ErrorRate,
        BowireBenchmarkMetric.Throughput => Throughput,
        // #624 — a connection hold's metrics; a run has none.
        _ => double.NaN,
    };
}
