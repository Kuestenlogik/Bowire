// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Tracing;

/// <summary>
/// #1052 — one thing Bowire saw belong to a trace: a call it made, a frame a
/// stream delivered, or a span an OTLP exporter sent it.
/// </summary>
/// <param name="Sequence">Position in the log, monotonic: the page cursor.</param>
/// <param name="TraceId">The W3C trace id, 32 lower-case hex digits.</param>
/// <param name="SpanId">The span id, when the source names one.</param>
/// <param name="ParentSpanId">The parent span id, for an OTLP span.</param>
/// <param name="Kind"><c>call</c>, <c>frame</c> or <c>span</c>.</param>
/// <param name="Protocol">The plugin id (<c>grpc</c>, <c>mqtt</c>), or <c>otlp</c> for a span.</param>
/// <param name="Service">The service, or for a span the emitting service's name.</param>
/// <param name="Method">The method or topic, or for a span its name.</param>
/// <param name="ServerUrl">Where a call went.</param>
/// <param name="StartedAtMs">Unix milliseconds.</param>
/// <param name="DurationMs">How long a call or span took; null for a frame.</param>
/// <param name="Status">A call's status, a span's status code.</param>
/// <param name="Body">The response or the frame, as text; null for a span.</param>
public sealed record BowireTraceEntry(
    long Sequence,
    string TraceId,
    string? SpanId,
    string? ParentSpanId,
    string Kind,
    string Protocol,
    string Service,
    string Method,
    string? ServerUrl,
    long StartedAtMs,
    long? DurationMs,
    string? Status,
    string? Body);

/// <summary>A page of a trace's entries and the cursor to the next.</summary>
public sealed record BowireTracePage(IReadOnlyList<BowireTraceEntry> Entries, string? NextPageToken);

/// <summary>
/// #1052 — what this Bowire saw of each trace, kept in memory: the calls it
/// made with their trace context, the frames that carried one, and the OTLP
/// spans it received. A bounded ring — the oldest entries go first — whose
/// size is <c>Bowire:Traces:Capacity</c>. Reading pages by sequence number,
/// so an entry added while a client pages is neither seen twice nor skipped.
/// </summary>
public sealed class BowireTraceLog
{
    /// <summary>The default for <c>Bowire:Traces:Capacity</c>.</summary>
    public const int DefaultCapacity = 5000;

    private readonly object _gate = new();
    private readonly LinkedList<BowireTraceEntry> _entries = new();
    private readonly int _capacity;
    private long _sequence;

    private static readonly Lazy<BowireTraceLog> s_shared = new(() => new BowireTraceLog());

    /// <summary>
    /// The host's log: the one <c>AddBowire</c> registered (sized by
    /// <c>Bowire:Traces:Capacity</c>), or for a host that only maps the
    /// endpoints, one shared by the process.
    /// </summary>
    public static BowireTraceLog For(IServiceProvider? services) =>
        services?.GetService(typeof(BowireTraceLog)) as BowireTraceLog ?? s_shared.Value;

    /// <summary>A log that keeps at most <paramref name="capacity"/> entries.</summary>
    public BowireTraceLog(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(1, capacity);
    }

    /// <summary>
    /// Add an entry (its <see cref="BowireTraceEntry.Sequence"/> is assigned
    /// here) and return it.
    /// </summary>
    public BowireTraceEntry Add(BowireTraceEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        BowireTraceEntry added;
        lock (_gate)
        {
            added = entry with { Sequence = ++_sequence, TraceId = BowireTraceContext.NormalizeId(entry.TraceId) };
            _entries.AddLast(added);
            while (_entries.Count > _capacity) _entries.RemoveFirst();
        }
        return added;
    }

    /// <summary>
    /// The entries of <paramref name="traceId"/> after <paramref name="pageToken"/>
    /// (a sequence number from an earlier page; null from the start), at most
    /// <paramref name="pageSize"/> of them, in the order they were added.
    /// </summary>
    public BowireTracePage Page(string traceId, int pageSize, string? pageToken)
    {
        ArgumentNullException.ThrowIfNull(traceId);
        var after = long.TryParse(pageToken, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var token) ? token : 0;
        var size = Math.Clamp(pageSize, 1, 1000);
        var id = BowireTraceContext.NormalizeId(traceId);
        var page = new List<BowireTraceEntry>(size);
        var more = false;
        lock (_gate)
        {
            foreach (var entry in _entries)
            {
                if (entry.Sequence <= after || entry.TraceId != id) continue;
                if (page.Count == size)
                {
                    more = true;
                    break;
                }
                page.Add(entry);
            }
        }
        return new BowireTracePage(page,
            more ? page[^1].Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    /// <summary>Every entry of <paramref name="traceId"/> the log still holds.</summary>
    public IReadOnlyList<BowireTraceEntry> All(string traceId)
    {
        var all = new List<BowireTraceEntry>();
        string? token = null;
        do
        {
            var page = Page(traceId, 1000, token);
            all.AddRange(page.Entries);
            token = page.NextPageToken;
        }
        while (token is not null);
        return all;
    }
}
