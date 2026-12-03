// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Benchmarking;

/// <summary>
/// #623 — one call of a run, where it fell in the run: <paramref name="OffsetMs"/>
/// is when it completed, counted from the run's start.
/// </summary>
/// <param name="OffsetMs">When the call completed, milliseconds after the run started.</param>
/// <param name="LatencyMs">How long it took.</param>
/// <param name="Ok">Whether it succeeded.</param>
/// <param name="FirstChunkMs">#620 — its time to first chunk, for a streamed call that produced one.</param>
public sealed record BowireBenchmarkSample(double OffsetMs, double LatencyMs, bool Ok, double? FirstChunkMs = null);

/// <summary>#623 — a part of a run a threshold can speak about.</summary>
public enum BowireRunWindow
{
    /// <summary>The whole run.</summary>
    Whole,

    /// <summary>The first half of the run's wall clock.</summary>
    FirstHalf,

    /// <summary>The second half of the run's wall clock.</summary>
    LastHalf,

    /// <summary>The first quarter of the run's wall clock.</summary>
    FirstQuarter,

    /// <summary>The last quarter of the run's wall clock.</summary>
    LastQuarter,
}

/// <summary>
/// #623 — one slice of a run's wall clock: the calls that completed in it,
/// how many failed, and the latency of the ones that did not.
/// </summary>
/// <param name="StartMs">Where the slice starts, milliseconds after the run started.</param>
/// <param name="EndMs">Where it ends.</param>
/// <param name="Calls">Calls that completed in it.</param>
/// <param name="Errors">How many of them failed.</param>
/// <param name="ErrorRate">Errors as a fraction of calls; <see cref="double.NaN"/> for an empty slice.</param>
/// <param name="P50">Median latency of its successful calls; <see cref="double.NaN"/> without any.</param>
/// <param name="P95">95th-percentile latency of its successful calls; <see cref="double.NaN"/> without any.</param>
public sealed record BowireTimelineBucket(double StartMs, double EndMs, int Calls, int Errors, double ErrorRate, double P50, double P95);

/// <summary>
/// #623 — the shape of a run: its calls in time order, bucketed over its
/// wall clock. A run that is uniformly flaky and one that collapsed halfway
/// report the same error rate in total; here they look different.
/// <para>
/// The number of buckets follows the run's size, not a fixed interval:
/// about the square root of the call count, at least 4 and at most 40, so a
/// short run is not a row of empty slices and a long one is not a single
/// smear. The rail's sparkline uses the same rule.
/// </para>
/// </summary>
public sealed class BowireBenchmarkTimeline
{
    /// <summary>The fewest buckets a run with enough calls is split into.</summary>
    public const int MinBuckets = 4;

    /// <summary>The most buckets a run is split into.</summary>
    public const int MaxBuckets = 40;

    private BowireBenchmarkTimeline(double bucketMs, IReadOnlyList<BowireTimelineBucket> buckets)
    {
        BucketMs = bucketMs;
        Buckets = buckets;
    }

    /// <summary>How long each bucket is, in milliseconds.</summary>
    public double BucketMs { get; }

    /// <summary>The buckets, in time order.</summary>
    public IReadOnlyList<BowireTimelineBucket> Buckets { get; }

    /// <summary>How many buckets a run of <paramref name="calls"/> calls is split into.</summary>
    public static int BucketCount(int calls) =>
        calls <= 0 ? 0 : Math.Min(calls, Math.Clamp((int)Math.Round(Math.Sqrt(calls)), MinBuckets, MaxBuckets));

    /// <summary>
    /// Bucket <paramref name="samples"/> over a run of <paramref name="elapsedMs"/>.
    /// A sample at or past the end falls into the last bucket.
    /// </summary>
    public static BowireBenchmarkTimeline From(IReadOnlyList<BowireBenchmarkSample> samples, double elapsedMs)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var count = BucketCount(samples.Count);
        if (count == 0) return new BowireBenchmarkTimeline(0, []);

        var span = Math.Max(elapsedMs, samples.Max(s => s.OffsetMs));
        if (span <= 0) span = 1;
        var width = span / count;
        var slots = new List<BowireBenchmarkSample>[count];
        for (var i = 0; i < count; i++) slots[i] = [];
        foreach (var sample in samples)
        {
            slots[Math.Clamp((int)(sample.OffsetMs / width), 0, count - 1)].Add(sample);
        }

        var buckets = new BowireTimelineBucket[count];
        for (var i = 0; i < count; i++)
        {
            var slot = slots[i];
            var errors = slot.Count(s => !s.Ok);
            var ok = slot.Where(s => s.Ok).Select(s => s.LatencyMs).Order().ToArray();
            buckets[i] = new BowireTimelineBucket(
                i * width, (i + 1) * width, slot.Count, errors,
                slot.Count > 0 ? (double)errors / slot.Count : double.NaN,
                ok.Length > 0 ? BowireBenchmarkStats.PercentileOfSorted(ok, 50) : double.NaN,
                ok.Length > 0 ? BowireBenchmarkStats.PercentileOfSorted(ok, 95) : double.NaN);
        }
        return new BowireBenchmarkTimeline(width, buckets);
    }

    /// <summary>The part of a run of <paramref name="elapsedMs"/> a window covers, as start and end offsets.</summary>
    public static (double StartMs, double EndMs) Bounds(BowireRunWindow window, double elapsedMs) => window switch
    {
        BowireRunWindow.FirstHalf => (0, elapsedMs / 2),
        BowireRunWindow.LastHalf => (elapsedMs / 2, elapsedMs),
        BowireRunWindow.FirstQuarter => (0, elapsedMs / 4),
        BowireRunWindow.LastQuarter => (elapsedMs * 3 / 4, elapsedMs),
        _ => (0, elapsedMs),
    };

    /// <summary>The suffix a threshold names a window with: <c>-last-quarter</c>; empty for the whole run.</summary>
    public static string WindowSuffix(BowireRunWindow window) => window switch
    {
        BowireRunWindow.FirstHalf => "-first-half",
        BowireRunWindow.LastHalf => "-last-half",
        BowireRunWindow.FirstQuarter => "-first-quarter",
        BowireRunWindow.LastQuarter => "-last-quarter",
        _ => "",
    };

    /// <summary>Split a trailing window suffix (<c>-last-quarter</c>, <c>_last_half</c> …) off a threshold's metric.</summary>
    public static bool TrySplitWindow(string metric, out string rest, out BowireRunWindow window)
    {
        ArgumentNullException.ThrowIfNull(metric);
        var normalised = metric.Replace('_', '-');
        foreach (var candidate in (BowireRunWindow[])[BowireRunWindow.FirstHalf, BowireRunWindow.LastHalf, BowireRunWindow.FirstQuarter, BowireRunWindow.LastQuarter])
        {
            var suffix = WindowSuffix(candidate);
            if (normalised.Length > suffix.Length && normalised.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                rest = metric[..^suffix.Length];
                window = candidate;
                return true;
            }
        }
        rest = metric;
        window = BowireRunWindow.Whole;
        return false;
    }
}
