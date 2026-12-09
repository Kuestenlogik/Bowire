// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;

namespace Kuestenlogik.Bowire.Benchmarking;

/// <summary>What to measure and how hard to push (#360).</summary>
public sealed class BowireBenchmarkRequest
{
    /// <summary>Target server URL.</summary>
    public required string ServerUrl { get; init; }

    /// <summary>Service to call.</summary>
    public required string Service { get; init; }

    /// <summary>Method to call.</summary>
    public required string Method { get; init; }

    /// <summary>Request payload, if the method takes one.</summary>
    public string? Body { get; init; }

    /// <summary>Total number of calls to make.</summary>
    public int Iterations { get; init; } = 50;

    /// <summary>How many calls may be in flight at once.</summary>
    public int Concurrency { get; init; } = 1;

    /// <summary>Calls made before measurement starts, to shake out JIT / connection setup.</summary>
    public int Warmup { get; init; }

    /// <summary>Metadata headers to send with every call.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    /// <summary>
    /// #620 — whether the method streams its answer. A streaming call is
    /// read to its end and also timed to its first chunk. Null asks the
    /// plugin's discovery once before the run; see
    /// <see cref="BowireBenchmarkRunner.IsStreamingAsync"/>.
    /// </summary>
    public bool? Streaming { get; init; }

    /// <summary>
    /// #621 — values each completed call's response reports, aggregated
    /// per metric into <see cref="BowireBenchmarkStats.ResponseMetrics"/>.
    /// A streamed call is read from its last chunk.
    /// </summary>
    public IReadOnlyList<BowireResponseMetric>? ResponseMetrics { get; init; }

    /// <summary>#621 — the rates of the run's price profile, for <c>rate.name</c> in an expression.</summary>
    public IReadOnlyDictionary<string, double>? Rates { get; init; }
}

/// <summary>One completed benchmark run.</summary>
/// <param name="Stats">Aggregate statistics over the measured calls.</param>
/// <param name="ElapsedMs">Wall-clock duration of the measured phase.</param>
/// <param name="FirstError">The first error message observed, if any — the operator's first clue.</param>
public sealed record BowireBenchmarkRun(BowireBenchmarkStats Stats, long ElapsedMs, string? FirstError)
{
    /// <summary>#620 — whether the calls were streamed, so time to first chunk was measured.</summary>
    public bool Streamed { get; init; }
}

