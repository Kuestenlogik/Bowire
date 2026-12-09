// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;

namespace Kuestenlogik.Bowire.Benchmarking;

/// <summary>#624 — how a held connection ended.</summary>
public enum BowireConnectionEnd
{
    /// <summary>It was still open when the hold ended, and we closed it.</summary>
    ClosedByUs,

    /// <summary>The peer ended it: the stream finished on its own.</summary>
    ClosedByPeer,

    /// <summary>It failed: the transport threw, or the plugin could not open it.</summary>
    Error,

    /// <summary>No first chunk arrived within the first-chunk timeout, so we gave up on it.</summary>
    Timeout,
}

/// <summary>#624 — what a connection-hold run opens and for how long.</summary>
public sealed record BowireHoldRequest
{
    /// <summary>Target server URL.</summary>
    public required string ServerUrl { get; init; }

    /// <summary>Service name as discovery reports it.</summary>
    public required string Service { get; init; }

    /// <summary>Method name within <see cref="Service"/>.</summary>
    public required string Method { get; init; }

    /// <summary>
    /// The request body: the stream's request, or the first message sent on
    /// a channel (a WebSocket that answers only when spoken to). Null sends nothing.
    /// </summary>
    public string? Body { get; init; }

    /// <summary>Request metadata / headers.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    /// <summary>How many connections are held at once.</summary>
    public int Connections { get; init; } = 1;

    /// <summary>How long the hold lasts; every connection still open then is closed by us.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>
    /// A connection held to the end whose last chunk is at least this old is
    /// reported as quiet: open, but silent. Zero turns the distinction off.
    /// </summary>
    public TimeSpan QuietAfter { get; init; }

    /// <summary>A connection with no first chunk within this time ends as <see cref="BowireConnectionEnd.Timeout"/>; null waits for the whole hold.</summary>
    public TimeSpan? FirstChunkTimeout { get; init; }

    /// <summary>Whether a connection that ends early is replaced, so the hold keeps <see cref="Connections"/> open.</summary>
    public bool Reconnect { get; init; }

    /// <summary>The most replacements per connection slot, so a target that refuses every connection does not spin.</summary>
    public int MaxReconnects { get; init; } = 10;

    /// <summary>
    /// Whether to hold a channel (<see cref="IBowireProtocol.OpenChannelAsync"/>,
    /// a WebSocket) rather than a server stream (<see cref="IBowireProtocol.InvokeStreamAsync"/>,
    /// SSE, a gRPC server stream). Null decides: from discovery where it lists
    /// the method (streaming from the client side is a channel), else by
    /// asking the plugin for a channel and taking a stream when it has none.
    /// </summary>
    public bool? Channel { get; init; }
}

/// <summary>#624 — one connection of a hold, from open to end.</summary>
/// <param name="Slot">Which of the held connections it is (1-based).</param>
/// <param name="Attempt">0 for the slot's first connection, 1 and up for its replacements.</param>
/// <param name="OpenedAtMs">When it was opened, milliseconds after the hold started.</param>
/// <param name="LifetimeMs">How long it stayed up.</param>
/// <param name="FirstChunkMs">Time from opening to its first chunk; null when none came.</param>
/// <param name="Chunks">How many chunks arrived.</param>
/// <param name="GapsMs">The time between consecutive chunks, in order.</param>
/// <param name="End">How it ended.</param>
/// <param name="Error">The error, for <see cref="BowireConnectionEnd.Error"/>.</param>
/// <param name="SilentForMs">How long it had been silent when it ended: since its last chunk, or since it opened.</param>
/// <param name="Quiet">Held to the end, but silent for at least the quiet threshold: open, not dropped.</param>
public sealed record BowireHeldConnection(
    int Slot, int Attempt, double OpenedAtMs, double LifetimeMs, double? FirstChunkMs, int Chunks,
    IReadOnlyList<double> GapsMs, BowireConnectionEnd End, string? Error, double SilentForMs, bool Quiet);

/// <summary>
/// #624 — what became of a hold's connections: the survival numbers a
/// threshold reads, over every connection it opened.
/// </summary>
public sealed class BowireHoldStats
{
    private BowireHoldStats() { }

    /// <summary>How many connections were held at once.</summary>
    public int Slots { get; private init; }

    /// <summary>Whether they were held as channels (<see cref="IBowireProtocol.OpenChannelAsync"/>) rather than server streams.</summary>
    public bool Channel { get; internal set; }

