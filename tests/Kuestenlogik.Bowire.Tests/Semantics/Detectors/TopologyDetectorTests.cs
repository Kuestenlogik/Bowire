// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Semantics;
using Kuestenlogik.Bowire.Semantics.Detectors;

namespace Kuestenlogik.Bowire.Tests.Semantics.Detectors;

/// <summary>A topology a frame carries (#1049).</summary>
public sealed class TopologyDetectorTests
{
    private static readonly TopologyDetector s_detector = new();

    private static Dictionary<string, string> Detect(string json)
    {
        var ctx = new DetectionContext("svc", "m", AnnotationKey.Wildcard, JsonDocument.Parse(json).RootElement);
        return s_detector.Detect(in ctx).ToDictionary(r => r.Key.JsonPath, r => r.Semantic.Kind, StringComparer.Ordinal);
    }

    [Fact]
    public void A_Topology_Field_Is_Tagged_At_The_Top_Or_Nested()
    {
        var found = Detect("""
            { "topology": { "nodes": [ { "id": "a" }, { "id": "b", "status": "down" } ], "edges": [ { "from": "a", "to": "b" } ] },
              "cluster": { "Topology": { "nodes": [] } } }
            """);

        Assert.Equal(new Dictionary<string, string>
        {
            ["$.topology"] = "topology.graph",
            ["$.cluster.Topology"] = "topology.graph",
        }, found);
    }

    [Theory]
    [InlineData("""{ "topology": "mesh" }""")]
    [InlineData("""{ "topology": { "edges": [] } }""")]
    [InlineData("""{ "topology": { "nodes": [ { "name": "a" } ] } }""")]
    [InlineData("""{ "topology": { "nodes": [ "a", "b" ] } }""")]
    [InlineData("""{ "graph": { "nodes": [ { "id": "a" } ] } }""")]
    public void Anything_Else_Stays_Untagged(string json) => Assert.Empty(Detect(json));
}
