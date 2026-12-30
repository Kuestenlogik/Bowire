// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Protocol.Sse;

namespace Kuestenlogik.Bowire.Protocol.Sse.Tests;

/// <summary>
/// The SSE line reader splits like <see cref="TextReader.ReadLineAsync(CancellationToken)"/>
/// and reports a line past its limit instead of buffering it.
/// </summary>
public sealed class BoundedLineReaderTests
{
    private static async Task<List<string>> ReadAll(string text, int max)
    {
        var reader = new BoundedLineReader(new StringReader(text), max);
        var lines = new List<string>();
        while (true)
        {
            var (line, tooLong) = await reader.ReadLineAsync(TestContext.Current.CancellationToken);
            Assert.False(tooLong);
            if (line is null) return lines;
            lines.Add(line);
        }
    }

    [Fact]
    public async Task Splits_On_Lf_Crlf_And_Cr_Like_ReadLine()
    {
        const string text = "data: a\nevent: b\r\n\r\nid: c\rlast";
        var expected = new List<string>();
        using (var plain = new StringReader(text))
        {
            string? l;
            while ((l = await plain.ReadLineAsync(TestContext.Current.CancellationToken)) is not null) expected.Add(l);
        }

        Assert.Equal(expected, await ReadAll(text, 100));
    }

    [Fact]
    public async Task A_Line_Past_The_Limit_Is_Reported_Not_Returned()
    {
        var reader = new BoundedLineReader(new StringReader("ok\n" + new string('x', 50) + "\n"), 10);
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(("ok", false), await reader.ReadLineAsync(ct));
        Assert.Equal((null, true), await reader.ReadLineAsync(ct));
    }
}
