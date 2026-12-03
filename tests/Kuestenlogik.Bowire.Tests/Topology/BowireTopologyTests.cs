// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Semantics;
using Kuestenlogik.Bowire.Semantics.Detectors;
using Kuestenlogik.Bowire.Topology;

namespace Kuestenlogik.Bowire.Tests.Topology;

/// <summary>
/// #1049 — the topology contract: the frame a plugin writes with it is the
/// shape the view reads and the detector recognises.
/// </summary>
public sealed class BowireTopologyTests
{
    private static readonly BowireTopology s_cluster = new(
        [
            new BowireTopologyNode("akka.tcp://H@10.0.0.1:4053", "node-1", BowireTopologyStatus.Up, ["seed", "leader"], "v1.4.2",
                [new BowireTopologyAction("Watch events", "Cluster", "Events", "akka", """{"node":"akka.tcp://H@10.0.0.1:4053"}""")]),
            new BowireTopologyNode("akka.tcp://H@10.0.0.2:4053"),
        ],
        [new BowireTopologyEdge("akka.tcp://H@10.0.0.1:4053", "akka.tcp://H@10.0.0.2:4053", BowireTopologyStatus.Unreachable)]);

    [Fact]
    public void A_Topology_Writes_The_Frame_Shape_The_View_Reads()
    {
        using var doc = JsonDocument.Parse(s_cluster.ToJson());
        var topology = doc.RootElement.GetProperty("topology");

        var first = topology.GetProperty("nodes")[0];
        Assert.Equal(("akka.tcp://H@10.0.0.1:4053", "node-1", "up", "v1.4.2"),
            (first.GetProperty("id").GetString(), first.GetProperty("label").GetString(),
             first.GetProperty("status").GetString(), first.GetProperty("detail").GetString()));
        Assert.Equal(["seed", "leader"], first.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));
        var action = first.GetProperty("actions")[0];
        Assert.Equal(("Watch events", "Cluster", "Events", "akka"),
            (action.GetProperty("label").GetString(), action.GetProperty("service").GetString(),
             action.GetProperty("method").GetString(), action.GetProperty("protocol").GetString()));

        // What a plugin leaves out is left out, not written as null.
        var second = topology.GetProperty("nodes")[1];
        Assert.Equal(["id", "status"], second.EnumerateObject().Select(p => p.Name));

        var edge = topology.GetProperty("edges")[0];
        Assert.Equal("unreachable", edge.GetProperty("status").GetString());
    }

    [Fact]
    public void The_Detector_Recognises_What_The_Contract_Writes()
    {
        using var doc = JsonDocument.Parse(s_cluster.ToJson());
        var ctx = new DetectionContext("Cluster", "Topology", AnnotationKey.Wildcard, doc.RootElement);

        var found = Assert.Single(new TopologyDetector().Detect(in ctx));
        Assert.Equal(("$.topology", "topology.graph"), (found.Key.JsonPath, found.Semantic.Kind));
    }
}
