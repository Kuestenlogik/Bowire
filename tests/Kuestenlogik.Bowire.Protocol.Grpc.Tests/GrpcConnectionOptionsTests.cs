// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Protocol.Grpc;

namespace Kuestenlogik.Bowire.Protocol.Grpc.Tests;

/// <summary>
/// #445 — the one place the gRPC plugin reads the workbench's connection
/// markers out of the metadata and takes them out of the headers.
/// </summary>
public sealed class GrpcConnectionOptionsTests
{
    private const string MtlsJson =
        """{"certificate":"-----BEGIN CERTIFICATE-----","privateKey":"-----BEGIN PRIVATE KEY-----secret","allowSelfSigned":true}""";

    [Fact]
    public void Without_Metadata_There_Are_No_Options_And_No_Headers()
    {
        var (options, headers) = GrpcConnectionOptions.Resolve(null);

        Assert.Null(options.Mtls);
        Assert.Equal(GrpcTransportMode.Native, options.TransportMode);
        Assert.Null(headers);
    }

    [Fact]
    public void Every_Marker_Is_Read_And_None_Is_Left_In_The_Headers()
    {
        var metadata = new Dictionary<string, string>
        {
            [MtlsConfig.MtlsMarkerKey] = MtlsJson,
            [BowireGrpcProtocol.TransportMetadataKey] = "web",
            [GrpcDescriptorSet.MarkerKey] = "AAAA",
            ["authorization"] = "Bearer abc",
        };

        var (options, headers) = GrpcConnectionOptions.Resolve(metadata);

        Assert.NotNull(options.Mtls);
        Assert.True(options.Mtls.AllowSelfSigned);
        Assert.Equal(GrpcTransportMode.Web, options.TransportMode);
        Assert.Equal(new Dictionary<string, string> { ["authorization"] = "Bearer abc" }, headers);
    }

    [Fact]
    public void A_Marker_That_Does_Not_Parse_Still_Stays_Off_The_Wire()
    {
        // The marker carries a private key. Whether or not it parses, it is
        // configuration for the plugin and never one of the caller's headers.
        var metadata = new Dictionary<string, string>
        {
            [MtlsConfig.MtlsMarkerKey] = "{not json",
            ["x-trace"] = "1",
        };

        var (options, headers) = GrpcConnectionOptions.Resolve(metadata);

        Assert.Null(options.Mtls);
        Assert.Equal(new Dictionary<string, string> { ["x-trace"] = "1" }, headers);
    }

    [Fact]
    public void Headers_Without_Markers_Pass_Through_Unchanged()
    {
        var metadata = new Dictionary<string, string> { ["x-tenant"] = "north", ["x-trace"] = "1" };

        var (options, headers) = GrpcConnectionOptions.Resolve(metadata);

        Assert.Null(options.Mtls);
        Assert.Equal(GrpcTransportMode.Native, options.TransportMode);
        Assert.Equal(metadata, headers);
    }
}
