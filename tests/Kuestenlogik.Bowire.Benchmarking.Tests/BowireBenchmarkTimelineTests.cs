// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;

namespace Kuestenlogik.Bowire.Benchmarking.Tests;

/// <summary>#623 — the shape of a run: samples in time order, bucketed, and thresholds over part of it.</summary>
public sealed class BowireBenchmarkTimelineTests
{
    // 100 calls, one every 10 ms over a one-second run; the last quarter fails.
    private static BowireBenchmarkStats Degrading()
    {
        var samples = Enumerable.Range(0, 100)
            .Select(i => new BowireBenchmarkSample((i + 1) * 10.0, 20 + i, Ok: i < 75))
            .ToList();
        return BowireBenchmarkStats
            .From(samples.Where(s => s.Ok).Select(s => s.LatencyMs), samples.Count(s => !s.Ok), 1.0)
            .WithSamples(samples, 1000);
    }

    // The same 25 failures, spread evenly: one in four from start to finish.
    private static BowireBenchmarkStats UniformlyFlaky()
    {
        var samples = Enumerable.Range(0, 100)
            .Select(i => new BowireBenchmarkSample((i + 1) * 10.0, 20, Ok: i % 4 != 3))
            .ToList();
        return BowireBenchmarkStats
            .From(samples.Where(s => s.Ok).Select(s => s.LatencyMs), samples.Count(s => !s.Ok), 1.0)
            .WithSamples(samples, 1000);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    [InlineData(10, 4)]
    [InlineData(100, 10)]
    [InlineData(400, 20)]
    [InlineData(100_000, 40)]
    public void The_Bucket_Count_Follows_The_Run_Size(int calls, int buckets) =>
        Assert.Equal(buckets, BowireBenchmarkTimeline.BucketCount(calls));

    [Fact]
    public void Buckets_Hold_The_Calls_That_Completed_In_Them()
    {
        var timeline = Degrading().Timeline!;
        Assert.Equal(10, timeline.Buckets.Count);
        Assert.Equal(100, timeline.BucketMs, 3);
        Assert.Equal(100, timeline.Buckets.Sum(b => b.Calls));
        Assert.All(timeline.Buckets.Take(7), b => Assert.Equal(0, b.ErrorRate));
        Assert.Equal(1, timeline.Buckets[^1].ErrorRate);
        Assert.True(double.IsNaN(timeline.Buckets[^1].P95), "a bucket without a successful call has no latency");
        Assert.True(timeline.Buckets[1].P95 > timeline.Buckets[0].P95);
    }

    [Fact]
    public void A_Degrading_Run_And_A_Flaky_One_Have_The_Same_Total_And_Different_Shapes()
    {
        var degrading = Degrading();
        var flaky = UniformlyFlaky();
        Assert.Equal(degrading.ErrorRate, flaky.ErrorRate);

        Assert.True(BowireBenchmarkThreshold.TryParse("error-rate-last-quarter < 0.3", out var guard, out var error), error);
        Assert.Equal(BowireRunWindow.LastQuarter, guard!.Window);
        var onDegrading = guard.Evaluate(degrading);
        var onFlaky = guard.Evaluate(flaky);
        Assert.False(onDegrading.Ok);
        Assert.Equal(25.0 / 26, onDegrading.Actual, 6);
        Assert.True(onFlaky.Ok);
        Assert.Equal(7.0 / 26, onFlaky.Actual, 6);
    }

    [Theory]
    [InlineData("p95-first-half < 100", BowireBenchmarkMetric.P95, BowireRunWindow.FirstHalf, "p95-first-half<100")]
    [InlineData("p(95)_last_half <= 100", BowireBenchmarkMetric.P95, BowireRunWindow.LastHalf, "p95-last-half<=100")]
    [InlineData("throughput-first-quarter >= 50", BowireBenchmarkMetric.Throughput, BowireRunWindow.FirstQuarter, "throughput-first-quarter>=50")]
    [InlineData("errors-Last-Quarter < 0.02", BowireBenchmarkMetric.ErrorRate, BowireRunWindow.LastQuarter, "error-rate-last-quarter<0.02")]
    public void Window_Thresholds_Parse_In_Every_Spelling(string spec, BowireBenchmarkMetric metric, BowireRunWindow window, string canonical)
    {
        Assert.True(BowireBenchmarkThreshold.TryParse(spec, out var threshold, out var error), error);
        Assert.Equal((metric, window, (string?)null), (threshold!.Metric, threshold.Window, threshold.ResponseMetric));
        Assert.Equal(canonical, threshold.ToString());
    }

    [Fact]
    public void A_Window_Reads_Only_Its_Part_Of_The_Run()
    {
        var degrading = Degrading();
        var first = degrading.ForWindow(BowireRunWindow.FirstHalf)!;
        Assert.Equal((49, 0), (first.Count, first.Errors));
        Assert.Equal(98, first.Throughput, 3);
        var last = degrading.ForWindow(BowireRunWindow.LastHalf)!;
        Assert.Equal((26, 25), (last.Count, last.Errors));
        Assert.Same(degrading, degrading.ForWindow(BowireRunWindow.Whole));
    }

    [Fact]
    public void A_Window_Without_Calls_Breaches_Rather_Than_Passing_Unseen()
    {
        // Every call completed in the first tenth of the run.
        var samples = Enumerable.Range(0, 20).Select(i => new BowireBenchmarkSample(i + 1, 5, true)).ToList();
        var stats = BowireBenchmarkStats.From(samples.Select(s => s.LatencyMs), 0, 1).WithSamples(samples, 1000);
        Assert.True(BowireBenchmarkThreshold.TryParse("error-rate-last-quarter < 0.5", out var t, out _));
        var result = t!.Evaluate(stats);
        Assert.False(result.Ok);
        Assert.True(double.IsNaN(result.Actual));

        // Statistics without samples have no shape to read either.
        Assert.False(t.Evaluate(BowireBenchmarkStats.From([5.0], 0, 1)).Ok);
    }

    [Fact]
    public void The_K6_Export_Carries_The_Timeline_And_The_Window_Threshold()
    {
        var stats = Degrading();
        Assert.True(BowireBenchmarkThreshold.TryParse("error-rate-last-quarter < 0.02", out var t, out _));
        using var doc = JsonDocument.Parse(BowireK6Summary.Render(stats, [t!.Evaluate(stats)]));
        var timeline = doc.RootElement.GetProperty("bowire").GetProperty("timeline");
        Assert.Equal(100, timeline.GetProperty("bucketMs").GetDouble(), 3);
        var buckets = timeline.GetProperty("buckets");
        Assert.Equal(10, buckets.GetArrayLength());
        Assert.Equal(JsonValueKind.Null, buckets[9].GetProperty("p95").ValueKind);
        Assert.Equal(1, buckets[9].GetProperty("errorRate").GetDouble());
        Assert.False(doc.RootElement.GetProperty("metrics").GetProperty("http_req_failed")
            .GetProperty("thresholds").GetProperty("error-rate-last-quarter<0.02").GetProperty("ok").GetBoolean());
    }
}
