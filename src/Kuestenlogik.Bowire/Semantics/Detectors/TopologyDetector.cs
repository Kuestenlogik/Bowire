// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Semantics.Extensions;
using Kuestenlogik.Bowire.Topology;

namespace Kuestenlogik.Bowire.Semantics.Detectors;

/// <summary>
/// Detects a topology (#1049): a field named <c>topology</c> holding an
/// object whose <c>nodes</c> is an array of objects that each carry a
/// string <c>id</c>, the shape <see cref="BowireTopology.ToJson"/> writes.
/// The name alone is not enough.
/// </summary>
[BowireExtension]
public sealed class TopologyDetector : IBowireFieldDetector
{
    /// <inheritdoc />
    public string Id => "kuestenlogik.topology";

    /// <inheritdoc />
    public IEnumerable<DetectionResult> Detect(in DetectionContext ctx)
    {
        var results = new List<DetectionResult>();
        var service = ctx.ServiceId;
        var method = ctx.MethodId;
        var messageType = ctx.MessageType;

        DetectorHelpers.Walk(ctx.Frame,
            onObject: (path, node) =>
            {
                foreach (var prop in node.EnumerateObject())
                {
                    if (!prop.Name.Equals(BowireTopology.FieldName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!IsTopology(prop.Value)) continue;
                    results.Add(new DetectionResult(
                        new AnnotationKey(service, method, messageType, path + "." + prop.Name),
                        BuiltInSemanticTags.TopologyGraph));
                }
            },
            onLeaf: (_, _, _) => { });

        return results;
    }

    private static bool IsTopology(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        if (!value.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array) return false;
        foreach (var node in nodes.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object) return false;
            if (!node.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String) return false;
        }
        return true;
    }
}
