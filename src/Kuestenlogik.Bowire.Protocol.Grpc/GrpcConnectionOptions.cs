// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Auth;

namespace Kuestenlogik.Bowire.Protocol.Grpc;

/// <summary>
/// #445 — what the workbench says about the connection, as opposed to the
/// headers the caller wants on the wire. The workbench carries both in one
/// metadata map, with the connection options under <c>__bowire*__</c>
/// marker keys; <see cref="Resolve"/> is the one place in the gRPC plugin
/// that reads those markers and takes them out.
/// </summary>
/// <param name="Mtls">The client certificate to present, or null for none.</param>
/// <param name="TransportMode">Native gRPC, gRPC-Web, or Connect.</param>
internal readonly record struct GrpcConnectionOptions(MtlsConfig? Mtls, GrpcTransportMode TransportMode)
{
    /// <summary>
    /// Reads the connection options out of <paramref name="metadata"/> and
    /// returns the rest: the application's own headers, with the mTLS,
    /// transport and descriptor-set markers removed.
    /// </summary>
    /// <remarks>
    /// The markers are configuration for the plugin. Left in, they would go
    /// to the server as gRPC headers, and the mTLS one carries the private
    /// key. They are removed whether or not they parse.
    /// </remarks>
    public static (GrpcConnectionOptions Options, Dictionary<string, string>? AppMetadata) Resolve(
        IReadOnlyDictionary<string, string>? metadata)
    {
        var options = new GrpcConnectionOptions(
            MtlsConfig.TryParseFromMetadata(metadata),
            GrpcChannelBuilder.ResolveMode(metadata));

        var appMetadata = GrpcChannelBuilder.StripTransportMarker(
            GrpcDescriptorSet.StripMarker(
                MtlsConfig.StripMarker(metadata)));

        return (options, appMetadata);
    }
}
