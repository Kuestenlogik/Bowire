// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Tests;

/// <summary>#355: the helper that replaces the suppressed ToLowerInvariant calls gives the same text.</summary>
public sealed class InvariantCaseTests
{
    [Theory]
    [InlineData("")]
    [InlineData("Kuestenlogik.Bowire.Protocol.Rest")]
    [InlineData("GET")]
    [InlineData("X-Amz-Date")]
    [InlineData("ÄÖÜ İstanbul ΣΑΣ")]
    [InlineData("\U00010400\U00010401")] // Deseret capitals, a surrogate pair each
    public void Lower_IsTheInvariantLowerCase(string value)
    {
#pragma warning disable CA1308 // the reference the helper must match
        var expected = value.ToLowerInvariant();
#pragma warning restore CA1308
        Assert.Equal(expected, InvariantCase.Lower(value));
    }

    [Fact]
    public void Lower_RefusesNull()
        => Assert.Throws<ArgumentNullException>(() => InvariantCase.Lower(null!));
}