    /// <summary>Every connection, in the order they were opened.</summary>
    public IReadOnlyList<BowireHeldConnection> Connections { get; private init; } = [];

    /// <summary>
    /// The slots' first connections that lasted to the end, as a fraction
    /// of the slots. A replacement does not count: a reconnect hides a drop
    /// from whoever is listening, not from this number.
    /// </summary>
    public double Survival { get; private init; }

    /// <summary>Slots whose current connection was open at the end, replacements included.</summary>
    public int UpAtEnd { get; private init; }

    /// <summary>Replacements opened to keep the slots filled.</summary>
    public int Reconnects { get; private init; }

    /// <summary>Connections that ended before the hold did: closed by the peer, failed, or timed out.</summary>
    public int Dropped { get; private init; }

    /// <summary>Connections held to the end that were silent for at least the quiet threshold.</summary>
    public int Quiet { get; private init; }

    /// <summary>How the connections ended, by outcome.</summary>
    public IReadOnlyDictionary<BowireConnectionEnd, int> Ends { get; private init; } = new Dictionary<BowireConnectionEnd, int>();

    /// <summary>Lifetimes of every connection, in milliseconds.</summary>
    public BowireBenchmarkStats Lifetimes { get; private init; } = BowireBenchmarkStats.From([], 0, 0);

    /// <summary>Gaps between consecutive chunks over every connection, in milliseconds.</summary>
    public BowireBenchmarkStats Gaps { get; private init; } = BowireBenchmarkStats.From([], 0, 0);

    /// <summary>Time to first chunk over the connections that got one, in milliseconds.</summary>
    public BowireBenchmarkStats FirstChunk { get; private init; } = BowireBenchmarkStats.From([], 0, 0);

    /// <summary>The statistics of a hold of <paramref name="slots"/> connections.</summary>
    public static BowireHoldStats From(int slots, IReadOnlyList<BowireHeldConnection> connections)
    {
        ArgumentNullException.ThrowIfNull(connections);
        var firsts = connections.Where(c => c.Attempt == 0).ToList();
        var lastPerSlot = connections.GroupBy(c => c.Slot).Select(g => g.MaxBy(c => c.Attempt)!).ToList();
        return new BowireHoldStats
        {
            Slots = slots,
            Connections = connections,
            Survival = slots > 0 ? (double)firsts.Count(c => c.End == BowireConnectionEnd.ClosedByUs) / slots : 0,
            UpAtEnd = lastPerSlot.Count(c => c.End == BowireConnectionEnd.ClosedByUs),
            Reconnects = connections.Count(c => c.Attempt > 0),
            Dropped = connections.Count(c => c.End != BowireConnectionEnd.ClosedByUs),
            Quiet = connections.Count(c => c.Quiet),
            Ends = Enum.GetValues<BowireConnectionEnd>().ToDictionary(e => e, e => connections.Count(c => c.End == e)),
            Lifetimes = BowireBenchmarkStats.From(connections.Select(c => c.LifetimeMs), 0, 0),
            Gaps = BowireBenchmarkStats.From(connections.SelectMany(c => c.GapsMs), 0, 0),
            FirstChunk = BowireBenchmarkStats.From(connections.Where(c => c.FirstChunkMs is not null).Select(c => c.FirstChunkMs!.Value), 0, 0),
        };
    }

