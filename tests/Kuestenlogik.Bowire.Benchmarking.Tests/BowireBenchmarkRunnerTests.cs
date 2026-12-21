// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire;
using Kuestenlogik.Bowire.Benchmarking;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.DependencyInjection;
using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.Benchmarking.Tests;

/// <summary>
/// #360 — the invoke loop. Driven through a scripted <see cref="IBowireProtocol"/>
/// so iteration counting, concurrency, warm-up and the success/failure rule
/// are asserted without a live server.
/// </summary>
public sealed class BowireBenchmarkRunnerTests
{
    private static BowireBenchmarkRequest Request(int iterations = 10, int concurrency = 1, int warmup = 0)
        => new()
        {
            ServerUrl = "http://localhost",
            Service = "Svc",
            Method = "M",
            Iterations = iterations,
            Concurrency = concurrency,
            Warmup = warmup,
        };

    [Fact]
    public async Task RunAsync_MakesExactlyTheRequestedNumberOfCalls()
    {
        var protocol = new ScriptedProtocol();
        var run = await BowireBenchmarkRunner.RunAsync(protocol, Request(iterations: 25),
            TestContext.Current.CancellationToken);

        Assert.Equal(25, protocol.Calls);
        Assert.Equal(25, run.Stats.Count);
        Assert.Equal(0, run.Stats.Errors);
    }

    [Fact]
    public async Task RunAsync_WarmupCallsAreMadeButNotMeasured()
    {
        var protocol = new ScriptedProtocol();
        var run = await BowireBenchmarkRunner.RunAsync(protocol, Request(iterations: 10, warmup: 5),
            TestContext.Current.CancellationToken);

        Assert.Equal(15, protocol.Calls);      // warm-up really ran
        Assert.Equal(10, run.Stats.Count);     // but stayed out of the sample
    }

    [Fact]
    public async Task RunAsync_HonoursConcurrencyWithoutLosingIterations()
    {
        // The bounded worker pool must still make exactly N calls, and must
        // actually overlap them — MaxInFlight proves the second part.
        var protocol = new ScriptedProtocol { DelayMs = 15 };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, Request(iterations: 20, concurrency: 4),
            TestContext.Current.CancellationToken);

