// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Threading.Channels;

namespace Kuestenlogik.Bowire.Protocol.Otlp;

/// <summary>
/// In-memory ring buffer of received OTLP envelopes plus a fan-out
/// publish/subscribe channel.
/// </summary>
/// <remarks>
/// <para>
/// Phase 1 keeps the bound deliberately small (1024 envelopes) — the
/// workbench's channel UX surfaces the latest envelopes and operators
/// who want full retention should point their exporters at a proper
/// collector. Phase 2 may grow the bound + add disk spill, but the
/// passive-listener-for-debugging story stays in-memory.
/// </para>
/// <para>
/// The store is registered as a singleton so every <c>POST /v1/*</c>
/// request and every <see cref="BowireOtlpProtocol"/> subscriber sees
/// the same envelopes. Subscribers receive only envelopes published
/// after they subscribe — late subscribers can call
/// <see cref="Snapshot()"/> first to read what's already in the ring.
/// </para>
/// </remarks>
public sealed class OtlpEnvelopeStore
{
    private readonly object _gate = new();
    private readonly LinkedList<OtlpEnvelope> _ring = new();
    private readonly List<ChannelWriter<OtlpEnvelope>> _subscribers = [];

    /// <summary>Maximum number of envelopes the ring retains.</summary>
    public int Capacity { get; }

    /// <summary>Creates a store that retains the latest 1024 envelopes.</summary>
    public OtlpEnvelopeStore() : this(1024) { }

    private static readonly Lazy<OtlpEnvelopeStore> s_shared = new(() => new OtlpEnvelopeStore());

    /// <summary>
    /// The host's store: the one <c>AddBowireOtlpReceiver</c> registered,
    /// or for a host that loads the plugin without registering it (the
    /// standalone tool), one shared by the receiver and the plugin.
    /// </summary>
    public static OtlpEnvelopeStore For(IServiceProvider? services) =>
        services?.GetService(typeof(OtlpEnvelopeStore)) as OtlpEnvelopeStore ?? s_shared.Value;

    /// <summary>
    /// Creates a store that retains the latest <paramref name="capacity"/>
    /// envelopes; publishing beyond that drops the oldest.
    /// </summary>
    /// <param name="capacity">Maximum number of envelopes kept; at least 1.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is less than 1.</exception>
    public OtlpEnvelopeStore(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
    }

    /// <summary>Total envelopes currently retained in the ring.</summary>
    public int Count
    {
        get { lock (_gate) { return _ring.Count; } }
    }

    /// <summary>
    /// How many subscribers are attached right now.
    /// </summary>
    /// <remarks>
    /// For tests that have to publish <em>after</em> a subscriber is
    /// listening. Attaching happens on the first <c>MoveNextAsync</c> of the
    /// iterator, which a caller cannot otherwise observe, so the test that
    /// needed it slept 50 ms and hoped — and on a loaded runner it lost, the
    /// appends landing before anyone was listening and the subscriber then
    /// waiting out its whole timeout. Waiting on this instead makes the test
    /// wait for the thing it actually depends on.
    /// </remarks>
    internal int SubscriberCount
    {
        get { lock (_gate) { return _subscribers.Count; } }
    }

    /// <summary>Add an envelope to the ring and notify every subscriber.</summary>
    public void Append(OtlpEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        List<ChannelWriter<OtlpEnvelope>>? snapshot = null;
        lock (_gate)
        {
            _ring.AddLast(envelope);
            while (_ring.Count > Capacity)
            {
                _ring.RemoveFirst();
            }
            if (_subscribers.Count > 0)
            {
                snapshot = [.. _subscribers];
            }
        }
        if (snapshot is null) return;
        foreach (var w in snapshot)
        {
            // TryWrite drops on a closed/full writer — Phase 1 prefers
            // dropped notifications over backpressure stalls in the
            // receive path. A slow subscriber doesn't stall the
            // receiver Map'd endpoint.
            w.TryWrite(envelope);
        }
    }

    /// <summary>Returns a snapshot copy of every envelope currently retained.</summary>
    public IReadOnlyList<OtlpEnvelope> Snapshot()
    {
        lock (_gate)
        {
            return [.. _ring];
        }
    }

    /// <summary>Returns the snapshot filtered to a single signal kind.</summary>
    public IReadOnlyList<OtlpEnvelope> Snapshot(OtlpSignalKind kind)
    {
        lock (_gate)
        {
            return _ring.Where(e => e.Kind == kind).ToList();
        }
    }

    /// <summary>Returns the most recently appended envelope of the given kind, or null when none retained.</summary>
    public OtlpEnvelope? Latest(OtlpSignalKind kind)
    {
        lock (_gate)
        {
            for (var node = _ring.Last; node is not null; node = node.Previous)
            {
                if (node.Value.Kind == kind) return node.Value;
            }
            return null;
        }
    }

    /// <summary>
    /// Subscribe to incoming envelopes. The returned reader yields
    /// every envelope published after the subscription begins.
    /// </summary>
    /// <returns>
    /// An <see cref="IAsyncEnumerable{T}"/> the caller awaits across
    /// the lifetime of the subscription. The subscription stays open
    /// until the caller cancels via the supplied token.
    /// </returns>
    public async IAsyncEnumerable<OtlpEnvelope> SubscribeAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var ch = Channel.CreateUnbounded<OtlpEnvelope>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        lock (_gate)
        {
            _subscribers.Add(ch.Writer);
        }
        try
        {
            await foreach (var env in ch.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return env;
            }
        }
        finally
        {
            lock (_gate)
            {
                _subscribers.Remove(ch.Writer);
            }
            ch.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Yield the retained envelopes of one signal kind, then everything
    /// published from that moment on — with no gap between the two.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The obvious composition — call <see cref="Snapshot(OtlpSignalKind)"/>,
    /// then <see cref="SubscribeAsync"/> — has a hole in it. Between the two
    /// calls the subscriber is not yet registered and the ring has already
    /// been copied, so anything appended in that window reaches neither and
    /// is lost outright. The window is small, which is exactly what makes it
    /// nasty: a live OTLP tail silently drops the exporter's first envelopes
    /// only under load, and the test that covered it papered over the race
    /// with a 50 ms sleep until a more contended runner exposed it.
    /// </para>
    /// <para>
    /// Registering the writer and copying the ring under ONE lock closes it:
    /// an <see cref="Append"/> is then either already in the backlog or
    /// delivered to the freshly-registered writer, never neither.
    /// </para>
    /// </remarks>
    public async IAsyncEnumerable<OtlpEnvelope> ReplayAndSubscribeAsync(
        OtlpSignalKind kind,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var ch = Channel.CreateUnbounded<OtlpEnvelope>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

        List<OtlpEnvelope> backlog;
        lock (_gate)
        {
            backlog = _ring.Where(e => e.Kind == kind).ToList();
            _subscribers.Add(ch.Writer);
        }

        try
        {
            foreach (var env in backlog)
            {
                yield return env;
            }

            await foreach (var env in ch.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                // The fan-out is kind-agnostic; filtering here keeps the
                // subscriber list free of per-kind bookkeeping.
                if (env.Kind != kind) continue;
                yield return env;
            }
        }
        finally
        {
            lock (_gate)
            {
                _subscribers.Remove(ch.Writer);
            }
            ch.Writer.TryComplete();
        }
    }

    /// <summary>Reset the ring (test helper). Subscribers stay attached and continue receiving new envelopes.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _ring.Clear();
        }
    }
}
