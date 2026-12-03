// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Semantics;
using Kuestenlogik.Bowire.Semantics.Detectors;

namespace Kuestenlogik.Bowire.Tests.Semantics.Detectors;

/// <summary>The trace context a frame carries (#1052).</summary>
public sealed class TraceParentDetectorTests
{
    private static readonly TraceParentDetector s_detector = new();

    private static Dictionary<string, string> Detect(string json)
    {
        var ctx = new DetectionContext("svc", "m", AnnotationKey.Wildcard, JsonDocument.Parse(json).RootElement);
        return s_detector.Detect(in ctx).ToDictionary(r => r.Key.JsonPath, r => r.Semantic.Kind, StringComparer.Ordinal);
    }

    [Fact]
    public void A_Valid_Traceparent_Field_Is_Tagged_At_The_Top_Or_Nested()
    {
        var found = Detect("""
            { "topic": "orders/created", "traceparent": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
              "headers": { "Trace-Parent": "00-4BF92F3577B34DA6A3CE929D0E0E4736-00f067aa0ba902b7-01" } }
            """);

        Assert.Equal(new Dictionary<string, string>
        {
            ["$.traceparent"] = "trace.parent",
            ["$.headers.Trace-Parent"] = "trace.parent",
        }, found);
    }

    [Theory]
    [InlineData("""{ "traceparent": "not a trace" }""")]
    [InlineData("""{ "traceparent": "00-00000000000000000000000000000000-00f067aa0ba902b7-01" }""")]
    [InlineData("""{ "traceparent": 42 }""")]
    [InlineData("""{ "parent": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01" }""")]
    public void Anything_Else_Stays_Untagged(string json) => Assert.Empty(Detect(json));
}
