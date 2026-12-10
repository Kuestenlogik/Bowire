// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Tests.Invocation;

/// <summary>
/// The transport-neutral pipeline behind every invoke, stream, prepare and
/// channel: the gRPC service, its WebSocket form, MCP and the CLI all reach a
/// plugin through it. The registry is passed in, so these tests share no static
/// state and run in parallel.
/// </summary>
public sealed class BowireInvocationPipelineTests
{
    private sealed class RecordingProtocol(string id) : IBowireProtocol, IBowireRequestPreview
    {
        public string Id => id;
        public string Name => id;
        public string IconSvg => "<svg/>";
        public List<(string Url, string Service, string Method, Dictionary<string, string>? Metadata)> Calls { get; } = [];
        public Exception? Throw { get; init; }
        public IReadOnlyList<string> Frames { get; init; } = [];
        public int ThrowAfterFrames { get; init; } = -1;
        public bool ChannelSupported { get; init; } = true;

        /// <summary>The call waits for its token: only a deadline or the caller ends it.</summary>
        public bool BlockUntilCanceled { get; init; }

        /// <summary>
        /// With <see cref="BlockUntilCanceled"/>: answer this status instead of
        /// throwing, as the gRPC plugin reports the status its client ended with;
        /// a stream then ends quietly.
        /// </summary>
        public string? StatusOnCancel { get; init; }

        /// <summary>The token the plugin's channel was opened with; it lives as long as the channel.</summary>
        public CancellationToken OpenToken { get; private set; }

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            Calls.Add((serverUrl, service, method, metadata));
            if (Throw is not null) throw Throw;
            if (BlockUntilCanceled) return WaitForCancelAsync(ct);
            return Task.FromResult(new InvokeResult("""{"ok":true}""", 3, "OK", new Dictionary<string, string>()));
        }

        private async Task<InvokeResult> WaitForCancelAsync(CancellationToken ct)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (StatusOnCancel is not null)
            {
                return new InvokeResult(null, 0, StatusOnCancel, new Dictionary<string, string>());
            }
            throw new InvalidOperationException("An infinite wait ends only by cancellation.");
        }

        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Calls.Add((serverUrl, service, method, metadata));
            for (var i = 0; i < Frames.Count; i++)
            {
                if (i == ThrowAfterFrames) throw Throw ?? new InvalidOperationException("stream boom");
                yield return Frames[i];
            }
            if (ThrowAfterFrames == Frames.Count) throw Throw ?? new InvalidOperationException("stream boom");
            if (!BlockUntilCanceled) yield break;
            try
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (StatusOnCancel is not null)
            {
                // A plugin that ends its stream quietly when cancelled.
            }
        }

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            Calls.Add((serverUrl, service, method, metadata));
            OpenToken = ct;
            if (Throw is not null) throw Throw;
            return Task.FromResult<IBowireChannel?>(ChannelSupported ? new NullChannel() : null);
        }

        public Task<BowirePreparedRequest?> PrepareRequestAsync(string serverUrl, string service, string method,
            IReadOnlyList<string> jsonMessages, IReadOnlyDictionary<string, string>? metadata, CancellationToken ct = default)
        {
            Calls.Add((serverUrl, service, method, metadata is null ? null : new Dictionary<string, string>(metadata)));
            return Task.FromResult<BowirePreparedRequest?>(
                new BowirePreparedRequest("POST", serverUrl, new Dictionary<string, string>(), "{}"));
        }
    }

    private sealed class NullChannel : IBowireChannel
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public bool IsClientStreaming => true;
        public bool IsServerStreaming => true;
        public int SentCount => 0;
        public bool IsClosed => false;
        public long ElapsedMs => 0;
        public Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default) => Task.FromResult(true);
        public Task CloseAsync(CancellationToken ct = default) => Task.CompletedTask;
#pragma warning disable CS1998
        public async IAsyncEnumerable<string> ReadResponsesAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield break;
        }
