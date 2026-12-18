// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Scripting;

namespace Kuestenlogik.Bowire.Tests.Scripting;

/// <summary>
/// #1176 — a gRPC pre-request script's <c>ctx.deadline</c>: it reads the
/// deadline the call was given and what it sets is the call's deadline, not a
/// header.
/// </summary>
public sealed class ScriptDeadlineTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static BowireScriptSession Session()
        => new(new BowireScriptLimits(), new JintScriptRunner());

    [Fact]
    public async Task SetSeconds_Is_The_Calls_Deadline_And_Not_A_Header()
    {
        var request = new BowireScriptRequest().WithDeadline(TimeSpan.FromMinutes(10));

        var failure = await Session().RunPreAsync("ctx.deadline.setSeconds(42);",
            "grpc", "S", "M", request, new Dictionary<string, string>(), new List<string>(), Ct);

        Assert.Null(failure);
        Assert.Equal(TimeSpan.FromSeconds(42), request.Deadline);
        Assert.False(request.Headers.ContainsKey("grpc-timeout"));
    }

    [Fact]
    public async Task GetSeconds_Reads_The_Deadline_The_Call_Was_Given()
    {
        var request = new BowireScriptRequest().WithDeadline(TimeSpan.FromSeconds(30));

        var failure = await Session().RunPreAsync(
            "ctx.metadata.set('x-had', String(ctx.deadline.getSeconds())); ctx.deadline.setSeconds(ctx.deadline.getSeconds() / 4);",
            "grpc", "S", "M", request, new Dictionary<string, string>(), new List<string>(), Ct);

        Assert.Null(failure);
        Assert.Equal("30", request.Headers["x-had"]);
        Assert.Equal(TimeSpan.FromSeconds(7.5), request.Deadline);
    }

    [Fact]
    public async Task A_Script_That_Sets_None_Leaves_The_Given_Deadline()
    {
        var request = new BowireScriptRequest().WithDeadline(TimeSpan.FromSeconds(30));

        var failure = await Session().RunPreAsync("ctx.metadata.set('x-a', '1');",
            "grpc", "S", "M", request, new Dictionary<string, string>(), new List<string>(), Ct);

        Assert.Null(failure);
        Assert.Equal(TimeSpan.FromSeconds(30), request.Deadline);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-5.0)]
    public void WithDeadline_No_Positive_Deadline_Is_None(double seconds)
    {
        var request = new BowireScriptRequest().WithDeadline(TimeSpan.FromSeconds(seconds));

        Assert.Equal(0, request.DeadlineSeconds);
        Assert.Null(request.Deadline);
        Assert.Null(new BowireScriptRequest().WithDeadline(null).Deadline);
    }
}
