// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Control;

namespace Kuestenlogik.Bowire.Tests.Control;

/// <summary>
/// #1228: the server derives a feed's rate, ground speed and course as the
/// panel does. Every case of <c>Fixtures/control/derive-cases.json</c> runs
/// here and in the panel's JS tests, so the two cannot drift.
/// </summary>
public sealed class FeedDerivationTests
{
    private static readonly JsonObject s_cases = JsonNode.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "control", "derive-cases.json")))!.AsObject();

    public static TheoryData<string> DeriveCases()
        => [.. s_cases["derive"]!.AsArray().Select(c => c!["name"]!.GetValue<string>())];

    public static TheoryData<string> TakenAtCases()
        => [.. s_cases["takenAt"]!.AsArray().Select(c => c!["name"]!.GetValue<string>())];

    private static JsonNode Case(string list, string name)
        => s_cases[list]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == name)!;

    /// <summary>A fixture sample as HeldSession reads one: numbers only, a missing time is no time.</summary>
    private static FeedDerivation.Sample SampleOf(JsonNode s) => new(
        FeedDerivation.NumberOf(s["at"]) ?? double.NaN,
        FeedDerivation.NumberOf(s["value"]),
        FeedDerivation.NumberOf(s["lat"]),
        FeedDerivation.NumberOf(s["lon"]));

    [Theory]
    [MemberData(nameof(DeriveCases))]
    public void Derive_AsTheSharedCaseSays(string name)
    {
        var c = Case("derive", name);
        var derive = c["derive"]!.GetValue<string>();
        var tolerance = c["tolerance"]?.GetValue<double>() ?? 1e-9;
        FeedDerivation.State? state = null;
        var expect = c["expect"]!.AsArray();

        var samples = c["samples"]!.AsArray();
        for (var i = 0; i < samples.Count; i++)
        {
            var sample = SampleOf(samples[i]!);
            (state, var shown) = FeedDerivation.Derive(derive, state, sample);

            if (expect[i] is null) Assert.Null(shown);
            else
            {
                Assert.NotNull(shown);
                Assert.InRange(shown.Value, expect[i]!.GetValue<double>() - tolerance, expect[i]!.GetValue<double>() + tolerance);
            }
        }
    }

    [Theory]
    [MemberData(nameof(TakenAtCases))]
    public void TakenAt_AsTheSharedCaseSays(string name)
    {
        var c = Case("takenAt", name);

        var at = FeedDerivation.TakenAt(c["value"]?.DeepClone());

        if (c["expect"] is null) Assert.Null(at);
        else Assert.Equal(c["expect"]!.GetValue<double>(), at);
    }

    [Theory]
    [InlineData("rate", true)]
    [InlineData("ground_speed", true)]
    [InlineData("course", true)]
    [InlineData("heading", false)]
    [InlineData("", false)]
    public void IsKnown_NamesThePanelsDerivations(string derive, bool known)
        => Assert.Equal(known, FeedDerivation.IsKnown(derive));
}