    /// <summary>
    /// Read one metric. Lifetimes are seconds (a hold is measured in
    /// minutes); gaps and first chunks are milliseconds, like every latency.
    /// A metric a hold has no value for is <see cref="double.NaN"/>, which
    /// breaches its budget.
    /// </summary>
    public double Value(BowireBenchmarkMetric metric) => metric switch
    {
        BowireBenchmarkMetric.Survival => Survival,
        BowireBenchmarkMetric.Reconnects => Reconnects,
        BowireBenchmarkMetric.Dropped => Dropped,
        BowireBenchmarkMetric.Quiet => Quiet,
        BowireBenchmarkMetric.LifetimeMin => Seconds(Lifetimes, Lifetimes.Min),
        BowireBenchmarkMetric.LifetimeP50 => Seconds(Lifetimes, Lifetimes.P50),
        BowireBenchmarkMetric.LifetimeP95 => Seconds(Lifetimes, Lifetimes.P95),
        BowireBenchmarkMetric.GapP50 => Present(Gaps, Gaps.P50),
        BowireBenchmarkMetric.GapP95 => Present(Gaps, Gaps.P95),
        BowireBenchmarkMetric.GapMax => Present(Gaps, Gaps.Max),
        BowireBenchmarkMetric.TtfcP50 => Present(FirstChunk, FirstChunk.P50),
        BowireBenchmarkMetric.TtfcP90 => Present(FirstChunk, FirstChunk.P90),
        BowireBenchmarkMetric.TtfcP95 => Present(FirstChunk, FirstChunk.P95),
        BowireBenchmarkMetric.TtfcP99 => Present(FirstChunk, FirstChunk.P99),
        BowireBenchmarkMetric.TtfcAvg => Present(FirstChunk, FirstChunk.Avg),
        BowireBenchmarkMetric.TtfcMin => Present(FirstChunk, FirstChunk.Min),
        BowireBenchmarkMetric.TtfcMax => Present(FirstChunk, FirstChunk.Max),
        _ => double.NaN,
    };

    private static double Seconds(BowireBenchmarkStats s, double ms) => s.Count > 0 ? ms / 1000 : double.NaN;

    private static double Present(BowireBenchmarkStats s, double v) => s.Count > 0 ? v : double.NaN;
}

/// <summary>
/// #624 — opens connections and watches them instead of counting
/// completions: N held at once for a duration, each reported by how long it
/// stayed up, what arrived on it and how it ended. The loop differs in kind
/// from <see cref="BowireBenchmarkRunner"/>'s "call, time, repeat": it is
/// "open, hold, observe", and it ends on a clock.
/// <para>
/// It measures what arrives at Bowire's end of the connection, which is
/// enough to compare two configurations (#622) and no more: it does not
/// judge an intermediary it cannot see.
/// </para>
/// </summary>
public static class BowireConnectionHoldRunner
{
    /// <summary>Hold <paramref name="request"/>'s connections for its duration.</summary>
    public static async Task<BowireHoldStats> RunAsync(IBowireProtocol protocol, BowireHoldRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        ArgumentNullException.ThrowIfNull(request);
        var slots = Math.Max(1, request.Connections);
        var channel = request.Channel
            ?? await IsChannelAsync(protocol, request, ct).ConfigureAwait(false)
            ?? await OffersChannelAsync(protocol, request, ct).ConfigureAwait(false);

        var clock = Stopwatch.StartNew();
        using var hold = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hold.CancelAfter(request.Duration);

        var perSlot = await Task.WhenAll(Enumerable.Range(1, slots).Select(slot => Task.Run(async () =>
        {
            var held = new List<BowireHeldConnection>();
            for (var attempt = 0; ; attempt++)
            {
                var connection = await HoldOneAsync(protocol, request, channel, slot, attempt, clock, hold.Token, ct).ConfigureAwait(false);
                held.Add(connection);
                if (!request.Reconnect || connection.End == BowireConnectionEnd.ClosedByUs
                    || hold.IsCancellationRequested || attempt >= request.MaxReconnects)
                {
                    return held;
                }
            }
        }, ct))).ConfigureAwait(false);

        var stats = BowireHoldStats.From(slots, [.. perSlot.SelectMany(c => c).OrderBy(c => c.OpenedAtMs)]);
        stats.Channel = channel;
        return stats;
    }

