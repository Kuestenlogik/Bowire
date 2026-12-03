// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Semantics.Extensions;
using Kuestenlogik.Bowire.Tracing;

namespace Kuestenlogik.Bowire.Semantics.Detectors;

/// <summary>
/// Detects the trace context of a frame (#1052): a string field named
/// <c>traceparent</c> (any case, <c>trace_parent</c> and <c>trace-parent</c>
/// too) whose value is a valid W3C <c>traceparent</c>. The name alone is not
/// enough; a field of that name holding anything else stays untagged.
/// </summary>
[BowireExtension]
public sealed class TraceParentDetector : IBowireFieldDetector
{
    /// <inheritdoc />
    public string Id => "kuestenlogik.trace-parent";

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
                    if (prop.Value.ValueKind != JsonValueKind.String) continue;
                    if (!IsTraceParentName(prop.Name)) continue;
                    if (!BowireTraceContext.TryParse(prop.Value.GetString(), out _, out _)) continue;
                    results.Add(new DetectionResult(
                        new AnnotationKey(service, method, messageType, path + "." + prop.Name),
                        BuiltInSemanticTags.TraceParent));
                }
            },
            onLeaf: (_, _, _) => { });

        return results;
    }

    private static bool IsTraceParentName(string name) =>
        name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal)
            .Equals(BowireTraceContext.HeaderName, StringComparison.OrdinalIgnoreCase);
}
