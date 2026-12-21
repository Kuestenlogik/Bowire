// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.Flows.Tests;

/// <summary>A protocol whose stream the test feeds, without the subscribe handshake.</summary>
internal class StreamProtocol : IBowireProtocol
{
    protected Channel<string> Frames { get; } = Channel.CreateUnbounded<string>();

    public string Name => "Fake";
    public string Id => "fake";
    public string IconSvg => "";

    public void Send(string frame) => Frames.Writer.TryWrite(frame);
    public void End() => Frames.Writer.TryComplete();
    public void Fail(Exception error) => Frames.Writer.TryComplete(error);

    /// <summary>How many streams or subscriptions were opened.</summary>
    public int Opened => _opened;
    private int _opened;
    protected void CountOpen() => Interlocked.Increment(ref _opened);

    public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
        => Task.FromResult(new List<BowireServiceInfo>());

    public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
        bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        => throw new NotSupportedException();

    public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        CountOpen();
        await foreach (var frame in Frames.Reader.ReadAllAsync(ct)) yield return frame;
    }

    public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        => Task.FromResult<IBowireChannel?>(null);
}

/// <summary>The same, with the handshake.</summary>
internal sealed class ConfirmingProtocol : StreamProtocol, IBowireStreamSubscriber
{
    public bool RefuseSubscribe { get; init; }

    public Task<IBowireStreamSubscription> SubscribeAsync(string serverUrl, string service, string method,
        List<string> jsonMessages, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        if (RefuseSubscribe) throw new InvalidOperationException("refused");
        CountOpen();
        return Task.FromResult<IBowireStreamSubscription>(new Subscription(Frames.Reader));
    }

    private sealed class Subscription(ChannelReader<string> reader) : IBowireStreamSubscription
    {
        public IAsyncEnumerable<string> ReadFramesAsync(CancellationToken ct = default) => reader.ReadAllAsync(ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
