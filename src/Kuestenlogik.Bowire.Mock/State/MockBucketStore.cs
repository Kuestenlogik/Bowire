// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Mocking;

namespace Kuestenlogik.Bowire.Mock.State;

/// <summary>
/// The data buckets of a running mock (#1096): JSON the mock holds and
/// requests change. Seeded from the configuration when the mock starts; the
/// state lives in memory, so a restart starts from the configuration again.
/// </summary>
/// <remarks>
/// Each bucket has its own lock, held for the whole of one operation, so
/// concurrent requests see every change whole and never half of one.
/// </remarks>
public sealed class MockBucketStore
{
    private readonly Dictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];

    /// <summary>A store with the configuration's buckets at their seed.</summary>
    public MockBucketStore(IEnumerable<MockDataBucket> buckets)
        : this(buckets, carryFrom: null)
    {
    }

    /// <summary>
    /// A store for a configuration applied to a running mock (#1097): a bucket
    /// whose definition (name, seed and id property) is unchanged in
    /// <paramref name="carryFrom"/> keeps the data requests have put in it;
    /// a new or changed bucket starts at its seed.
    /// </summary>
    internal MockBucketStore(IEnumerable<MockDataBucket> buckets, MockBucketStore? carryFrom)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        foreach (var b in buckets)
        {
            if (string.IsNullOrWhiteSpace(b.Name))
                throw new ArgumentException("A bucket needs a name.");
            if (_buckets.ContainsKey(b.Name))
                throw new ArgumentException($"Two buckets are named '{b.Name}'.");
            var bucket = new Bucket(b);
            if (carryFrom is not null && carryFrom._buckets.TryGetValue(b.Name, out var previous) && previous.SameDefinition(bucket))
            {
                lock (previous.Gate) bucket.Content = previous.Content.DeepClone();
            }
            _buckets[b.Name] = bucket;
            _order.Add(b.Name);
        }
    }

    /// <summary>Whether a bucket of that name exists.</summary>
    public bool Contains(string name) => _buckets.ContainsKey(name);

    /// <summary>The bucket's id property; null for an unknown bucket.</summary>
    public string? IdPropertyOf(string name) => _buckets.TryGetValue(name, out var b) ? b.IdProperty : null;

    /// <summary>
    /// Run <paramref name="operation"/> on the bucket's current content under
    /// its lock. The operation may replace the content by returning a new node
    /// through <see cref="BucketAccess.Replace"/>.
    /// </summary>
    internal T With<T>(string name, Func<BucketAccess, T> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (!_buckets.TryGetValue(name, out var bucket))
            throw new KeyNotFoundException($"No bucket named '{name}'.");
        lock (bucket.Gate)
        {
            return operation(new BucketAccess(bucket));
        }
    }

    /// <summary>Put every bucket back to its seed.</summary>
    public void ResetAll()
    {
        foreach (var b in _buckets.Values)
        {
            lock (b.Gate) b.Reset();
        }
    }

    // ---- #1100: the admin view of the buckets ----

    /// <summary>Every bucket with its id property, its shape and how many records it holds now, in configuration order.</summary>
    public IReadOnlyList<MockBucketInfo> Describe() =>
        _order.Select(name =>
        {
            var b = _buckets[name];
            lock (b.Gate)
            {
                return b.Content is JsonArray records
                    ? new MockBucketInfo(name, b.IdProperty, MockBucketInfo.ArrayKind, records.Count)
                    : new MockBucketInfo(name, b.IdProperty, MockBucketInfo.ObjectKind, ((JsonObject)b.Content).Count);
            }
        }).ToArray();

    /// <summary>A copy of the bucket's content as it is now; null for an unknown bucket.</summary>
    public JsonNode? Read(string name)
    {
        if (!_buckets.TryGetValue(name, out var b)) return null;
        lock (b.Gate) return b.Content.DeepClone();
    }

    /// <summary>
    /// Replace the bucket's content, so a test starts from a state it names.
    /// False for an unknown bucket; <see cref="ArgumentException"/> when the
    /// content is not of the bucket's shape (records for a collection, one
    /// object for an object bucket), because its routes answer by that shape.
    /// </summary>
    public bool Write(string name, JsonNode content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!_buckets.TryGetValue(name, out var b)) return false;
        lock (b.Gate)
        {
            if (b.Content is JsonArray)
            {
                if (content is not JsonArray records)
                    throw new ArgumentException($"The bucket '{name}' holds records; send a JSON array.");
                if (records.Any(r => r is not JsonObject))
                    throw new ArgumentException($"The bucket '{name}' holds records; every element must be a JSON object.");
            }
            else if (content is not JsonObject)
            {
                throw new ArgumentException($"The bucket '{name}' is one object; send a JSON object.");
            }
            b.Content = content.DeepClone();
        }
        return true;
    }

    /// <summary>Put one bucket back to its seed. False for an unknown bucket.</summary>
    public bool Reset(string name)
    {
        if (!_buckets.TryGetValue(name, out var b)) return false;
        lock (b.Gate) b.Reset();
        return true;
    }

    internal sealed class Bucket
    {
        private readonly JsonNode _seed;

        public Bucket(MockDataBucket config)
        {
            IdProperty = string.IsNullOrWhiteSpace(config.IdProperty) ? "id" : config.IdProperty;
            _seed = config.Data is { } data && data.ValueKind is JsonValueKind.Array or JsonValueKind.Object
                ? JsonNode.Parse(data.GetRawText())!
                : new JsonArray();
            Content = _seed.DeepClone();
        }

        public object Gate { get; } = new();
        public string IdProperty { get; }
        public JsonNode Content { get; set; }

        public void Reset() => Content = _seed.DeepClone();

        public bool SameDefinition(Bucket other) =>
            string.Equals(IdProperty, other.IdProperty, StringComparison.Ordinal)
            && JsonNode.DeepEquals(_seed, other._seed);
    }

    /// <summary>One operation's view of a bucket, valid only inside <see cref="With{T}"/>.</summary>
    internal sealed class BucketAccess
    {
        private readonly Bucket _bucket;

        public BucketAccess(Bucket bucket) => _bucket = bucket;

        /// <summary>The bucket's content: a <see cref="JsonArray"/> or a <see cref="JsonObject"/>.</summary>
        public JsonNode Content => _bucket.Content;

        /// <summary>The property that identifies a record.</summary>
        public string IdProperty => _bucket.IdProperty;

        /// <summary>Replace the whole content.</summary>
        public void Replace(JsonNode content) => _bucket.Content = content;
    }

    /// <summary>The id of a record as text, or null when it has none; numbers in their invariant form.</summary>
    internal static string? IdText(JsonNode? record, string idProperty)
    {
        if (record is not JsonObject obj || !obj.TryGetPropertyValue(idProperty, out var id) || id is null) return null;
        return id.GetValueKind() switch
        {
            JsonValueKind.String => id.GetValue<string>(),
            JsonValueKind.Number => id.ToJsonString(),
            _ => null,
        };
    }

    /// <summary>
    /// An id for a new record: one more than the largest numeric id where the
    /// records count up, a UUID otherwise.
    /// </summary>
    internal static JsonNode NewId(JsonArray records, string idProperty)
    {
        long? max = null;
        var anyText = false;
        foreach (var r in records)
        {
            if (r is not JsonObject o || !o.TryGetPropertyValue(idProperty, out var id) || id is null) continue;
            if (id.GetValueKind() == JsonValueKind.Number && id.AsValue().TryGetValue<long>(out var n))
                max = max is null ? n : Math.Max(max.Value, n);
            else
                anyText = true;
        }
        if (!anyText && (max is not null || records.Count == 0))
            return JsonValue.Create((max ?? 0) + 1);
        return JsonValue.Create(Guid.NewGuid().ToString("D", CultureInfo.InvariantCulture));
    }
}
