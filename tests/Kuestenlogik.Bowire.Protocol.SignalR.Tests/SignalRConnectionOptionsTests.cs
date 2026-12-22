// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Protocol.SignalR;

namespace Kuestenlogik.Bowire.Protocol.SignalR.Tests;

/// <summary>
/// #445 — the one place the SignalR plugin reads the connection markers and
/// separates them from the hub connection's headers.
/// </summary>
public sealed class SignalRConnectionOptionsTests
{
    [Fact]
    public void Without_Metadata_There_Are_No_Options_And_No_Headers()
    {
        var (options, headers) = SignalRConnectionOptions.Resolve(null, trustLocalhostCert: false);

        Assert.Equal(SignalRConnectionOptions.None, options);
        Assert.Empty(headers);
    }

    [Fact]
    public void Every_Option_Is_Read_And_Only_Real_Headers_Remain()
    {
        var (options, headers) = SignalRConnectionOptions.Resolve(new Dictionary<string, string>
        {
            [CookieJar.MarkerKey] = "staging",
            [BowireHttpAuth.MarkerKey] = """{"scheme":"digest","user":"ada","password":"pw"}""",
            [MtlsConfig.MtlsMarkerKey] = "{not json",
            [BowireMetadataKeys.MethodType] = "ClientStreaming",
            ["X-Tenant"] = "north",
        }, trustLocalhostCert: true);

        Assert.Equal("staging", options.CookieEnvironment);
        Assert.Equal(BowireHttpAuthScheme.Digest, options.HttpAuth!.Scheme);
        Assert.Null(options.Mtls);
        Assert.True(options.TrustLocalhostCert);
        Assert.Equal(new Dictionary<string, string> { ["X-Tenant"] = "north" }, headers);
    }
}
