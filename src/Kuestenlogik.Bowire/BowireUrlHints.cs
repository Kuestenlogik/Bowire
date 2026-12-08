// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// What a <c>hint@url</c> prefix names: a plugin, and for a transport variant
/// the metadata that switches the plugin to that transport (#1017).
/// </summary>
/// <remarks>
/// <para>
/// Most hints name a plugin by its id (<c>grpc@</c>, <c>rest@</c>, ...). A few
/// are transport variants of a plugin: <c>grpcweb@</c> and <c>connect@</c>
/// name the gRPC plugin and carry <c>X-Bowire-Grpc-Transport</c> into the
/// call. <see cref="BowireServerUrl.Parse"/> splits the hint off the URL;
/// this resolves it.
/// </para>
/// <para>
/// One table for every surface: the workbench's discovery, invoke and channel
/// endpoints, <c>bowire discover</c> and <c>bowire call</c>, and the MCP tools.
/// It lives in core, not in the gRPC plugin, so those surfaces resolve a hint
/// without a reference to a plugin assembly.
/// </para>
/// </remarks>
public static class BowireUrlHints
{
    /// <summary>The metadata key that picks the gRPC plugin's transport.</summary>
    public const string GrpcTransportMetadataKey = "X-Bowire-Grpc-Transport";

    /// <summary>Resolve <paramref name="hint"/> to its plugin and transport metadata.</summary>
    /// <param name="hint">The hint as <see cref="BowireServerUrl.Parse"/> split it off, compared case-insensitively.</param>
    public static BowireHintTarget Resolve(string hint)
    {
        ArgumentNullException.ThrowIfNull(hint);
        if (string.Equals(hint, "grpcweb", StringComparison.OrdinalIgnoreCase))
            return new BowireHintTarget("grpc", new KeyValuePair<string, string>(GrpcTransportMetadataKey, "web"));
        // connect@: the gRPC plugin sends the call as a Connect (Buf) unary
        // POST, with the same .proto schema.
        if (string.Equals(hint, "connect", StringComparison.OrdinalIgnoreCase))
            return new BowireHintTarget("grpc", new KeyValuePair<string, string>(GrpcTransportMetadataKey, "connect"));
        return new BowireHintTarget(hint, null);
    }

    /// <summary>
    /// <paramref name="metadata"/> with the transport metadata of
    /// <paramref name="target"/> added; unchanged for a plain plugin hint.
    /// </summary>
    public static Dictionary<string, string>? WithTransport(
        this BowireHintTarget target, IReadOnlyDictionary<string, string>? metadata)
    {
        if (target.TransportMetadata is not { } transport)
            return metadata is null ? null : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        var merged = metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        merged[transport.Key] = transport.Value;
        return merged;
    }

    /// <summary>
    /// The URL discovery dials for <paramref name="target"/>. Discovery has no
    /// metadata bag for the transport, so the gRPC plugin reads it from a
    /// <see cref="BowireMetadataKeys.GrpcTransport"/> query parameter, which
    /// it strips before dialling. Every other hint leaves the URL as it is.
    /// </summary>
    internal static string DiscoveryUrl(this BowireHintTarget target, string serverUrl)
    {
        ArgumentNullException.ThrowIfNull(serverUrl);
        if (target.TransportMetadata is not { } transport
            || !string.Equals(target.PluginId, "grpc", StringComparison.OrdinalIgnoreCase))
            return serverUrl;
        var separator = serverUrl.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return $"{serverUrl}{separator}{BowireMetadataKeys.GrpcTransport}={Uri.EscapeDataString(transport.Value)}";
    }
}

/// <summary>A resolved <c>hint@</c>: the plugin it pins, and transport metadata for a variant.</summary>
/// <param name="PluginId">The id of the plugin the hint pins.</param>
/// <param name="TransportMetadata">The metadata entry that selects the variant's transport, or null.</param>
public readonly record struct BowireHintTarget(string PluginId, KeyValuePair<string, string>? TransportMetadata);