        Assert.Equal(20, protocol.Calls);
        Assert.Equal(20, run.Stats.Count);
        Assert.True(protocol.MaxInFlight > 1, $"expected overlap, saw {protocol.MaxInFlight}");
        Assert.True(protocol.MaxInFlight <= 4, $"exceeded the concurrency cap: {protocol.MaxInFlight}");
    }

    [Fact]
    public async Task RunAsync_ConcurrencyAboveIterationsDoesNotOverRun()
    {
        var protocol = new ScriptedProtocol();
        var run = await BowireBenchmarkRunner.RunAsync(protocol, Request(iterations: 3, concurrency: 16),
            TestContext.Current.CancellationToken);

        Assert.Equal(3, protocol.Calls);
        Assert.Equal(3, run.Stats.Count);
    }

    [Fact]
    public async Task RunAsync_ErrorStatusesCountAsFailuresNotLatencies()
    {
        // Every third call answers 500.
        var protocol = new ScriptedProtocol { StatusFor = i => i % 3 == 0 ? "500" : "OK" };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, Request(iterations: 9),
            TestContext.Current.CancellationToken);

        Assert.Equal(3, run.Stats.Errors);
        Assert.Equal(6, run.Stats.Count);
        Assert.Equal(3.0 / 9, run.Stats.ErrorRate, 6);
        Assert.NotNull(run.FirstError);
    }

    [Fact]
    public async Task RunAsync_AThrowingTransportIsOneFailedCallNotAFailedRun()
    {
        var protocol = new ScriptedProtocol { ThrowEvery = 2 };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, Request(iterations: 6),
            TestContext.Current.CancellationToken);

        Assert.Equal(3, run.Stats.Errors);
        Assert.Equal(3, run.Stats.Count);
        Assert.Contains("boom", run.FirstError ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ZeroIterationsIsAnEmptyRunNotACrash()
    {
        var protocol = new ScriptedProtocol();
        var run = await BowireBenchmarkRunner.RunAsync(protocol, Request(iterations: 0),
            TestContext.Current.CancellationToken);

        Assert.Equal(0, protocol.Calls);
        Assert.Equal(0, run.Stats.Count);
        Assert.Null(run.FirstError);
    }

    [Theory]
    [InlineData("OK", true)]
    [InlineData("Connected", true)]
    [InlineData("Completed", true)]
    [InlineData("200", true)]
    [InlineData("301", true)]
    [InlineData("404", false)]
    [InlineData("500", false)]
    [InlineData("NotFound", false)]     // gRPC status name
    [InlineData("", true)]              // no status reported → not an error
    [InlineData(null, true)]
    public void IsOk_MatchesTheWorkbenchsRule(string? status, bool expected)
        => Assert.Equal(expected, BowireBenchmarkRunner.IsOk(status));

    /// <summary>
    /// Minimal protocol stub: counts calls, can delay, and can script a
    /// status or a throw per call index.
    /// </summary>
    [Fact]
    public async Task RunAsync_StreamsAStreamingMethodAndTimesItsFirstChunk()
    {
        // #620 — the first chunk comes after 40 ms and the stream ends 40 ms
        // later: time to first chunk and the whole call are told apart.
        var protocol = new ScriptedProtocol { Streams = true, BeforeFirstChunkMs = 40, AfterFirstChunkMs = 40 };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, Request(iterations: 5),
            TestContext.Current.CancellationToken);

        Assert.True(run.Streamed);
        Assert.Equal(5, protocol.StreamCalls);
        Assert.Equal(0, protocol.Calls);
        var firstChunk = Assert.IsType<BowireBenchmarkStats>(run.Stats.FirstChunk);
        Assert.Equal(5, firstChunk.Count);
        Assert.True(firstChunk.Min >= 40, $"first chunk {firstChunk.Min} ms");
        Assert.True(run.Stats.Min >= 80, $"whole call {run.Stats.Min} ms");
        Assert.True(run.Stats.Value(BowireBenchmarkMetric.TtfcP95) < run.Stats.P95);
    }

    [Fact]
    public async Task RunAsync_AUnaryMethodHasNoFirstChunkRatherThanZero()
    {
        var protocol = new ScriptedProtocol();
        var run = await BowireBenchmarkRunner.RunAsync(protocol, Request(iterations: 3),
            TestContext.Current.CancellationToken);

        Assert.False(run.Streamed);
        Assert.Null(run.Stats.FirstChunk);
        Assert.True(double.IsNaN(run.Stats.Value(BowireBenchmarkMetric.TtfcP95)));
        Assert.True(BowireBenchmarkThreshold.TryParse("ttfc-p95 < 500", out var threshold, out _));
        Assert.False(threshold!.Evaluate(run.Stats).Ok);
    }

    [Fact]
    public async Task RunAsync_AStreamWithoutChunksCountsAsDoneWithoutAFirstChunk()
    {
        var protocol = new ScriptedProtocol { Streams = true, Chunks = 0 };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, Request(iterations: 4),
            TestContext.Current.CancellationToken);

        Assert.Equal(4, run.Stats.Count);
        Assert.Equal(0, run.Stats.FirstChunk!.Count);
    }

    [Fact]
    public async Task RunAsync_AnExplicitStreamingFlagSkipsDiscovery()
    {
        // Discovery says unary; the request says streaming and wins.
        var protocol = new ScriptedProtocol { Chunks = 1 };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, new BowireBenchmarkRequest
        {
            ServerUrl = "http://localhost", Service = "Svc", Method = "M", Iterations = 2, Streaming = true,
        }, TestContext.Current.CancellationToken);

        Assert.True(run.Streamed);
        Assert.Equal(2, protocol.StreamCalls);
    }

    // ---- #621 response metrics ----

    private static BowireResponseMetric Declare(string spec)
    {
        Assert.True(BowireResponseMetric.TryParse(spec, out var metric, out var error), error);
        return metric!;
    }

    [Fact]
    public async Task Declared_Metrics_Are_Read_From_Each_Response_And_Aggregated()
    {
        // Call N reports N prompt tokens and 2N completion tokens.
        var protocol = new ScriptedProtocol
        {
            ResponseFor = n => $$"""{ "usage": { "prompt_tokens": {{n}}, "completion_tokens": {{2 * n}} } }""",
        };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, new BowireBenchmarkRequest
        {
            ServerUrl = "x", Service = "Svc", Method = "M", Iterations = 4,
            ResponseMetrics = [Declare("tokens-out=usage.completion_tokens"), Declare("cost=usage.prompt_tokens * rate.input + usage.completion_tokens * rate.output")],
            Rates = new Dictionary<string, double> { ["input"] = 0.5, ["output"] = 2 },
        }, TestContext.Current.CancellationToken);

        var tokens = run.Stats.ResponseMetrics["tokens-out"];
        Assert.Equal((4, 0, 20.0, 2.0, 8.0), (tokens.Count, tokens.Missing, tokens.Sum, tokens.Min, tokens.Max));
        // cost per call = 0.5 N + 4 N = 4.5 N over N = 1..4.
        Assert.Equal(45, run.Stats.ResponseMetrics["cost"].Sum, 6);
    }

    [Fact]
    public async Task A_Field_The_Responses_Lack_Is_Counted_Once_With_Its_Reason_And_Does_Not_Fail_The_Run()
    {
        var protocol = new ScriptedProtocol { ResponseFor = n => n % 2 == 0 ? """{ "usage": { "total": 7 } }""" : "{}" };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, new BowireBenchmarkRequest
        {
            ServerUrl = "x", Service = "Svc", Method = "M", Iterations = 6,
            ResponseMetrics = [Declare("total=usage.total")],
        }, TestContext.Current.CancellationToken);

        var total = run.Stats.ResponseMetrics["total"];
        Assert.Equal((3, 3), (total.Count, total.Missing));
        Assert.Equal("usage.total is missing", total.MissingReason);
        Assert.Equal(0, run.Stats.Errors);
    }

    [Fact]
    public async Task Failed_Calls_Are_Skipped_Like_They_Are_For_Latency()
    {
        var protocol = new ScriptedProtocol { StatusFor = n => n <= 2 ? "Unavailable" : "OK", ResponseFor = _ => """{ "n": 1 }""" };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, new BowireBenchmarkRequest
        {
            ServerUrl = "x", Service = "Svc", Method = "M", Iterations = 5,
            ResponseMetrics = [Declare("n=n")],
        }, TestContext.Current.CancellationToken);

        Assert.Equal((3, 0), (run.Stats.ResponseMetrics["n"].Count, run.Stats.ResponseMetrics["n"].Missing));
    }

    [Fact]
    public async Task A_Header_Is_A_Metric_Too()
    {
        var protocol = new ScriptedProtocol { HeadersFor = n => new() { ["X-Retry-Count"] = (n - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) } };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, new BowireBenchmarkRequest
        {
            ServerUrl = "x", Service = "Svc", Method = "M", Iterations = 3,
            ResponseMetrics = [Declare("retries=header[\"x-retry-count\"]")],
        }, TestContext.Current.CancellationToken);

        Assert.Equal(3, run.Stats.ResponseMetrics["retries"].Sum);
        Assert.Equal(2, run.Stats.ResponseMetrics["retries"].Max);
    }

    [Fact]
    public async Task A_Streamed_Call_Is_Read_From_Its_Last_Chunk()
    {
        // An OpenAI-style stream reports its usage with the final frame.
        var protocol = new ScriptedProtocol
        {
            Streams = true, Chunks = 3,
            ChunkFor = i => i == 2 ? """{ "usage": { "completion_tokens": 42 } }""" : """{ "delta": "x" }""",
        };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, new BowireBenchmarkRequest
        {
            ServerUrl = "x", Service = "Svc", Method = "M", Iterations = 2,
            ResponseMetrics = [Declare("tokens=usage.completion_tokens")],
        }, TestContext.Current.CancellationToken);

        Assert.Equal(84, run.Stats.ResponseMetrics["tokens"].Sum);
    }

    [Fact]
    public async Task A_Threshold_On_A_Declared_Metric_Reads_Its_Aggregation()
    {
        var protocol = new ScriptedProtocol { ResponseFor = n => $$"""{ "cost": {{n}} }""" };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, new BowireBenchmarkRequest
        {
            ServerUrl = "x", Service = "Svc", Method = "M", Iterations = 4,
            ResponseMetrics = [Declare("cost=cost")],
        }, TestContext.Current.CancellationToken);

        Assert.True(BowireBenchmarkThreshold.TryParse("cost-sum < 10", out var sum, out _));
        Assert.True(BowireBenchmarkThreshold.TryParse("cost-max <= 4", out var max, out _));
        Assert.True(BowireBenchmarkThreshold.TryParse("other-sum < 1", out var undeclared, out _));
        Assert.False(sum!.Evaluate(run.Stats).Ok); // 10 is not < 10
        Assert.True(max!.Evaluate(run.Stats).Ok);
        Assert.Equal("cost-sum<10", sum.ToString());
        // A metric the run did not have breaches rather than passing unseen.
        Assert.False(undeclared!.Evaluate(run.Stats).Ok);
    }

    [Fact]
    public async Task Every_Call_Keeps_Where_It_Fell_In_The_Run()
    {
        // #623
        var protocol = new ScriptedProtocol { ThrowEvery = 5 };
        var run = await BowireBenchmarkRunner.RunAsync(protocol,
            new BowireBenchmarkRequest { ServerUrl = "x", Service = "Svc", Method = "M", Iterations = 50, Concurrency = 3 },
            TestContext.Current.CancellationToken);

        var samples = run.Stats.Samples;
        Assert.Equal(50, samples.Count);
        Assert.Equal(10, samples.Count(s => !s.Ok));
        Assert.Equal(samples.OrderBy(s => s.OffsetMs), samples);
        Assert.All(samples, s => Assert.InRange(s.OffsetMs, 0, run.Stats.ElapsedMs));
        var timeline = run.Stats.Timeline!;
        Assert.Equal(BowireBenchmarkTimeline.BucketCount(50), timeline.Buckets.Count);
        Assert.Equal(50, timeline.Buckets.Sum(b => b.Calls));
        Assert.Equal(10, timeline.Buckets.Sum(b => b.Errors));
    }

    // #1168 — the runner calls through the invocation pipeline, so a host's
    // target policy holds for a benchmark as for any other call.
    private static BowireInvocationPipeline Locked(IBowireProtocol protocol, string allowed)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);
        var options = new BowireOptions { LockServerUrl = true, ServerUrl = allowed };
        return new BowireInvocationPipeline(registry, options, BowireTargetPolicy.For(options),
            new ServiceCollection().BuildServiceProvider());
    }

    [Fact]
    public async Task RunAsync_ARefusedTargetIsRefusedWithTargetNotAllowed_BeforeAnyCallOrDiscovery()
    {
        var protocol = new ScriptedProtocol();
        var request = new BowireBenchmarkRequest { ServerUrl = "http://169.254.169.254", Service = "Svc", Method = "M", Iterations = 5 };

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(() => BowireBenchmarkRunner.RunAsync(
            Locked(protocol, "http://localhost"), protocol, request, TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.TargetNotAllowed, ex.Failure);
        Assert.Equal("TARGET_NOT_ALLOWED", ex.Reason);
        Assert.Equal(0, protocol.Calls);
        Assert.Equal(0, protocol.Discoveries);
    }

    [Fact]
    public async Task RunAsync_AnAllowedTargetRunsThroughThePipeline()
    {
        var protocol = new ScriptedProtocol();
        var run = await BowireBenchmarkRunner.RunAsync(Locked(protocol, "http://localhost"), protocol,
            Request(iterations: 4), TestContext.Current.CancellationToken);

        Assert.Equal(4, protocol.Calls);
        Assert.Equal(0, run.Stats.Errors);
    }

    [Fact]
    public async Task RunAsync_APluginFailureIsOneFailedCall_NamedAsTheOtherSurfacesNameIt()
    {
        var protocol = new ScriptedProtocol { ThrowEvery = 2 };
        var run = await BowireBenchmarkRunner.RunAsync(protocol, Request(iterations: 4), TestContext.Current.CancellationToken);

        Assert.Equal(2, run.Stats.Errors);
        Assert.StartsWith("UPSTREAM_ERROR: ", run.FirstError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_AStreamRunsThroughThePipeline()
    {
        var protocol = new ScriptedProtocol { Streams = true, ChunkFor = i => "{\"n\":" + i + "}" };
        var run = await BowireBenchmarkRunner.RunAsync(Locked(protocol, "http://localhost"), protocol,
            Request(iterations: 3), TestContext.Current.CancellationToken);

        Assert.True(run.Streamed);
        Assert.Equal(3, protocol.StreamCalls);
        Assert.Equal(0, run.Stats.Errors);
    }

    private sealed class ScriptedProtocol : IBowireProtocol
    {
        private int _calls;
        private int _inFlight;
        private int _maxInFlight;

        public int Calls => _calls;
        public int MaxInFlight => _maxInFlight;
        public int DelayMs { get; init; }
        public int ThrowEvery { get; init; }
        public Func<int, string>? StatusFor { get; init; }

        // #621 — what call N answers, and the headers it answers with.
        public Func<int, string>? ResponseFor { get; init; }
        public Func<int, Dictionary<string, string>>? HeadersFor { get; init; }

        // #621 — chunk i of a stream.
        public Func<int, string>? ChunkFor { get; init; }

        // #620 — a stream: discovery lists Svc/M as server streaming, and
        // each call waits before its first chunk and again before it ends.
        public bool Streams { get; init; }
        public int BeforeFirstChunkMs { get; init; }
        public int AfterFirstChunkMs { get; init; }
        public int Chunks { get; init; } = 3;
        public int StreamCalls => _streamCalls;
        private int _streamCalls;

        public string Id => "scripted";
        public string Name => "scripted";
        public string IconSvg => "";

        public async Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            var index = Interlocked.Increment(ref _calls);
            var now = Interlocked.Increment(ref _inFlight);
            // Racy by nature; a high-water mark only ever under-reports, so
            // the "> 1" assertion stays sound.
            if (now > _maxInFlight) _maxInFlight = now;
            try
            {
                if (DelayMs > 0) await Task.Delay(DelayMs, ct).ConfigureAwait(false);
                if (ThrowEvery > 0 && index % ThrowEvery == 0) throw new InvalidOperationException("boom");
                var status = StatusFor?.Invoke(index) ?? "OK";
                return new InvokeResult(ResponseFor?.Invoke(index) ?? "{}", 1, status, HeadersFor?.Invoke(index) ?? []);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        public int Discoveries => _discoveries;
        private int _discoveries;

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Discover();

        private Task<List<BowireServiceInfo>> Discover()
        {
            Interlocked.Increment(ref _discoveries);
            return Task.FromResult(new List<BowireServiceInfo>
            {
                new("Svc", "pkg", [new BowireMethodInfo("M", "Svc/M", false, Streams, Message("In"), Message("Out"), Streams ? "ServerStreaming" : "Unary")]),
            });
        }

        private static BowireMessageInfo Message(string name) => new(name, name, []);

        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Interlocked.Increment(ref _streamCalls);
            if (BeforeFirstChunkMs > 0) await AtLeast(BeforeFirstChunkMs, ct).ConfigureAwait(false);
            for (var i = 0; i < Chunks; i++)
            {
                yield return ChunkFor?.Invoke(i) ?? "{}";
                if (i == 0 && AfterFirstChunkMs > 0) await AtLeast(AfterFirstChunkMs, ct).ConfigureAwait(false);
            }
        }

        // The runner times a call with a Stopwatch; Task.Delay waits on the
        // timer's clock, which on Linux may end a fraction of a millisecond
        // before the Stopwatch has seen the full delay (a 40 + 40 ms stream
        // measured 79.68 ms). Wait until the Stopwatch has seen it, so the
        // stub takes at least what it claims on the clock that measures it.
        private static async Task AtLeast(int ms, CancellationToken ct)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var wanted = TimeSpan.FromMilliseconds(ms);
            await Task.Delay(wanted, ct).ConfigureAwait(false);
            while (clock.Elapsed < wanted) await Task.Delay(1, ct).ConfigureAwait(false);
        }

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }
}
