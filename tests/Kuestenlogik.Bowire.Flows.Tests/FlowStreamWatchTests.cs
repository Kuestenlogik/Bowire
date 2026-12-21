// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Flows.Expectations;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Flows.Tests;

/// <summary>
/// #1050 — a flow step's stream expectation: frames counted against
/// conditions, frames in order, the time limit, a stream that ends, and the
/// plugins that cannot confirm their subscription.
/// </summary>
public sealed class FlowStreamWatchTests
{
    private static FlowExpectation Path(string target, string expected) => new()
    {
        Kind = FlowExpectationKind.BodyPath,
        Operator = FlowExpectationOperator.Equals,
        Target = target,
        Expected = expected,
    };

    private static async Task<FlowStreamWatch> StartAsync(StreamProtocol protocol)
    {
        var watch = new FlowStreamWatch(protocol);
        await watch.StartAsync("fake://", "svc", "topic", null, null, TestContext.Current.CancellationToken);
        return watch;
    }

    [Fact]
    public async Task Counts_Frames_Meeting_Every_Condition_And_Ends_On_The_Last_One()
    {
        var protocol = new ConfirmingProtocol();
        await using var watch = await StartAsync(protocol);
        protocol.Send("""{"kind":"a","n":1}""");
        protocol.Send("""{"kind":"b","n":2}""");
        protocol.Send("""{"kind":"a","n":3}""");

        var result = await watch.AwaitAsync(
            new FlowStreamExpectation { Method = "topic", Match = [Path("kind", "a")], Count = 2 },
            TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        Assert.True(result.Passed, result.Message);
        Assert.Equal(FlowExpectationKind.Stream, result.Kind);
        Assert.Contains("2 of 2 matching frame(s)", result.Message, StringComparison.Ordinal);
        Assert.Contains("\\u0022n\\u0022:3", result.Actual, StringComparison.Ordinal);
        Assert.Equal("2 frame(s) where kind = a", result.Expected);
    }

    [Fact]
    public async Task A_Sequence_Passes_Only_In_Its_Order()
    {
        var protocol = new ConfirmingProtocol();
        await using var watch = await StartAsync(protocol);
        protocol.Send("""{"state":"done"}""");
        protocol.Send("""{"state":"started"}""");
        protocol.Send("""{"state":"done"}""");

        var result = await watch.AwaitAsync(
            new FlowStreamExpectation { Method = "topic", Sequence = [[Path("state", "started")], [Path("state", "done")]] },
            TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        Assert.True(result.Passed, result.Message);
        Assert.Equal("in order: state = started → state = done", result.Expected);
    }

    [Fact]
    public async Task Reads_A_Field_Holding_Json_As_That_Json()
    {
        var protocol = new ConfirmingProtocol();
        await using var watch = await StartAsync(protocol);
        protocol.Send("""{"topic":"t","payload":"{\"temp\":21.5}"}""");

        var result = await watch.AwaitAsync(
            new FlowStreamExpectation { Method = "topic", Match = [Path("payload.temp", "21.5")] },
            TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        Assert.True(result.Passed, result.Message);
    }

    [Fact]
    public async Task The_Time_Limit_Fails_It_And_Lists_What_Arrived()
    {
        var protocol = new ConfirmingProtocol();
        await using var watch = await StartAsync(protocol);
        protocol.Send("""{"kind":"b"}""");

        var result = await watch.AwaitAsync(
            new FlowStreamExpectation { Method = "topic", Match = [Path("kind", "a")] },
            TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

        Assert.False(result.Passed);
        Assert.Contains("0 of 1 matching frame(s) within 0.2 s; 1 frame(s) arrived", result.Message, StringComparison.Ordinal);
        Assert.Contains("kind", result.Actual, StringComparison.Ordinal);
        Assert.DoesNotContain("cannot confirm", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_Arriving_Says_So()
    {
        var protocol = new ConfirmingProtocol();
        await using var watch = await StartAsync(protocol);

        var result = await watch.AwaitAsync(new FlowStreamExpectation { Method = "topic" },
            TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);

        Assert.False(result.Passed);
        Assert.Contains("nothing arrived within 0.1 s", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Stream_That_Ends_Fails_At_Once()
    {
        var protocol = new ConfirmingProtocol();
        await using var watch = await StartAsync(protocol);
        protocol.Send("""{"kind":"b"}""");
        protocol.End();

        var result = await watch.AwaitAsync(new FlowStreamExpectation { Method = "topic", Match = [Path("kind", "a")] },
            TimeSpan.FromMinutes(5), TestContext.Current.CancellationToken);

        Assert.False(result.Passed);
        Assert.Contains("the stream ended after 1 frame(s)", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Plugin_Without_The_Handshake_Streams_And_A_Failure_Says_It_Cannot_Confirm()
    {
        var protocol = new StreamProtocol();
        await using var watch = await StartAsync(protocol);
        Assert.False(watch.Confirmed);
        protocol.Send("""{"kind":"a"}""");

        var passed = await watch.AwaitAsync(new FlowStreamExpectation { Method = "topic", Match = [Path("kind", "a")] },
            TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);
        Assert.True(passed.Passed, passed.Message);

        var failed = await watch.AwaitAsync(new FlowStreamExpectation { Method = "topic", Match = [Path("kind", "z")] },
            TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        Assert.False(failed.Passed);
        Assert.Contains("cannot confirm when its subscription took hold", failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Subscription_That_Fails_Throws_From_Start()
    {
        var protocol = new ConfirmingProtocol { RefuseSubscribe = true };
        await using var watch = new FlowStreamWatch(protocol);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            watch.StartAsync("fake://", "svc", "topic", null, null, TestContext.Current.CancellationToken));
    }

    private static BowireInvocationPipeline Locked(IBowireProtocol protocol)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);
        var options = new BowireOptions { LockServerUrl = true, ServerUrl = "http://allowed" };
        return new BowireInvocationPipeline(registry, options, BowireTargetPolicy.For(options), new ServiceCollection().BuildServiceProvider());
    }

    [Fact]
    public async Task A_Server_The_Pipeline_Refuses_Is_Refused_Before_The_Stream_Opens_1168()
    {
        var protocol = new StreamProtocol();
        await using var watch = new FlowStreamWatch(protocol, Locked(protocol));

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(() =>
            watch.StartAsync("http://169.254.169.254", "svc", "topic", null, null, TestContext.Current.CancellationToken));

        Assert.Equal("TARGET_NOT_ALLOWED", ex.Reason);
        Assert.Equal(0, protocol.Opened);
    }

    [Fact]
    public async Task A_Subscriber_Is_Refused_Too_Before_It_Subscribes_1168()
    {
        var protocol = new ConfirmingProtocol();
        await using var watch = new FlowStreamWatch(protocol, Locked(protocol));

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(() =>
            watch.StartAsync("http://169.254.169.254", "svc", "topic", null, null, TestContext.Current.CancellationToken));

        Assert.Equal("TARGET_NOT_ALLOWED", ex.Reason);
        Assert.Equal(0, protocol.Opened);
    }

    [Fact]
    public async Task An_Allowed_Server_Streams_Through_The_Pipeline_1168()
    {
        var protocol = new StreamProtocol();
        await using var watch = new FlowStreamWatch(protocol, Locked(protocol));
        await watch.StartAsync("http://allowed", "svc", "topic", null, null, TestContext.Current.CancellationToken);
        protocol.Send("""{"kind":"a"}""");

        var result = await watch.AwaitAsync(new FlowStreamExpectation { Method = "topic", Match = [Path("kind", "a")] },
            TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        Assert.True(result.Passed, result.Message);
        Assert.Equal(1, protocol.Opened);
    }

    [Fact]
    public async Task A_Stream_That_Fails_Is_Named_As_The_Other_Surfaces_Name_It_1168()
    {
        var protocol = new StreamProtocol();
        await using var watch = await StartAsync(protocol);
        protocol.Fail(new IOException("connection reset"));

        var result = await watch.AwaitAsync(new FlowStreamExpectation { Method = "topic", Match = [Path("kind", "a")] },
            TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        Assert.False(result.Passed);
        Assert.Contains("the stream failed: UPSTREAM_ERROR: connection reset", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Timeout_Comes_From_The_Expectation_Then_Configuration_Then_The_Default()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(250), FlowStreamWatch.TimeoutOf(new FlowStreamExpectation { TimeoutMs = 250 }, "4000"));
        Assert.Equal(TimeSpan.FromMilliseconds(4000), FlowStreamWatch.TimeoutOf(new FlowStreamExpectation(), "4000"));
        Assert.Equal(FlowStreamWatch.DefaultTimeout, FlowStreamWatch.TimeoutOf(new FlowStreamExpectation(), null));
    }
}
