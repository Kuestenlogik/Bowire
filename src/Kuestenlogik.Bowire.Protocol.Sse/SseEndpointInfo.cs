// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Protocol.Sse;

/// <summary>
/// Describes an SSE endpoint for Bowire discovery.
/// </summary>
public sealed class SseEndpointInfo
{
    /// <summary>The URL path of the SSE endpoint (e.g., "/events/ticker").</summary>
    public string Path { get; }

    /// <summary>Display name for the endpoint.</summary>
    public string Name { get; }

    /// <summary>Description of what events this endpoint produces.</summary>
    public string? Description { get; }

    /// <summary>Comma-separated list of expected event types (e.g., "price,volume").</summary>
    public string? EventTypes { get; }

    /// <summary>Describes an SSE endpoint.</summary>
    /// <param name="path">The endpoint's URL path, e.g. <c>/events/ticker</c>; must not be blank.</param>
    /// <param name="name">The name shown for the endpoint; must not be blank.</param>
    /// <param name="description">What the endpoint streams, or null.</param>
    /// <param name="eventTypes">Comma-separated event types the endpoint sends, e.g. <c>price,volume</c>, or null.</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> or <paramref name="name"/> is null, empty or whitespace.</exception>
    public SseEndpointInfo(string path, string name, string? description = null, string? eventTypes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        Path = path;
        Name = name;
        Description = description;
        EventTypes = eventTypes;
    }
}
