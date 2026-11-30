// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Mocking;

namespace Kuestenlogik.Bowire.Mock.State;

/// <summary>
/// Buckets and CRUD routes a schema makes obvious (#1098). A schema mock's
/// recording carries every operation with its path template and a response
/// synthesised from the schema; where a collection path answers a list and
/// an item path under it, with one id parameter, answers a record of the
/// same shape, that pair is a resource: a bucket seeded with records of the
/// item's shape, and a CRUD route over it.
/// </summary>
/// <remarks>
/// Reading the recording rather than the OpenAPI document keeps this in the
/// mock, independent of which OpenAPI library a host brings. A collection
/// path with a parameter in it (<c>/owners/{ownerId}/pets</c>) is not taken:
/// a CRUD route answers one literal path.
/// </remarks>
public static class MockBucketDerivation
{
    /// <summary>How many records a derived bucket starts with.</summary>
    public const int SeedRecords = 3;

    /// <summary>The buckets and routes the recording's resources make obvious, in path order.</summary>
    public static MockConfiguration Derive(IEnumerable<BowireRecordingStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var gets = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            if (!string.Equals(step.Protocol, "rest", StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.Equals(step.HttpVerb, "GET", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrEmpty(step.HttpPath) || gets.ContainsKey(step.HttpPath)) continue;
            gets[step.HttpPath] = ParseOrNull(step.Response);
        }

        var config = new MockConfiguration();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (collection, listed) in gets.OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            if (collection.Contains('{', StringComparison.Ordinal) || listed is not JsonArray list) continue;
            var item = gets.FirstOrDefault(g => IsItemPathOf(g.Key, collection, out _));
            if (item.Key is null || item.Value is not JsonObject record) continue;
            if (!SameShape(list, record)) continue;
            IsItemPathOf(item.Key, collection, out var parameter);

            var idProperty = record.ContainsKey(parameter) ? parameter : record.ContainsKey("id") ? "id" : parameter;
            var name = UniqueName(collection, names);
            config.Buckets.Add(new MockDataBucket
            {
                Name = name,
                IdProperty = idProperty,
                Data = JsonSerializer.SerializeToElement(Seed(record, idProperty)),
            });
            config.CrudRoutes.Add(new MockCrudRoute { Path = collection, Bucket = name });
        }
        return config;
    }

    /// <summary>
    /// The configuration a mock runs with when it also derives buckets: the
    /// operator's own buckets and routes as they are, and a derived one only
    /// where its name and its path are both still free.
    /// </summary>
    public static MockConfiguration Merge(MockConfiguration? own, MockConfiguration derived)
    {
        ArgumentNullException.ThrowIfNull(derived);
        var merged = own is null ? new MockConfiguration() : MockConfiguration.Parse(own.ToJson());
        var takenNames = merged.Buckets.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        var takenPaths = merged.CrudRoutes.Select(r => Normalise(r.Path)).ToHashSet(StringComparer.Ordinal);
        foreach (var route in derived.CrudRoutes)
        {
            var bucket = derived.Buckets.First(b => b.Name == route.Bucket);
            if (takenNames.Contains(bucket.Name) || takenPaths.Contains(Normalise(route.Path))) continue;
            merged.Buckets.Add(bucket);
            merged.CrudRoutes.Add(route);
            takenNames.Add(bucket.Name);
            takenPaths.Add(Normalise(route.Path));
        }
        return merged;
    }

    private static string Normalise(string? path)
    {
        var p = (path ?? "").Trim();
        if (!p.StartsWith('/')) p = "/" + p;
        return p.Length > 1 ? p.TrimEnd('/') : p;
    }

    private static JsonNode? ParseOrNull(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    // /pets/{petId} is an item path of /pets; /pets/{petId}/tags is not.
    private static bool IsItemPathOf(string path, string collection, out string parameter)
    {
        parameter = "";
        var prefix = collection.TrimEnd('/') + "/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var rest = path[prefix.Length..];
        if (rest.Length < 3 || rest[0] != '{' || rest[^1] != '}' || rest.Contains('/', StringComparison.Ordinal)) return false;
        parameter = rest[1..^1];
        return parameter.Length > 0;
    }

    // The list's records and the item are the same schema when they carry the
    // same fields; an empty sample list says nothing against it.
    private static bool SameShape(JsonArray list, JsonObject record)
    {
        var first = list.FirstOrDefault();
        if (first is null) return list.Count == 0;
        if (first is not JsonObject listed) return false;
        var a = listed.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal);
        var b = record.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal);
        return a.SequenceEqual(b, StringComparer.Ordinal);
    }

    // The last literal segment, as a bucket name: /api/v1/pets → pets.
    private static string UniqueName(string collection, HashSet<string> names)
    {
        var segment = collection.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "items";
        var name = segment;
        for (var n = 2; !names.Add(name); n++) name = segment + "-" + n.ToString(CultureInfo.InvariantCulture);
        return name;
    }

    // Records of the item's shape that differ in their id: numbers 1..n where
    // the sample's id is a number or missing, their text where it is text.
    private static JsonArray Seed(JsonObject sample, string idProperty)
    {
        var textual = sample[idProperty] is JsonValue v && v.GetValueKind() == JsonValueKind.String;
        var records = new JsonArray();
        for (var i = 1; i <= SeedRecords; i++)
        {
            var record = (JsonObject)sample.DeepClone();
            record[idProperty] = textual
                ? JsonValue.Create(i.ToString(CultureInfo.InvariantCulture))
                : JsonValue.Create(i);
            records.Add(record);
        }
        return records;
    }
}
