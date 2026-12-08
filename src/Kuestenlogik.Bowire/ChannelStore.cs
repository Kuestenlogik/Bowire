// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;

namespace Kuestenlogik.Bowire;

/// <summary>
/// In-memory store for active <see cref="IBowireChannel"/> instances.
/// Channels auto-expire after 5 minutes of inactivity.
/// </summary>
internal static class ChannelStore
{
    private static readonly ConcurrentDictionary<string, Entry> Channels = new();

    /// <summary>
    /// Keeps <paramref name="channel"/> under its id, with the service and
    /// method it was opened for as the workbench names them, so the frames it
    /// receives can be probed against that method's semantics (#1127).
    /// </summary>
    public static void Add(IBowireChannel channel, string service, string method)
        => Channels[channel.Id] = new Entry(channel, service, method);

    public static IBowireChannel? Get(string id)
        => Channels.TryGetValue(id, out var entry) ? entry.Channel : null;

    /// <summary>The service and method a channel was opened for, or null when it is unknown.</summary>
    public static (string Service, string Method)? MethodOf(string id)
        => Channels.TryGetValue(id, out var entry) ? (entry.Service, entry.Method) : null;

    public static void Remove(string id)
        => Channels.TryRemove(id, out _);

    private sealed record Entry(IBowireChannel Channel, string Service, string Method);
}
