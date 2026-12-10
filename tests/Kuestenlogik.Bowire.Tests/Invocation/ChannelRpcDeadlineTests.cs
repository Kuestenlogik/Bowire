// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Google.Protobuf.WellKnownTypes;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Invoke.V1;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Tests.Invocation;

/// <summary>
/// #1169 — a channel's deadline covers its whole life: open, sends and the
/// plugin's responses. The client never closes and the plugin never answers,
/// so only the deadline (or the client) can end these calls; the tests assert
/// how they end, not when.
/// </summary>
public sealed class ChannelRpcDeadlineTests
{
    private sealed class SilentPlugin(bool endQuietly) : IBowireProtocol
    {
        public string Id => "grpc";
        public string Name => "grpc";
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(new SilentChannel(endQuietly, ct));
    }

    /// <summary>
    /// Answers nothing until the token it was opened with fires; then it either
    /// fails, or (as the gRPC plugin's channel does) ends its responses quietly.
    /// </summary>
    private sealed class SilentChannel(bool endQuietly, CancellationToken opened) : IBowireChannel
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public bool IsClientStreaming => true;
        public bool IsServerStreaming => true;
        public int SentCount => 0;
        public bool IsClosed => false;
        public long ElapsedMs => 0;
        public Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default) => Task.FromResult(true);
        public Task CloseAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async IAsyncEnumerable<string> ReadResponsesAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, opened).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (endQuietly)
            {
                yield break;
            }
            yield return "{}";
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static BowireInvocationPipeline Pipeline(IBowireProtocol plugin)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(plugin);
        return new BowireInvocationPipeline(registry, new BowireOptions(), BowireTargetPolicy.Unrestricted,
            new ServiceCollection().BuildServiceProvider());
    }

    /// <summary>The open message, then nothing: the client keeps its side open until the call ends.</summary>
    private static async IAsyncEnumerable<ChannelClientMessage> OpenAndWait(
        Duration? deadline, [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return new ChannelClientMessage
        {
            Open = new ChannelOpen
            {
                Call = new InvokeRequest { ServerUrl = "http://x.example", Service = "pkg.Svc", Method = "Chat", Deadline = deadline },
                MethodType = "Duplex",
            },
        };
        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Channel_DeadlineExpires_EndsWithDeadlineExceeded(bool pluginEndsQuietly)
    {
        var written = new List<ChannelServerMessage>();

        var ex = await Assert.ThrowsAsync<BowireInvocationException>(() => ChannelRpc.RunAsync(
            OpenAndWait(Duration.FromTimeSpan(TimeSpan.FromMilliseconds(20)), TestContext.Current.CancellationToken),
            m => { lock (written) written.Add(m); return Task.CompletedTask; },
            Pipeline(new SilentPlugin(pluginEndsQuietly)), "http://x.example",
            TestContext.Current.CancellationToken));

        Assert.Equal(BowireInvocationFailure.DeadlineExceeded, ex.Failure);
        Assert.Equal("Chat", ex.Details["method"]);
        Assert.DoesNotContain(written, m => m.MessageCase == ChannelServerMessage.MessageOneofCase.Done);
    }

    [Fact]
    public async Task Channel_ClientGoesAwayBeforeTheDeadline_IsACancellation()
    {
        using var client = new CancellationTokenSource();
        var opened = new TaskCompletionSource();
        var run = ChannelRpc.RunAsync(
            OpenAndWait(Duration.FromTimeSpan(TimeSpan.FromHours(1)), TestContext.Current.CancellationToken),
            m =>
            {
                if (m.MessageCase == ChannelServerMessage.MessageOneofCase.Opened) opened.TrySetResult();
                return Task.CompletedTask;
            },
            Pipeline(new SilentPlugin(endQuietly: false)), "http://x.example", client.Token);

        await opened.Task.WaitAsync(TestContext.Current.CancellationToken);
        await client.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }
}
