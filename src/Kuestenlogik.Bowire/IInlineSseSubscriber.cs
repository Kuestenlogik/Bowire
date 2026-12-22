// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// Optional capability surface for protocol plugins that can subscribe to a
/// remote Server-Sent Events stream and yield each event as it arrives.
///
/// The SSE plugin implements this so that other plugins can reuse the SSE
/// event-stream parser without taking a hard dependency on
/// <c>Kuestenlogik.Bowire.Protocol.Sse</c> at compile time. If the SSE plugin isn't
/// loaded, <see cref="BowireProtocolRegistry.FindSseSubscriber"/> returns
/// null and the consuming plugin should fall back to a clear "install the
/// SSE plugin" error.
/// </summary>
/// <remarks>
/// Nothing in this repository calls it today (#288). The two consumers it
/// was meant for went another way: MCP uses the ModelContextProtocol SDK's
/// own transport, and GraphQL's graphql-sse transport POSTs the operation
/// and reads the stream itself, which a GET-only subscription can't do.
/// </remarks>
public interface IInlineSseSubscriber
{
    /// <summary>
    /// Open an SSE connection to <paramref name="url"/> with the given
    /// request headers and yield each parsed event as a JSON envelope of the
    /// form <c>{ id, event, data, retry }</c>. The stream stays open until
    /// the server closes it or <paramref name="ct"/> is cancelled.
    /// </summary>
    IAsyncEnumerable<string> SubscribeAsync(
        string url,
        Dictionary<string, string>? headers,
        CancellationToken ct = default);
}
