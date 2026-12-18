// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Kuestenlogik.Bowire.Mcp;

/// <summary>
/// #1232 — the streams an agent follows with <c>bowire.subscribe</c>
/// (<c>follow: true</c>), <c>bowire.subscription.read</c> and
/// <c>bowire.subscription.close</c>. Each subscription stays open on the
/// server and numbers its frames 1, 2, 3, … in the order they arrived; a
/// read returns the frames after a cursor, so an agent pages up to the head
/// and then follows with the same cursor, and sees no frame twice and skips
/// none, unless the buffer let go of it first (<see cref="SubscriptionPage.Missed"/>).
/// </summary>
/// <remarks>
/// A frame is kept up to <see cref="SubscriptionLimits.MaxFrames"/> and
/// <see cref="SubscriptionLimits.MaxAge"/>; a subscription nobody reads for
/// <see cref="SubscriptionLimits.IdleTimeout"/> ends and stops its stream.
/// The store is a singleton in the MCP host, so a subscription outlives the
/// tool call that opened it.
/// </remarks>
public sealed class BowireMcpSubscriptions : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Subscription> _open = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    /// <summary>A store on the system clock.</summary>
    public BowireMcpSubscriptions() : this(TimeProvider.System) { }

    /// <summary>A store on the given clock, for ages and idle ends.</summary>
    public BowireMcpSubscriptions(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
        // A subscription nobody reads ends even when no tool is called.
        _sweep = time.CreateTimer(_ => EndIdle(), null, SweepEvery, SweepEvery);
    }

    private static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(1);
    private readonly ITimer _sweep;

    /// <summary>The subscriptions still open.</summary>
    public int Count
    {
        get
        {
            EndIdle();
            return _open.Count;
        }
    }

    /// <summary>
    /// Opens a subscription on <paramref name="frames"/>, which the store
    /// reads in the background until it ends, fails, or the subscription is
    /// closed.
    /// </summary>
    /// <param name="frames">The stream, started with the token the store hands it.</param>
    /// <param name="limits">How much the subscription keeps, and when it ends idle.</param>
    /// <param name="describe">What the subscription follows, for <c>bowire.subscription.read</c>.</param>
    /// <returns>The subscription's id, or null when <see cref="SubscriptionLimits.MaxOpen"/> are open already.</returns>
    public string? Open(Func<CancellationToken, IAsyncEnumerable<string>> frames, SubscriptionLimits limits, SubscriptionTarget describe)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(describe);
        EndIdle();
        if (_open.Count >= limits.MaxOpen) return null;

        var id = "sub_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var subscription = new Subscription(id, limits, describe, _time);
        _open[id] = subscription;
        subscription.Start(frames);
        return id;
    }

    /// <summary>
    /// The frames after <paramref name="cursor"/>, at most
    /// <paramref name="pageSize"/>; when none is there yet and
    /// <paramref name="wait"/> is positive, waits that long for the next one.
    /// </summary>
    /// <returns>The page, or null for an id that is unknown or already ended and read to its end.</returns>
    public async Task<SubscriptionPage?> ReadAsync(string id, long cursor, int pageSize, TimeSpan wait, CancellationToken ct)
    {
        EndIdle();
        if (!_open.TryGetValue(id, out var subscription)) return null;
        var page = await subscription.ReadAsync(cursor, pageSize, wait, ct).ConfigureAwait(false);
        // An ended stream read to its end has nothing more to give: the
        // next read gets the clear "no such subscription" answer.
        if (page.Ended && page.AtHead) await RemoveAsync(id, page.EndReason).ConfigureAwait(false);
        return page;
    }

    /// <summary>Ends a subscription and stops its stream.</summary>
    /// <returns>Whether it was open.</returns>
    public async Task<bool> CloseAsync(string id)
    {
        EndIdle();
        return await RemoveAsync(id, "closed").ConfigureAwait(false);
    }

    /// <summary>Why a subscription the store no longer holds went away, when it ended idle or by a read to its end.</summary>
    public string? WhyGone(string id) => _gone.TryGetValue(id, out var why) ? why : null;

    private readonly ConcurrentDictionary<string, string> _gone = new(StringComparer.Ordinal);

    private async Task<bool> RemoveAsync(string id, string? why = null)
    {
        if (!_open.TryRemove(id, out var subscription)) return false;
        if (why is not null)
        {
            // Keep the last few reasons only: they explain an id an agent still holds.
            if (_gone.Count >= 256) _gone.Clear();
            _gone[id] = why;
        }
        await subscription.DisposeAsync().ConfigureAwait(false);
        return true;
    }

    private void EndIdle()
    {
        var now = _time.GetUtcNow();
        foreach (var (id, subscription) in _open)
        {
            if (!subscription.IdleSince(now)) continue;
            _ = RemoveAsync(id, $"ended after {subscription.Limits.IdleTimeout.TotalSeconds:0.###} s without a read");
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _sweep.DisposeAsync().ConfigureAwait(false);
        foreach (var id in _open.Keys) await RemoveAsync(id).ConfigureAwait(false);
    }

    private sealed class Subscription(string id, SubscriptionLimits limits, SubscriptionTarget target, TimeProvider time) : IAsyncDisposable
    {
        private readonly Lock _gate = new();
        private readonly LinkedList<(long Seq, DateTimeOffset At, string Data)> _frames = new();
        private readonly CancellationTokenSource _stop = new();
        private TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task _pump = Task.CompletedTask;
        private long _last;
        private string? _ended;
        private DateTimeOffset _touched = time.GetUtcNow();
        private int _reading;

        public SubscriptionLimits Limits => limits;

        public void Start(Func<CancellationToken, IAsyncEnumerable<string>> frames)
            => _pump = Task.Run(() => PumpAsync(frames));

        private async Task PumpAsync(Func<CancellationToken, IAsyncEnumerable<string>> frames)
        {
            string reason = "the stream ended";
            try
            {
                await foreach (var frame in frames(_stop.Token).WithCancellation(_stop.Token).ConfigureAwait(false))
                {
                    lock (_gate)
                    {
                        _frames.AddLast((++_last, time.GetUtcNow(), frame));
                        while (_frames.Count > limits.MaxFrames) _frames.RemoveFirst();
                        Signal();
                    }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { reason = "closed"; }
#pragma warning disable CA1031 // A failing stream ends the subscription with its message; see docs/protocols/mcp.md#following-a-stream.
            catch (Exception ex) { reason = "the stream failed: " + ex.Message; }
#pragma warning restore CA1031
            lock (_gate)
            {
                _ended = reason;
                Signal();
            }
        }

        // Under _gate: wake the readers waiting for the next frame.
        private void Signal()
        {
            _arrived.TrySetResult();
            _arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public bool IdleSince(DateTimeOffset now)
        {
            lock (_gate) return Volatile.Read(ref _reading) == 0 && now - _touched >= limits.IdleTimeout;
        }

        public async Task<SubscriptionPage> ReadAsync(long cursor, int pageSize, TimeSpan wait, CancellationToken ct)
        {
            Interlocked.Increment(ref _reading);
            try
            {
                Task arrived;
                lock (_gate)
                {
                    _touched = time.GetUtcNow();
                    Prune();
                    if (_last > cursor || _ended is not null || wait <= TimeSpan.Zero) return Page(cursor, pageSize);
                    arrived = _arrived.Task;
                }

                try { await arrived.WaitAsync(wait, time, ct).ConfigureAwait(false); }
                catch (TimeoutException) { /* the wait passed without a frame */ }

                lock (_gate)
                {
                    _touched = time.GetUtcNow();
                    Prune();
                    return Page(cursor, pageSize);
                }
            }
            finally { Interlocked.Decrement(ref _reading); }
        }

        // Under _gate: let go of the frames older than MaxAge.
        private void Prune()
        {
            var oldest = time.GetUtcNow() - limits.MaxAge;
            while (_frames.First is { } first && first.Value.At < oldest) _frames.RemoveFirst();
        }

        // Under _gate.
        private SubscriptionPage Page(long cursor, int pageSize)
        {
            var from = Math.Max(cursor, 0);
            var first = _frames.First?.Value.Seq ?? _last + 1;
            var missed = Math.Max(0, first - from - 1);
            var page = new List<SubscriptionFrame>(Math.Min(pageSize, _frames.Count));
            foreach (var (seq, at, data) in _frames)
            {
                if (seq <= from) continue;
                if (page.Count >= pageSize) break;
                page.Add(new SubscriptionFrame(seq, at, data));
            }
            var next = page.Count > 0 ? page[^1].Seq : Math.Max(from, first - 1);
            return new SubscriptionPage(id, target, page, next, AtHead: next >= _last, missed, _ended is not null, _ended);
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            try { await _pump.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* closed */ }
            _stop.Dispose();
        }
    }
}

/// <summary>#1232 — how much a subscription keeps and when it ends unread.</summary>
/// <param name="MaxFrames">Frames kept; the oldest go first.</param>
/// <param name="MaxAge">How long a frame is kept.</param>
/// <param name="IdleTimeout">A subscription nobody reads for this long ends.</param>
/// <param name="MaxOpen">Subscriptions open at once.</param>
public sealed record SubscriptionLimits(int MaxFrames, TimeSpan MaxAge, TimeSpan IdleTimeout, int MaxOpen);

/// <summary>#1232 — what a subscription follows.</summary>
public sealed record SubscriptionTarget(string Url, string Protocol, string Service, string Method);

/// <summary>#1232 — one frame of a subscription, with its number.</summary>
public sealed record SubscriptionFrame(long Seq, DateTimeOffset ReceivedAt, string Data);

/// <summary>#1232 — one read of a subscription.</summary>
/// <param name="Id">The subscription.</param>
/// <param name="Target">What it follows.</param>
/// <param name="Frames">The frames after the cursor, oldest first.</param>
/// <param name="Cursor">The cursor for the next read: the last frame's number.</param>
/// <param name="AtHead">No frame came after <paramref name="Cursor"/> yet.</param>
/// <param name="Missed">Frames after the old cursor the buffer let go of before this read.</param>
/// <param name="Ended">The stream has ended; reads give what is left, then the subscription is gone.</param>
/// <param name="EndReason">Why it ended.</param>
public sealed record SubscriptionPage(
    string Id, SubscriptionTarget Target, IReadOnlyList<SubscriptionFrame> Frames,
    long Cursor, bool AtHead, long Missed, bool Ended, string? EndReason);