/// <summary>
/// Drives a protocol plugin's invoke path in a loop and collects latencies
/// (#360). Deliberately thin: it owns concurrency, warm-up and timing, and
/// leaves the transport to <see cref="IBowireProtocol"/> — the same seam
/// <c>bowire call</c> and <c>bowire test</c> invoke through, so a benchmark
/// measures the request path the rest of the tool actually uses.
/// </summary>
public static class BowireBenchmarkRunner
{
    /// <summary>
    /// Run <paramref name="request"/> against <paramref name="protocol"/>.
    /// Failures are counted rather than thrown: a benchmark's job is to
    /// report an error rate, not to abandon the run on the first 500.
    /// </summary>
    public static async Task<BowireBenchmarkRun> RunAsync(
        IBowireProtocol protocol, BowireBenchmarkRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        ArgumentNullException.ThrowIfNull(request);

        var iterations = Math.Max(0, request.Iterations);
        var concurrency = Math.Max(1, request.Concurrency);
        var streaming = request.Streaming ?? await IsStreamingAsync(protocol, request, ct).ConfigureAwait(false);

        // Warm-up calls are made and discarded — their latencies would
        // otherwise drag the percentiles toward first-call costs (JIT,
        // TLS handshake, connection pool fill) that no steady-state
        // consumer pays.
        for (var i = 0; i < Math.Max(0, request.Warmup); i++)
        {
            ct.ThrowIfCancellationRequested();
            await InvokeOnceAsync(protocol, request, streaming, ct).ConfigureAwait(false);
        }

        var latencies = new double[iterations];
        var firstChunks = new double?[iterations];
        var failed = new bool[iterations];
        var errors = new string?[iterations];
        var declared = request.ResponseMetrics ?? [];
        var reported = new IReadOnlyList<BowireResponseMetricValue>?[iterations];
        // #623 — when each call completed, so the report can show the run's shape.
        var offsets = new double[iterations];

        var sw = Stopwatch.StartNew();
        if (iterations > 0)
        {
            // A bounded worker pool rather than one task per iteration:
            // 10_000 iterations at concurrency 4 must be four callers
            // taking the next index, not 10_000 tasks fighting the pool.
            var next = -1;
            var workers = new Task[Math.Min(concurrency, iterations)];
            for (var w = 0; w < workers.Length; w++)
            {
                workers[w] = Task.Run(async () =>
                {
                    while (true)
                    {
                        var index = Interlocked.Increment(ref next);
                        if (index >= iterations) return;
                        ct.ThrowIfCancellationRequested();

                        var callSw = Stopwatch.StartNew();
                        var (ok, error, firstChunk, response, headers) = await InvokeOnceAsync(protocol, request, streaming, ct).ConfigureAwait(false);
                        callSw.Stop();

                        if (ok && declared.Count > 0)
                            reported[index] = BowireResponseMetricValue.EvaluateAll(declared, response, headers, request.Rates);

                        offsets[index] = sw.Elapsed.TotalMilliseconds;
                        latencies[index] = callSw.Elapsed.TotalMilliseconds;
                        firstChunks[index] = firstChunk;
                        failed[index] = !ok;
                        errors[index] = error;
                    }
                }, ct);
            }
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        sw.Stop();

        // A failed call's duration is not a latency sample — it usually
        // measures how fast the server said no. Count it in the error rate
        // and keep it out of the percentiles.
        var measured = new List<double>(iterations);
        var measuredFirstChunks = new List<double>(iterations);
        var errorCount = 0;
        string? firstError = null;
        for (var i = 0; i < iterations; i++)
        {
            if (failed[i])
            {
                errorCount++;
                firstError ??= errors[i];
            }
            else
            {
                measured.Add(latencies[i]);
                // A stream that ended without a chunk has no first-chunk time.
                if (firstChunks[i] is { } first) measuredFirstChunks.Add(first);
            }
        }

        var stats = BowireBenchmarkStats.From(measured, errorCount, sw.Elapsed.TotalSeconds,
            streaming ? measuredFirstChunks : null);
        if (declared.Count > 0) stats.ResponseMetrics = AggregateResponseMetrics(declared, reported);
        stats.WithSamples(
            [.. Enumerable.Range(0, iterations).Select(i => new BowireBenchmarkSample(offsets[i], latencies[i], !failed[i], failed[i] ? null : firstChunks[i]))],
            sw.Elapsed.TotalMilliseconds);
        return new BowireBenchmarkRun(stats, sw.ElapsedMilliseconds, firstError) { Streamed = streaming };
    }

    /// <summary>
    /// #620 — whether <paramref name="request"/>'s method streams, as the
    /// plugin's discovery describes it: server streaming without client
    /// streaming, which <see cref="IBowireProtocol.InvokeStreamAsync"/>
    /// serves. A method discovery does not list, or a discovery that
    /// fails, is taken as unary: the run then measures what it always did.
    /// </summary>
    public static async Task<bool> IsStreamingAsync(
        IBowireProtocol protocol, BowireBenchmarkRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        ArgumentNullException.ThrowIfNull(request);
        List<Models.BowireServiceInfo> services;
        try
        {
            services = await protocol.DiscoverAsync(request.ServerUrl, true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
        var method = services
            .Where(s => string.Equals(s.Name, request.Service, StringComparison.Ordinal))
            .SelectMany(s => s.Methods)
            .FirstOrDefault(m => string.Equals(m.Name, request.Method, StringComparison.Ordinal)
                || string.Equals(m.FullName, request.Method, StringComparison.Ordinal));
        return method is { ServerStreaming: true, ClientStreaming: false };
    }

    // #621 — failed calls are skipped as they are for latency; a value a
    // response did not yield is counted once per metric, with the first reason.
    private static Dictionary<string, BowireResponseMetricStats> AggregateResponseMetrics(
        IReadOnlyList<BowireResponseMetric> declared, IReadOnlyList<BowireResponseMetricValue>?[] reported)
    {
        var result = new Dictionary<string, BowireResponseMetricStats>(StringComparer.Ordinal);
        for (var m = 0; m < declared.Count; m++)
        {
            var values = new List<double>();
            var missing = 0;
            string? reason = null;
            foreach (var call in reported)
            {
                if (call is null) continue;
                var value = call[m];
                if (value.Value is { } v) values.Add(v);
                else
                {
                    missing++;
                    reason ??= value.Missing;
                }
            }
            result[declared[m].Name] = BowireResponseMetricStats.From(declared[m].Name, declared[m].Expression.Source, values, missing, reason);
        }
        return result;
    }

    private static async Task<(bool Ok, string? Error, double? FirstChunkMs, string? Response, IReadOnlyDictionary<string, string>? Headers)> InvokeOnceAsync(
        IBowireProtocol protocol, BowireBenchmarkRequest request, bool streaming, CancellationToken ct)
    {
        try
        {
            var metadata = request.Metadata is null
                ? null
                : new Dictionary<string, string>(request.Metadata, StringComparer.Ordinal);
            var messages = request.Body is null ? new List<string>() : [request.Body];

            if (streaming)
            {
                // The clock runs from the call to the first element; the
                // caller's stopwatch takes the whole stream to its end.
                var sw = Stopwatch.StartNew();
                double? first = null;
                string? last = null;
                // #1168 — still calls the plugin directly, without the invocation pipeline's target policy, trace stamp and errors.
                await foreach (var chunk in protocol.InvokeStreamAsync(
                    request.ServerUrl, request.Service, request.Method,
                    messages, false, metadata, ct).ConfigureAwait(false))
                {
                    first ??= sw.Elapsed.TotalMilliseconds;
                    last = chunk;
                }
                // The last chunk is where a stream reports its totals
                // (an OpenAI-style stream's usage comes with its final frame).
                return (true, null, first, last, null);
            }

            // #1168 — still calls the plugin directly, without the invocation pipeline's target policy, trace stamp and errors.
            var result = await protocol.InvokeAsync(
                request.ServerUrl, request.Service, request.Method,
                messages, false, metadata, ct).ConfigureAwait(false);

            return IsOk(result?.Status)
                ? (true, null, null, result?.Response, result?.Metadata)
                : (false, $"status {result?.Status ?? "(none)"}", null, null, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Any transport-level throw is one failed call, not a failed
            // run — the whole point of the error-rate metric.
            return (false, ex.Message, null, null, null);
        }
    }

    /// <summary>
    /// Whether a call counts as successful. Mirrors <c>isHistoryEntryOk</c>
    /// in the workbench (history-env.js) exactly — 'OK' / 'Connected' /
    /// 'Completed', any numeric status below 400, everything else an error.
    /// The UI's benchmark rail classifies through that same helper, and a
    /// CLI that drew the line elsewhere would report a different error rate
    /// than the rail for an identical run.
    /// </summary>
    public static bool IsOk(string? status)
    {
        if (string.IsNullOrEmpty(status)) return true;
        if (status is "OK" or "Connected" or "Completed") return true;
        if (int.TryParse(status, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var code))
        {
            return code < 400;
        }
        // A gRPC status name other than OK is an error.
        return false;
    }
}
