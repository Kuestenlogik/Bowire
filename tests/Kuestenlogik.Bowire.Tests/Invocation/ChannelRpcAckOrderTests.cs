// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Invoke.V1;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Tests.Invocation;

/// <summary>
/// <c>done</c> is the last message of a channel. A plugin that closes the
/// channel because of a message it received can end its responses before
/// the host has acknowledged that message; the <c>sent</c> for it still goes
/// out before <c>done</c>, never after. (Found by the Python SDK's
/// conformance run on Windows.)
/// </summary>
public sealed class ChannelRpcAckOrderTests
{
    private sealed class Plugin : IBowireProtocol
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
            => Task.FromResult<IBowireChannel?>(new ClosingChannel());
    }

    /// <summary>
    /// Closes itself when it receives "close", and only then returns from
    /// <see cref="SendAsync"/>, a little later: the plugin's close overtakes
    /// the host's acknowledgement.
    /// </summary>
    private sealed class ClosingChannel : IBowireChannel
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sent;

        public string Id { get; } = Guid.NewGuid().ToString("N");
        public bool IsClientStreaming => true;
        public bool IsServerStreaming => true;
        public int SentCount => _sent;
        public bool IsClosed => _closed.Task.IsCompleted;
        public long ElapsedMs => 0;

        public async Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _sent);
            if (jsonMessage == "close")
            {
                _closed.TrySetResult();
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
            return true;
        }

        public Task CloseAsync(CancellationToken ct = default)
        {
            _closed.TrySetResult();
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<string> ReadResponsesAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await _closed.Task.WaitAsync(ct).ConfigureAwait(false);
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async IAsyncEnumerable<ChannelClientMessage> Session(
        Task opened, [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return new ChannelClientMessage
        {
            Open = new ChannelOpen
            {
                Call = new InvokeRequest { ServerUrl = "http://x.example", Service = "pkg.Svc", Method = "Chat" },
                MethodType = "Duplex",
            },
        };
        await opened.WaitAsync(ct).ConfigureAwait(false);
        yield return new ChannelClientMessage { Send = "close" };
        // The client keeps its side open: only the plugin's close ends the call.
        await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
    }

    [Fact]
    public async Task The_Ack_Of_The_Message_That_Closed_The_Channel_Comes_Before_Done()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new Plugin());
        var pipeline = new BowireInvocationPipeline(registry, new BowireOptions(), BowireTargetPolicy.Unrestricted,
            new ServiceCollection().BuildServiceProvider());

        var written = new List<ChannelServerMessage>();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        await ChannelRpc.RunAsync(
            Session(opened.Task, cts.Token),
            m =>
            {
                lock (written) written.Add(m);
                if (m.MessageCase == ChannelServerMessage.MessageOneofCase.Opened) opened.TrySetResult();
                return Task.CompletedTask;
            },
            pipeline, "http://x.example", cts.Token);

        Assert.Equal(
            [
                ChannelServerMessage.MessageOneofCase.Opened,
                ChannelServerMessage.MessageOneofCase.Sent,
                ChannelServerMessage.MessageOneofCase.Done,
            ],
            written.Select(m => m.MessageCase));
        Assert.Equal(1, written[^1].Done.SentCount);
    }
}
