// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// #1051 — optional extension for <see cref="IBowireProtocol"/> implementations
/// whose stream frames can be sent again: an MQTT message (published to its
/// topic), a Kafka record (produced to its topic), a message an actor tap saw
/// (told to its recipient). A recorded stream then plays back into a system as
/// the sends that make up its frames.
/// </summary>
/// <remarks>
/// A frame names where it was observed, which is not the method that produced
/// it: an MQTT subscription on <c>sensors/+</c> yields frames from
/// <c>sensors/hall</c>, and the send must go to <c>sensors/hall</c>. Only the
/// plugin knows its frame shape, so the mapping is the plugin's.
/// </remarks>
public interface IBowireFrameSend
{
    /// <summary>
    /// The send that reproduces <paramref name="frameJson"/>, a frame this
    /// plugin's <see cref="IBowireProtocol.InvokeStreamAsync"/> yielded for
    /// <paramref name="service"/> / <paramref name="method"/>; null when the
    /// frame is not one that can be sent again.
    /// </summary>
    BowireFrameSend? SendFor(string service, string method, string frameJson);
}

/// <summary>
/// #1051 — one send that reproduces a stream frame: the method it goes to, its
/// body, and the metadata it goes with (QoS and retain for MQTT, headers for
/// Kafka).
/// </summary>
public sealed record BowireFrameSend(
    string Service,
    string Method,
    string Body,
    IReadOnlyDictionary<string, string>? Metadata = null);
