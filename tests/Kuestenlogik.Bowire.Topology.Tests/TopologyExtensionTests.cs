// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Semantics;
using Kuestenlogik.Bowire.Semantics.Extensions;

namespace Kuestenlogik.Bowire.Topology.Tests;

/// <summary>
/// The topology view's descriptor (#1049): its id and kind are what the
/// workbench routes by, and its bundle and styles must be in the assembly
/// the asset endpoint reads from.
/// </summary>
public sealed class TopologyExtensionTests
{
    [Fact]
    public void It_Is_A_Viewer_For_The_Kind_The_Core_Names()
    {
        var ext = new TopologyExtension();

        Assert.Equal("kuestenlogik.topology", ext.Id);
        Assert.Equal("1.x", ext.BowireApiRange);
        Assert.Equal([BuiltInSemanticTags.TopologyGraph.Kind], ext.Kinds);
        Assert.Equal(ExtensionCapabilities.Viewer, ext.Capabilities);
    }

    [Theory]
    [InlineData("wwwroot/js/topology.js", "kuestenlogik.topology")]
    [InlineData("wwwroot/css/topology.css", ".bowire-topo")]
    public void The_Bundle_And_Styles_Ship_In_The_Assembly(string resource, string expected)
    {
        var ext = new TopologyExtension();

        using var stream = EmbeddedExtensionAsset.OpenRead(typeof(TopologyExtension).Assembly, ext, resource);

        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        Assert.Contains(expected, reader.ReadToEnd(), StringComparison.Ordinal);
    }
}