#pragma warning restore CS1998
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static BowireInvocationPipeline Pipeline(BowireTargetPolicy? policy, params IBowireProtocol[] protocols)
    {
        var registry = new BowireProtocolRegistry();
        foreach (var p in protocols) registry.Register(p);
        var services = new ServiceCollection().BuildServiceProvider();
        return new BowireInvocationPipeline(registry, new BowireOptions(), policy ?? BowireTargetPolicy.Unrestricted, services);
    }

    private static BowireTargetPolicy OnlyAllowed(string url)
    {
        var options = new BowireOptions();
        options.AllowedServerUrls.Add(url);
        return BowireTargetPolicy.For(options);
    }

    private static BowireInvocation Call(string url = "http://allowed.example", string? protocol = null)
        => new(url, protocol, "pkg.Svc", "Do", ["{}"], null);

    [Fact]
    public async Task Invoke_RefusedTarget_ThrowsTargetNotAllowed()
    {
        var grpc = new RecordingProtocol("grpc");
        var pipeline = Pipeline(OnlyAllowed("http://allowed.example"), grpc);

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.InvokeAsync(Call("http://blocked.example"), TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.TargetNotAllowed, ex.Failure);
        Assert.Contains("--allowed-server-url", ex.Message, StringComparison.Ordinal);
        Assert.Empty(grpc.Calls);
    }

    [Fact]
    public async Task Invoke_NoProtocolNamed_PicksGrpc()
    {
        var rest = new RecordingProtocol("rest");
        var grpc = new RecordingProtocol("grpc");
        var pipeline = Pipeline(null, rest, grpc);

        await pipeline.InvokeAsync(Call(), TestContext.Current.CancellationToken);

        Assert.Single(grpc.Calls);
        Assert.Empty(rest.Calls);
    }

    [Fact]
    public async Task Invoke_UnknownProtocol_ThrowsNoPlugin_WithLoadedProtocols()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc"));

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.InvokeAsync(Call(protocol: "mqtt"), TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.NoPlugin, ex.Failure);
        Assert.Contains("grpc", ex.Details["loadedProtocols"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invoke_UrlHint_OverridesProtocol()
    {
        var rest = new RecordingProtocol("rest");
        var grpc = new RecordingProtocol("grpc");
        var pipeline = Pipeline(null, rest, grpc);

        await pipeline.InvokeAsync(Call("grpcweb@http://x.example", protocol: "rest"), TestContext.Current.CancellationToken);

        var call = Assert.Single(grpc.Calls);
        Assert.Equal("http://x.example", call.Url);
        Assert.Equal("web", call.Metadata![BowireUrlHints.GrpcTransportMetadataKey]);
        Assert.Empty(rest.Calls);
    }

    [Fact]
    public async Task Invoke_BinaryBody_ReachesPluginAsMetadata()
    {
        var grpc = new RecordingProtocol("grpc");
        var pipeline = Pipeline(null, grpc);

        await pipeline.InvokeAsync(Call() with { BodyBinary = new byte[] { 1, 2, 3 } }, TestContext.Current.CancellationToken);

        var metadata = Assert.Single(grpc.Calls).Metadata!;
        Assert.Equal("AQID", metadata["X-Bowire-Body-Binary"]);
        Assert.Equal("application/octet-stream", metadata["X-Bowire-Body-Binary-Content-Type"]);
    }

    [Fact]
    public async Task Invoke_PluginThrows_ThrowsUpstreamError_WithFiveDetails()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc") { Throw = new InvalidOperationException("boom") });

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.InvokeAsync(Call(), TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.UpstreamError, ex.Failure);
        Assert.Equal("grpc", ex.Details["protocol"]);
        Assert.Equal("pkg.Svc", ex.Details["service"]);
        Assert.Equal("Do", ex.Details["method"]);
        Assert.Equal("http://allowed.example", ex.Details["serverUrl"]);
        Assert.Equal(nameof(InvalidOperationException), ex.Details["exceptionType"]);
    }

    [Fact]
    public async Task Stream_ReportsTraceIdFirst_ThenFrames_InOrder()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc") { Frames = ["{}", "{}", "{}"] });
        var events = new List<string>();

        await foreach (var frame in pipeline.StreamAsync(Call(), id => events.Add("trace:" + id), TestContext.Current.CancellationToken))
            events.Add("frame:" + frame.Index);

        Assert.StartsWith("trace:", events[0], StringComparison.Ordinal);
        Assert.Equal(["frame:0", "frame:1", "frame:2"], events.Skip(1));
    }

    [Fact]
    public async Task Stream_PluginThrowsAfterTwoFrames_YieldsTwoThenThrowsUpstreamError()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc") { Frames = ["{}", "{}"], ThrowAfterFrames = 2 });
        var seen = 0;

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(async () =>
        {
            await foreach (var _ in pipeline.StreamAsync(Call(), null, TestContext.Current.CancellationToken)) seen++;
        });

        Assert.Equal(2, seen);
        Assert.Equal(BowireInvocationFailure.UpstreamError, ex.Failure);
    }

    [Fact]
    public async Task Prepare_HonoursUrlHint()
    {
        var grpc = new RecordingProtocol("grpc");
        var pipeline = Pipeline(null, new RecordingProtocol("rest"), grpc);

        var prepared = await pipeline.PrepareAsync(Call("grpcweb@http://x.example", protocol: "rest"), TestContext.Current.CancellationToken);

        Assert.Equal("http://x.example", prepared.Url);
        Assert.Single(grpc.Calls);
    }

    [Fact]
    public async Task OpenChannel_RefusedTarget_ThrowsTargetNotAllowed()
    {
        var pipeline = Pipeline(OnlyAllowed("http://allowed.example"), new RecordingProtocol("grpc"));

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.OpenChannelAsync(Call("http://blocked.example"), TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.TargetNotAllowed, ex.Failure);
    }

    [Fact]
    public async Task OpenChannel_PluginReturnsNull_ThrowsChannelUnsupported()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc") { ChannelSupported = false });

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.OpenChannelAsync(Call(), TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.ChannelUnsupported, ex.Failure);
    }

    [Fact]
    public async Task OpenChannel_MethodType_ReachesPluginAsMetadata()
    {
        var grpc = new RecordingProtocol("grpc");
        var pipeline = Pipeline(null, grpc);

        await using var opened = await pipeline.OpenChannelAsync(
            Call() with { MethodType = "Duplex" }, TestContext.Current.CancellationToken);

        Assert.Equal("Duplex", Assert.Single(grpc.Calls).Metadata![BowireMetadataKeys.MethodType]);
        Assert.Equal("grpc", opened.ProtocolId);
    }

    private sealed class CapturingLogs : ILoggerProvider, ILogger
    {
        public List<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add(formatter(state, exception));
        }
        public void Dispose() { }
    }

    private static Dictionary<string, string> QueryKey() => new(StringComparer.Ordinal)
    {
        [BowireEndpointHelpers.QueryAuthPrefix + "api_key"] = "s3cr3t-key",
    };

    // #1172 — the query-auth key is sent to the target but never shown back.
    [Fact]
    public async Task Invoke_QueryAuthKey_ReachesThePlugin_ButNotTheErrorOrTheLog()
    {
        using var logs = new CapturingLogs();
        await using var services = new ServiceCollection().AddLogging(b => b.AddProvider(logs)).BuildServiceProvider();
        var registry = new BowireProtocolRegistry();
        var grpc = new RecordingProtocol("grpc") { Throw = new InvalidOperationException("boom") };
        registry.Register(grpc);
        var pipeline = new BowireInvocationPipeline(registry, new BowireOptions(), BowireTargetPolicy.Unrestricted, services);

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.InvokeAsync(Call() with { Metadata = QueryKey() }, TestContext.Current.CancellationToken));

        Assert.Contains("s3cr3t-key", Assert.Single(grpc.Calls).Url, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t-key", ex.Details["serverUrl"], StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t-key", ex.Message, StringComparison.Ordinal);
        lock (logs.Lines)
        {
            Assert.NotEmpty(logs.Lines);
            Assert.All(logs.Lines, line => Assert.DoesNotContain("s3cr3t-key", line, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task OpenChannel_QueryAuthKey_IsNotInTheRefusal()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc") { ChannelSupported = false });

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.OpenChannelAsync(Call() with { Metadata = QueryKey() }, TestContext.Current.CancellationToken));

        Assert.DoesNotContain("s3cr3t-key", ex.Details["serverUrl"], StringComparison.Ordinal);
    }

    private static BowireInvocationException Refusal() => new(BowireInvocationFailure.Refused,
        "Sending is off for this connection.", new Dictionary<string, string>(StringComparer.Ordinal) { ["setting"] = "AllowSend" });

    // A plugin that knows why it refuses says so with a typed exception, and
    // every path hands it on unchanged instead of calling it an upstream error.
    [Fact]
    public async Task Invoke_PluginRefuses_ThePluginsFailurePassesThrough()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc") { Throw = Refusal() });

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.InvokeAsync(Call(), TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.Refused, ex.Failure);
        Assert.Equal("AllowSend", ex.Details["setting"]);
    }

    [Fact]
    public async Task Stream_PluginRefuses_ThePluginsFailurePassesThrough()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc") { Throw = Refusal(), ThrowAfterFrames = 0 });

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(async () =>
        {
            await foreach (var _ in pipeline.StreamAsync(Call(), null, TestContext.Current.CancellationToken)) { }
        });

        Assert.Equal(BowireInvocationFailure.Refused, ex.Failure);
    }

    [Fact]
    public async Task OpenChannel_PluginRefuses_ThePluginsFailurePassesThrough()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc") { Throw = Refusal() });

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.OpenChannelAsync(Call(), TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.Refused, ex.Failure);
    }

    [Fact]
    public void Refused_IsFailedPrecondition_WithItsOwnReason()
        => Assert.Equal((Google.Rpc.Code.FailedPrecondition, "REFUSED"), InvokeStatus.For(BowireInvocationFailure.Refused));

    // ---- #1169: the call's deadline ----
    //
    // The blocking plugin ends only by cancellation, so no outcome here
    // depends on how fast the machine is: the deadline (or the caller) is
    // what ends the call, and the tests assert the status, not the timing.

    private static readonly TimeSpan s_short = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan s_long = TimeSpan.FromHours(1);

    [Fact]
    public async Task Invoke_DeadlineExpires_ThrowsDeadlineExceeded()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc") { BlockUntilCanceled = true });

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.InvokeAsync(Call() with { Deadline = s_short }, TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.DeadlineExceeded, ex.Failure);
        Assert.Contains("deadline", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("0.02s", ex.Details["deadline"]);
        Assert.Equal("grpc", ex.Details["protocol"]);
    }

    [Fact]
    public async Task Invoke_PluginAnswersAfterTheDeadline_ThrowsDeadlineExceeded()
    {
        // The gRPC plugin turns its client's DEADLINE_EXCEEDED into a status
        // in the result; past the deadline that is still the call's end.
        var pipeline = Pipeline(null,
            new RecordingProtocol("grpc") { BlockUntilCanceled = true, StatusOnCancel = "DeadlineExceeded" });

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.InvokeAsync(Call() with { Deadline = s_short }, TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.DeadlineExceeded, ex.Failure);
    }

    [Fact]
    public async Task Invoke_CallerCancelsBeforeTheDeadline_ThrowsCanceled()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc") { BlockUntilCanceled = true });
        using var caller = new CancellationTokenSource();
        var call = pipeline.InvokeAsync(Call() with { Deadline = s_long }, caller.Token);

        await caller.CancelAsync();
        var ex = await Assert.ThrowsAsync<BowireInvocationException>(() => call);

        Assert.Equal(BowireInvocationFailure.Canceled, ex.Failure);
    }

    [Fact]
    public async Task Invoke_PluginFailsWithinTheDeadline_ThrowsUpstreamError()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc") { Throw = new InvalidOperationException("boom") });

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.InvokeAsync(Call() with { Deadline = s_long }, TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.UpstreamError, ex.Failure);
    }

    [Fact]
    public async Task Invoke_Deadline_ReachesPluginAsAnInstant()
    {
        var grpc = new RecordingProtocol("grpc");
        var pipeline = Pipeline(null, grpc);
        var before = DateTime.UtcNow;

        await pipeline.InvokeAsync(Call() with { Deadline = s_long }, TestContext.Current.CancellationToken);

        var at = BowireMetadataKeys.ReadDeadline(Assert.Single(grpc.Calls).Metadata);
        Assert.NotNull(at);
        Assert.Equal(DateTimeKind.Utc, at.Value.Kind);
        Assert.InRange(at.Value, before + s_long, DateTime.UtcNow + s_long);
    }

    [Fact]
    public async Task Invoke_NoDeadline_StampsNone()
    {
        var grpc = new RecordingProtocol("grpc");
        var pipeline = Pipeline(null, grpc);

        await pipeline.InvokeAsync(Call(), TestContext.Current.CancellationToken);

        Assert.Null(BowireMetadataKeys.ReadDeadline(Assert.Single(grpc.Calls).Metadata));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Invoke_DeadlineNotPositive_ThrowsInvalidInput_BeforeThePlugin(int ms)
    {
        var grpc = new RecordingProtocol("grpc");
        var pipeline = Pipeline(null, grpc);

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => pipeline.InvokeAsync(Call() with { Deadline = TimeSpan.FromMilliseconds(ms) }, TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.InvalidInput, ex.Failure);
        Assert.Empty(grpc.Calls);
    }

    [Fact]
    public async Task Stream_DeadlineExpires_YieldsFramesThenThrowsDeadlineExceeded()
    {
        var pipeline = Pipeline(null, new RecordingProtocol("grpc") { Frames = ["{}", "{}"], BlockUntilCanceled = true });
        var seen = 0;

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(async () =>
        {
            await foreach (var _ in pipeline.StreamAsync(Call() with { Deadline = s_short }, null, TestContext.Current.CancellationToken))
                seen++;
        });

        Assert.Equal(2, seen);
        Assert.Equal(BowireInvocationFailure.DeadlineExceeded, ex.Failure);
    }

    [Fact]
    public async Task Stream_PluginEndsQuietlyAtTheDeadline_ThrowsDeadlineExceeded()
    {
        // A stream that stops without an error when cancelled has not
        // finished: the deadline ended it, and the caller is told so.
        var pipeline = Pipeline(null,
            new RecordingProtocol("grpc") { Frames = ["{}"], BlockUntilCanceled = true, StatusOnCancel = "" });

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(async () =>
        {
            await foreach (var _ in pipeline.StreamAsync(Call() with { Deadline = s_short }, null, TestContext.Current.CancellationToken)) { }
        });

        Assert.Equal(BowireInvocationFailure.DeadlineExceeded, ex.Failure);
    }

    [Fact]
    public async Task Stream_Deadline_ReachesPluginAsAnInstant()
    {
        var grpc = new RecordingProtocol("grpc") { Frames = ["{}"] };
        var pipeline = Pipeline(null, grpc);

        await foreach (var _ in pipeline.StreamAsync(Call() with { Deadline = s_long }, null, TestContext.Current.CancellationToken)) { }

        Assert.NotNull(BowireMetadataKeys.ReadDeadline(Assert.Single(grpc.Calls).Metadata));
    }

    [Fact]
    public async Task OpenChannel_Deadline_ReachesPlugin_AndEndsTheChannelsToken()
    {
        var grpc = new RecordingProtocol("grpc");
        var pipeline = Pipeline(null, grpc);

        await using var opened = await pipeline.OpenChannelAsync(
            Call() with { Deadline = s_short }, TestContext.Current.CancellationToken);

        Assert.NotNull(BowireMetadataKeys.ReadDeadline(Assert.Single(grpc.Calls).Metadata));
        // The channel lives past the open: the token it was opened with is the deadline's.
        Assert.True(grpc.OpenToken.CanBeCanceled);
        var expired = new TaskCompletionSource();
        using (grpc.OpenToken.Register(() => expired.TrySetResult()))
            await expired.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(opened.DeadlineExpired);
    }

    [Fact]
    public void Status_DeadlineExceeded_MapsToDeadlineExceeded()
    {
        var (code, reason) = InvokeStatus.For(BowireInvocationFailure.DeadlineExceeded);

        Assert.Equal(Google.Rpc.Code.DeadlineExceeded, code);
        Assert.Equal("DEADLINE_EXCEEDED", reason);
    }
}
