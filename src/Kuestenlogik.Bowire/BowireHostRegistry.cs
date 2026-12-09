// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// The protocol registry of one host: the one its <c>MapBowire</c> built, or
/// that a plugin reload put in its place.
/// </summary>
/// <remarks>
/// Registered by <c>AddBowire</c>. Surfaces mounted on the same host, such as
/// the MCP adapter, read the registry from here rather than from the
/// process-wide fallback, so two hosts in one process never see each other's
/// plugins (#1089).
/// </remarks>
public sealed class BowireHostRegistry
{
    private volatile BowireProtocolRegistry? _registry;

    /// <summary>The host's registry, or null before <c>MapBowire</c> ran.</summary>
    public BowireProtocolRegistry? Registry => _registry;

    internal void Set(BowireProtocolRegistry registry) => _registry = registry;

    private volatile BowireOptions? _options;

    /// <summary>
    /// The options this host's <c>MapBowire</c> was mapped with, or null before
    /// it ran. Bowire's own gRPC services read them, since a service is built by
    /// DI and not by the map call.
    /// </summary>
    internal BowireOptions? Options => _options;

    internal void SetOptions(BowireOptions options) => _options = options;
}
