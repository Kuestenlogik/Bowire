// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.Tests.Control;

/// <summary>
/// #1191: the busy check compares targets, not their spelling. Two sessions
/// on one target must look like one target, whatever URL spelling, key type
/// or (missing) target key their bindings use.
/// </summary>
public sealed class OperateTargetTests
{
    private static BowireControlBinding Axis(string template, string? keyPath = "Axis.KeyAxisIndex") => new(
        "roll", "stick.x", "HidJoystick", "ReportAxis", template, "Axis.Value",
        -1, 1, 0, DeadMan: true, keyPath);

    private const string IndexZero = """{"Axis":{"KeyAxisIndex":0,"Value":0}}""";
    private const string IndexOne = """{"Axis":{"KeyAxisIndex":1,"Value":0}}""";

    [Theory]
    [InlineData("http://twin", "HTTP://Twin")]
    [InlineData("http://twin", "http://twin:80")]
    [InlineData("http://twin", "http://twin/")]
    [InlineData("https://twin:5001/api", "https://TWIN:5001/api/")]
    [InlineData("http://twin", " http://twin ")]
    public void OneServer_SpelledTwoWays_IsOneTarget(string a, string b)
    {
        var x = OperateSession.TargetOf(a, Axis(IndexZero));
        var y = OperateSession.TargetOf(b, Axis(IndexZero));

        Assert.True(OperateSessions.Overlap(x, y));
    }

    [Fact]
    public void ADifferentServer_PortOrPath_IsAnotherTarget()
    {
        var x = OperateSession.TargetOf("http://twin", Axis(IndexZero));

        Assert.False(OperateSessions.Overlap(x, OperateSession.TargetOf("http://other", Axis(IndexZero))));
        Assert.False(OperateSessions.Overlap(x, OperateSession.TargetOf("http://twin:8080", Axis(IndexZero))));
        Assert.False(OperateSessions.Overlap(x, OperateSession.TargetOf("http://twin/b", Axis(IndexZero))));
    }

    [Fact]
    public void AKeyGivenAsTextOrAsNumber_IsOneTarget()
    {
        var number = OperateSession.TargetOf("http://twin", Axis(IndexZero));
        var text = OperateSession.TargetOf("http://twin", Axis("""{"Axis":{"KeyAxisIndex":"0","Value":0}}"""));

        Assert.True(OperateSessions.Overlap(number, text));
    }

    [Fact]
    public void TwoKeys_AreTwoTargets()
    {
        var zero = OperateSession.TargetOf("http://twin", Axis(IndexZero));
        var one = OperateSession.TargetOf("http://twin", Axis(IndexOne));

        Assert.False(OperateSessions.Overlap(zero, one));
    }

    [Fact]
    public void ABindingWithoutATargetKey_DrivesEveryKeyOfItsMethod()
    {
        var whole = OperateSession.TargetOf("http://twin", Axis(IndexZero, keyPath: null));
        var zero = OperateSession.TargetOf("http://twin", Axis(IndexZero));
        var one = OperateSession.TargetOf("http://twin", Axis(IndexOne));

        Assert.True(OperateSessions.Overlap(whole, zero));
        Assert.True(OperateSessions.Overlap(one, whole));
    }

    [Fact]
    public void AnEmptyKeyValue_IsNotTheWholeMethod()
    {
        var empty = OperateSession.TargetOf("http://twin", Axis("""{"Axis":{"KeyAxisIndex":"","Value":0}}"""));
        var zero = OperateSession.TargetOf("http://twin", Axis(IndexZero));

        Assert.False(OperateSessions.Overlap(empty, zero));
    }

    [Fact]
    public void Describe_LeavesOutTheServer_AndTheWholeMethodMarker()
    {
        Assert.Equal("HidJoystick ReportAxis", OperateSessions.Describe(OperateSession.TargetOf("http://twin", Axis(IndexZero, keyPath: null))));
        Assert.Equal("HidJoystick ReportAxis 0", OperateSessions.Describe(OperateSession.TargetOf("http://twin", Axis(IndexZero))));
    }
}
