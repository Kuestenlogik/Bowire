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

    /// <summary>
    /// #1193 gave a feed three more fields. A plugin built against 2.15 calls the
    /// ten-field constructor; without it the host refuses to start with a
    /// MissingMethodException when the plugin binds its presets.
    /// </summary>
    [Fact]
    public void BowireControlFeed_KeepsTheConstructorPluginsBuiltAgainst215Call()
    {
        Type[] signature = [typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string),
            typeof(double), typeof(double), typeof(string), typeof(string)];

        var ctor = typeof(BowireControlFeed).GetConstructor(signature);

        Assert.NotNull(ctor);
        var feed = (BowireControlFeed)ctor.Invoke(["f", "alt", "CoordinateFrame", "ReportPositions", "{}", "Altitude", 0.0, 100.0, "m", null]);
        Assert.Equal("m", feed.Unit);
        Assert.Null(feed.Derive);
    }
}
