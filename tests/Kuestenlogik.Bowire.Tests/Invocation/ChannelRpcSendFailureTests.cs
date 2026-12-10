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
/// A plugin that refuses one message of a channel, or cannot read it, says so
/// with a typed <see cref="BowireInvocationException"/>: that one message is
/// answered with <c>sendRejected</c> carrying the plugin's reason, and the
/// session goes on. Any other typed failure still ends the channel.
/// </summary>
public sealed class ChannelRpcSendFailureTests
{
    private sealed class Plugin(Exception onBad) : IBowireProtocol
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
            => Task.FromResult<IBowireChannel?>(new Channel(onBad));
    }

    /// <summary>Throws for the message "bad", accepts every other; its responses end when it is closed.</summary>
    private sealed class Channel(Exception onBad) : IBowireChannel
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sent;

        public string Id { get; } = Guid.NewGuid().ToString("N");
        public bool IsClientStreaming => true;
        public bool IsServerStreaming => false;
        public int SentCount => _sent;
        public bool IsClosed => _closed.Task.IsCompleted;
        public long ElapsedMs => 0;

        public Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default)
        {
            if (jsonMessage == "bad") throw onBad;
            Interlocked.Increment(ref _sent);
            return Task.FromResult(true);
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

    private static BowireInvocationPipeline Pipeline(Exception onBad)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new Plugin(onBad));
        return new BowireInvocationPipeline(registry, new BowireOptions(), BowireTargetPolicy.Unrestricted,
            new ServiceCollection().BuildServiceProvider());
    }

    /// <summary>Open, a bad message, a good one, close — each after the server answered the one before.</summary>
    private static async IAsyncEnumerable<ChannelClientMessage> Session(
        Func<int, Task> answered, [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return new ChannelClientMessage
        {
            Open = new ChannelOpen
            {
                Call = new InvokeRequest { ServerUrl = "http://x.example", Service = "pkg.Svc", Method = "Push" },
                MethodType = "ClientStreaming",
            },
        };
        await answered(1).WaitAsync(ct).ConfigureAwait(false);
        yield return new ChannelClientMessage { Send = "bad" };
        await answered(2).WaitAsync(ct).ConfigureAwait(false);
        yield return new ChannelClientMessage { Send = "ok" };
        await answered(3).WaitAsync(ct).ConfigureAwait(false);
        yield return new ChannelClientMessage { Close = true };
    }

    private static async Task<List<ChannelServerMessage>> RunAsync(Exception onBad)
    {
        var written = new List<ChannelServerMessage>();
        var answers = new[] { new TaskCompletionSource(), new TaskCompletionSource(), new TaskCompletionSource() };
        Task Answered(int n) => answers[n - 1].Task;

        await ChannelRpc.RunAsync(
            Session(Answered, TestContext.Current.CancellationToken),
            m =>
            {
                lock (written)
                {
                    written.Add(m);
                    var count = written.Count(w => w.MessageCase is ChannelServerMessage.MessageOneofCase.Opened
                        or ChannelServerMessage.MessageOneofCase.Sent or ChannelServerMessage.MessageOneofCase.SendRejected);
                    if (count >= 1 && count <= answers.Length) answers[count - 1].TrySetResult();
                }
                return Task.CompletedTask;
            },
            Pipeline(onBad), "http://x.example", TestContext.Current.CancellationToken);
        return written;
    }

    [Theory]
    [InlineData(BowireInvocationFailure.Refused, "REFUSED")]
    [InlineData(BowireInvocationFailure.InvalidInput, "INVALID_INPUT")]
    public async Task Send_PluginRejectsOneMessage_ThatMessageIsRejected_AndTheChannelGoesOn(
        BowireInvocationFailure failure, string reason)
    {
        var written = await RunAsync(new BowireInvocationException(failure, "not this one"));

        var rejected = Assert.Single(written, m => m.MessageCase == ChannelServerMessage.MessageOneofCase.SendRejected).SendRejected;
        Assert.Equal(reason, rejected.Reason);
        Assert.Equal((int)InvokeStatus.For(failure).Code, rejected.Code);
        Assert.Equal("not this one", rejected.Message);
        Assert.Single(written, m => m.MessageCase == ChannelServerMessage.MessageOneofCase.Sent);
        Assert.Contains(written, m => m.MessageCase == ChannelServerMessage.MessageOneofCase.Done);
    }

    [Fact]
    public async Task Send_PluginFailsWithAnotherTypedFailure_EndsTheChannelWithIt()
    {
        var ex = await Assert.ThrowsAsync<BowireInvocationException>(
            () => RunAsync(new BowireInvocationException(BowireInvocationFailure.TargetNotAllowed, "no")));

        Assert.Equal(BowireInvocationFailure.TargetNotAllowed, ex.Failure);
    }
}
