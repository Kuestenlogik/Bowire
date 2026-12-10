// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Invocation;

namespace Kuestenlogik.Bowire.Tests.Control;

public sealed class ControlTemplateTests
{
    [Fact]
    public void Fill_PutsTheValueAtThePath_AndKeepsTheRest()
    {
        var json = ControlTemplate.Fill("""{"Axis":{"KeyAxisIndex":3,"Value":0},"Note":"x"}""", "Axis.Value", -0.5);

        var node = JsonNode.Parse(json)!;
        Assert.Equal(-0.5, node["Axis"]!["Value"]!.GetValue<double>());
        Assert.Equal(3, node["Axis"]!["KeyAxisIndex"]!.GetValue<int>());
        Assert.Equal("x", node["Note"]!.GetValue<string>());
    }

    [Fact]
    public void Fill_APathNotInTheTemplate_IsInvalidInputNamingIt()
    {
        var ex = Assert.Throws<BowireInvocationException>(
            () => ControlTemplate.Fill("""{"Axis":{"Value":0}}""", "Axis.Valeu", 1));

        Assert.Equal(BowireInvocationFailure.InvalidInput, ex.Failure);
        Assert.Contains("Axis.Valeu", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Fill_ATemplateThatIsNotAJsonObject_IsInvalidInput()
    {
        var ex = Assert.Throws<BowireInvocationException>(() => ControlTemplate.Fill("[1]", "Value", 1));
        Assert.Equal(BowireInvocationFailure.InvalidInput, ex.Failure);
    }

    [Fact]
    public void Read_ReturnsTheValueAtThePath()
    {
        Assert.Equal("3", ControlTemplate.Read("""{"Axis":{"KeyAxisIndex":3}}""", "Axis.KeyAxisIndex"));
    }
}
