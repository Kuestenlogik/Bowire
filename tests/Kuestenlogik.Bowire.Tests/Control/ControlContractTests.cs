// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Semantics;

namespace Kuestenlogik.Bowire.Tests.Control;

public sealed class ControlContractTests
{
    [Fact]
    public void BuiltInSemanticTags_KnowControlAxisAndButton()
    {
        Assert.Equal("control.axis", BuiltInSemanticTags.ControlAxis.Kind);
        Assert.Equal("control.button", BuiltInSemanticTags.ControlButton.Kind);
    }

    [Fact]
    public void BowireControlBinding_RoundTripsThroughJson()
    {
        var binding = new BowireControlBinding(
            Id: "throttle", Input: "stick.y", Service: "HidJoystick", Method: "ReportAxis",
            Template: """{"Axis":{"KeyAxisIndex":1,"Value":0}}""", ValuePath: "Axis.Value",
            Min: -1, Max: 1, Neutral: 0, DeadMan: true, TargetKeyPath: "Axis.KeyAxisIndex");
        var preset = new BowireControlPreset("drone", "Drone", [binding], []);

        var json = JsonSerializer.Serialize(preset, JsonSerializerOptions.Web);
        var back = JsonSerializer.Deserialize<BowireControlPreset>(json, JsonSerializerOptions.Web)!;

        Assert.Equal(preset.Id, back.Id);
        Assert.Equal(preset.DisplayName, back.DisplayName);
        Assert.Equal(binding, Assert.Single(back.Bindings));
    }
}
