// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// #1050 — optional extension for <see cref="IBowireProtocol"/> implementations
/// whose server streams are subscriptions: an MQTT topic, a Kafka consumer, an
/// actor-system tap. <see cref="SubscribeAsync"/> returns once the
/// subscription is in place (the broker acknowledged it, the consumer has its
/// partitions, the tap is registered), so a frame sent after the returned task
/// completes is delivered.
/// </summary>
/// <remarks>
/// <see cref="IBowireProtocol.InvokeStreamAsync"/> subscribes inside the
/// enumerator and says nothing about when it took hold. That is enough for
/// watching a stream; it is not enough for a test that subscribes, then makes
/// something happen and expects the frame it causes: without the handshake the
/// frame can arrive before the subscription and be missed. A flow that
/// expects a frame uses this where the plugin offers it.
/// </remarks>
public interface IBowireStreamSubscriber
{
    /// <summary>
    /// Subscribe to <paramref name="method"/>'s stream and return when the
    /// subscription is in place. Same arguments as
    /// <see cref="IBowireProtocol.InvokeStreamAsync"/>; cancelling
    /// <paramref name="ct"/> abandons the subscribe, disposing the returned
    /// subscription ends it.
    /// </summary>
    Task<IBowireStreamSubscription> SubscribeAsync(
        string serverUrl,
        string service,
        string method,
        List<string> jsonMessages,
        Dictionary<string, string>? metadata = null,
        CancellationToken ct = default);
}

/// <summary>#1050 — a subscription <see cref="IBowireStreamSubscriber.SubscribeAsync"/> put in place.</summary>
public interface IBowireStreamSubscription : IAsyncDisposable
{
    /// <summary>
    /// The frames that arrived since the subscription took hold, in order, in
    /// the shape <see cref="IBowireProtocol.InvokeStreamAsync"/> yields them.
    /// The sequence ends when the stream ends or the subscription is disposed.
    /// </summary>
    IAsyncEnumerable<string> ReadFramesAsync(CancellationToken ct = default);
}
