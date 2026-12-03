// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Tracing;

namespace Kuestenlogik.Bowire.Tests.Tracing;

/// <summary>#1052 — reading the W3C trace context, and the log of what Bowire saw of each trace.</summary>
public sealed class BowireTraceTests
{
    private const string TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
    private const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";

    [Fact]
    public void A_Traceparent_Gives_Its_Trace_And_Span_Id_In_Lower_Case()
    {
        Assert.True(BowireTraceContext.TryParse(TraceParent.ToUpperInvariant(), out var traceId, out var spanId));
        Assert.Equal(TraceId, traceId);
        Assert.Equal("00f067aa0ba902b7", spanId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7")]
    [InlineData("00-4bf92f3577b34da6a3ce929d0e0e47-00f067aa0ba902b7-01")]
    [InlineData("00-00000000000000000000000000000000-00f067aa0ba902b7-01")]
    [InlineData("00-4bf92f3577b34da6a3ce929d0e0e4736-0000000000000000-01")]
    [InlineData("ff-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01")]
    [InlineData("00-4bf92f3577b34da6a3ce929d0e0e473x-00f067aa0ba902b7-01")]
    public void Anything_But_A_Valid_Traceparent_Is_Refused(string? value) =>
        Assert.False(BowireTraceContext.TryParse(value, out _, out _));

    [Fact]
    public void A_New_Traceparent_Is_Valid_And_Unique()
    {
        var a = BowireTraceContext.NewTraceParent();
        var b = BowireTraceContext.NewTraceParent();
        Assert.True(BowireTraceContext.TryParse(a, out var ta, out _));
        Assert.True(BowireTraceContext.TryParse(b, out var tb, out _));
        Assert.NotEqual(ta, tb);
        Assert.EndsWith("-01", a, StringComparison.Ordinal);
    }

    [Fact]
    public void Metadata_And_Frames_Are_Searched_For_It()
    {
        Assert.Equal(TraceId, BowireTraceContext.TraceIdOf(new Dictionary<string, string> { ["TraceParent"] = TraceParent }));
        Assert.Null(BowireTraceContext.TraceIdOf(new Dictionary<string, string> { ["x-request-id"] = "1" }));

        Assert.Equal(TraceParent, BowireTraceContext.FindInFrame($$"""{"topic":"t","traceparent":"{{TraceParent}}"}"""));
        Assert.Equal(TraceParent, BowireTraceContext.FindInFrame("""{"meta":{"trace":"TP"}}""".Replace("TP", TraceParent, StringComparison.Ordinal), ["$.meta.trace"]));
        Assert.Null(BowireTraceContext.FindInFrame("not json"));
        Assert.Null(BowireTraceContext.FindInFrame("[1,2]"));
    }

    private static BowireTraceEntry Entry(string traceId, string method) =>
        new(0, traceId, null, null, "call", "grpc", "svc", method, null, 1, 2, "OK", null);

    [Fact]
    public void A_Trace_Is_Read_Page_By_Page_By_Sequence_Without_Repeats_Or_Gaps()
    {
        var log = new BowireTraceLog();
        log.Add(Entry(TraceId, "a"));
        log.Add(Entry("11111111111111111111111111111111", "other"));
        log.Add(Entry(TraceId.ToUpperInvariant(), "b"));

        var first = log.Page(TraceId, 1, null);
        Assert.Equal("a", Assert.Single(first.Entries).Method);
        Assert.NotNull(first.NextPageToken);

        // An entry added between two pages comes after the cursor, once.
        log.Add(Entry(TraceId, "c"));
        var rest = log.Page(TraceId, 10, first.NextPageToken);
        Assert.Equal(["b", "c"], rest.Entries.Select(e => e.Method));
        Assert.Null(rest.NextPageToken);
        Assert.Equal(3, log.All(TraceId).Count);
    }

    [Fact]
    public void A_Full_Log_Drops_The_Oldest_Entries()
    {
        var log = new BowireTraceLog(capacity: 2);
        log.Add(Entry(TraceId, "a"));
        log.Add(Entry(TraceId, "b"));
        log.Add(Entry(TraceId, "c"));

        Assert.Equal(["b", "c"], log.All(TraceId).Select(e => e.Method));
    }
}
