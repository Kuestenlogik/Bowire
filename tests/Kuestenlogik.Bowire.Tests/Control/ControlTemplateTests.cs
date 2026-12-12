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

    // #1205: a path goes through list entries, as a feed's value path does.
    [Fact]
    public void Fill_APathThroughListEntries_PutsTheValueThere_AndKeepsTheOtherEntries()
    {
        var json = ControlTemplate.Fill(
            """{"AxisRotations":[{"AxisId":"Yaw","Angle":[0]},{"AxisId":"Pitch","Angle":[5,6]}]}""", "AxisRotations[1].Angle[0]", -30);

        var node = JsonNode.Parse(json)!;
        Assert.Equal(-30, node["AxisRotations"]![1]!["Angle"]![0]!.GetValue<double>());
        Assert.Equal(6, node["AxisRotations"]![1]!["Angle"]![1]!.GetValue<double>());
        Assert.Equal(0, node["AxisRotations"]![0]!["Angle"]![0]!.GetValue<double>());
        Assert.Equal("Yaw", node["AxisRotations"]![0]!["AxisId"]!.GetValue<string>());
    }

    [Fact]
    public void Fill_AListIndexTheTemplateDoesNotHave_IsInvalidInputNamingThePath()
    {
        var ex = Assert.Throws<BowireInvocationException>(
            () => ControlTemplate.Fill("""{"AxisRotations":[{"Angle":[0]}]}""", "AxisRotations[1].Angle[0]", 1));

        Assert.Equal(BowireInvocationFailure.InvalidInput, ex.Failure);
        Assert.Contains("AxisRotations[1].Angle[0]", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_ThroughAListEntry_ReturnsTheValueThere()
    {
        Assert.Equal("Pitch", ControlTemplate.Read("""{"AxisRotations":[{"AxisId":"Yaw"},{"AxisId":"Pitch"}]}""", "AxisRotations[1].AxisId"));
    }

    [Fact]
    public void Read_ReturnsTheValueAtThePath()
    {
        Assert.Equal("3", ControlTemplate.Read("""{"Axis":{"KeyAxisIndex":3}}""", "Axis.KeyAxisIndex"));
    }
}