    /// <summary>
    /// Whether the method is held as a channel, as discovery describes it:
    /// streaming from the client side (a WebSocket, a duplex call) is a
    /// channel. Null when discovery does not list the method.
    /// </summary>
    public static async Task<bool?> IsChannelAsync(IBowireProtocol protocol, BowireHoldRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            var services = await protocol.DiscoverAsync(request.ServerUrl, true, ct).ConfigureAwait(false);
            var method = services.FirstOrDefault(s => s.Name == request.Service)?.Methods.FirstOrDefault(m => m.Name == request.Method);
            return method?.ClientStreaming;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Whether the plugin opens a channel for the method at all: SSE answers
    // with none, a WebSocket with one. The probe is closed at once.
    private static async Task<bool> OffersChannelAsync(IBowireProtocol protocol, BowireHoldRequest request, CancellationToken ct)
    {
        try
        {
            var metadata = request.Metadata is null ? null : new Dictionary<string, string>(request.Metadata, StringComparer.Ordinal);
            // #1168 — still calls the plugin directly, without the invocation pipeline's target policy, trace stamp and errors.
            var probe = await protocol.OpenChannelAsync(request.ServerUrl, request.Service, request.Method, false, metadata, ct).ConfigureAwait(false);
            if (probe is null) return false;
            try { await probe.CloseAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { /* a probe; whether it closes cleanly does not matter */ }
            await probe.DisposeAsync().ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task<BowireHeldConnection> HoldOneAsync(
        IBowireProtocol protocol, BowireHoldRequest request, bool channel, int slot, int attempt,
        Stopwatch clock, CancellationToken holdToken, CancellationToken ct)
    {
        var opened = clock.Elapsed.TotalMilliseconds;
        var chunkTimes = new List<double>();
        var end = BowireConnectionEnd.ClosedByPeer;
        string? error = null;

        // The connection's own token: the hold's, plus the first-chunk
        // timeout until a first chunk arrives.
        using var life = CancellationTokenSource.CreateLinkedTokenSource(holdToken);
        if (request.FirstChunkTimeout is { } timeout) life.CancelAfter(timeout);

        IBowireChannel? open = null;
        try
        {
            var metadata = request.Metadata is null ? null : new Dictionary<string, string>(request.Metadata, StringComparer.Ordinal);
            IAsyncEnumerable<string> stream;
            if (channel)
            {
                open = await protocol.OpenChannelAsync(request.ServerUrl, request.Service, request.Method, false, metadata, life.Token).ConfigureAwait(false);
                if (open is null) throw new InvalidOperationException($"the {protocol.Name} plugin opened no channel for {request.Service}/{request.Method}");
                if (request.Body is not null) await open.SendAsync(request.Body, life.Token).ConfigureAwait(false);
                stream = open.ReadResponsesAsync(life.Token);
            }
            else
            {
                stream = protocol.InvokeStreamAsync(request.ServerUrl, request.Service, request.Method,
                    request.Body is null ? [] : [request.Body], false, metadata, life.Token);
            }

            await foreach (var _ in stream.WithCancellation(life.Token).ConfigureAwait(false))
            {
                // A chunk that arrives after the hold or the first-chunk
                // timeout ended the connection is not counted on it.
                if (life.IsCancellationRequested) break;
                if (chunkTimes.Count == 0 && request.FirstChunkTimeout is not null) life.CancelAfter(Timeout.InfiniteTimeSpan);
                chunkTimes.Add(clock.Elapsed.TotalMilliseconds);
            }
            // A plugin that ends its stream when cancelled, rather than
            // throwing, was still closed by us, or timed out.
            end = holdToken.IsCancellationRequested ? BowireConnectionEnd.ClosedByUs
                : life.IsCancellationRequested ? BowireConnectionEnd.Timeout
                : BowireConnectionEnd.ClosedByPeer;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (holdToken.IsCancellationRequested)
        {
            end = BowireConnectionEnd.ClosedByUs;
        }
        catch (OperationCanceledException) when (life.IsCancellationRequested)
        {
            end = BowireConnectionEnd.Timeout;
        }
        catch (Exception ex)
        {
            end = BowireConnectionEnd.Error;
            error = ex.Message;
        }
        finally
        {
            if (open is not null)
            {
                try { await open.CloseAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { /* already gone; how it ended is recorded */ }
                await open.DisposeAsync().ConfigureAwait(false);
            }
        }

        var closed = end == BowireConnectionEnd.ClosedByUs
            ? Math.Max(opened, Math.Min(clock.Elapsed.TotalMilliseconds, request.Duration.TotalMilliseconds))
            : clock.Elapsed.TotalMilliseconds;
        var gaps = new double[Math.Max(0, chunkTimes.Count - 1)];
        for (var i = 1; i < chunkTimes.Count; i++) gaps[i - 1] = chunkTimes[i] - chunkTimes[i - 1];
        var silentFor = closed - (chunkTimes.Count > 0 ? chunkTimes[^1] : opened);
        var quiet = end == BowireConnectionEnd.ClosedByUs && request.QuietAfter > TimeSpan.Zero
            && silentFor >= request.QuietAfter.TotalMilliseconds;
        return new BowireHeldConnection(slot, attempt, opened, closed - opened,
            chunkTimes.Count > 0 ? chunkTimes[0] - opened : null, chunkTimes.Count, gaps, end, error, Math.Max(0, silentFor), quiet);
    }
}
