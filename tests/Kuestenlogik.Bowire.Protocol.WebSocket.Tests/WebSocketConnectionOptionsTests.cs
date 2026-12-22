// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Protocol.WebSocket;

namespace Kuestenlogik.Bowire.Protocol.WebSocket.Tests;

/// <summary>
/// #445 — the one place the WebSocket plugin reads the connection markers
/// and the sub-protocol hint and separates them from the upgrade headers.
/// </summary>
public sealed class WebSocketConnectionOptionsTests
{
    [Fact]
    public void Without_Metadata_There_Are_No_Options_And_No_Headers()
    {
        var (options, headers) = WebSocketConnectionOptions.Resolve(null, trustLocalhostCert: true);

        Assert.Equal(new WebSocketConnectionOptions(null, null, null, null, true), options);
        Assert.Empty(headers);
    }

    [Fact]
    public void Every_Option_Is_Read_And_Only_Real_Headers_Remain()
    {
        var (options, headers) = WebSocketConnectionOptions.Resolve(new Dictionary<string, string>
        {
            ["x-bowire-websocket-subprotocol"] = "graphql-transport-ws, v2",
            [CookieJar.MarkerKey] = "staging",
            [BowireHttpAuth.MarkerKey] = """{"scheme":"ntlm","user":"ada","password":"pw"}""",
            ["__bowireSomethingNewer__"] = "x",
            ["Authorization"] = "Bearer abc",
        }, trustLocalhostCert: false);

        Assert.Equal(["graphql-transport-ws", "v2"], options.SubProtocols);
        Assert.Equal("staging", options.CookieEnvironment);
        Assert.Equal(BowireHttpAuthScheme.Ntlm, options.HttpAuth!.Scheme);
        Assert.Null(options.Mtls);
        Assert.False(options.TrustLocalhostCert);
        Assert.Equal(new Dictionary<string, string> { ["Authorization"] = "Bearer abc" }, headers);
    }

    [Fact]
    public void An_Mtls_Marker_That_Does_Not_Parse_Stays_Off_The_Upgrade()
    {
        var (options, headers) = WebSocketConnectionOptions.Resolve(new Dictionary<string, string>
        {
            [MtlsConfig.MtlsMarkerKey] = "{not json",
            ["X-Trace"] = "1",
        }, trustLocalhostCert: false);

        Assert.Null(options.Mtls);
        Assert.Equal(new Dictionary<string, string> { ["X-Trace"] = "1" }, headers);
    }
}
