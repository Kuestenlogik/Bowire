// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Protocol.Rest;

namespace Kuestenlogik.Bowire.Protocol.Rest.Tests;

/// <summary>
/// #445 — the one place the REST plugin reads the workbench's connection
/// markers and separates them from the caller's headers.
/// </summary>
public sealed class RestConnectionOptionsTests
{
    private const string SigV4Json =
        """{"accessKey":"AKID","secretKey":"secret","region":"eu-central-1","service":"s3"}""";

    [Fact]
    public void Without_Metadata_There_Are_No_Options_And_No_Headers()
    {
        var (options, headers) = RestConnectionOptions.Resolve(null);

        Assert.Same(RestConnectionOptions.None, options);
        Assert.Empty(headers);
    }

    [Fact]
    public void Every_Option_Is_Read_And_Only_Real_Headers_Remain()
    {
        var (options, headers) = RestConnectionOptions.Resolve(new Dictionary<string, string>
        {
            [RestInvoker.AwsSigV4MarkerKey] = SigV4Json,
            [CookieJar.MarkerKey] = "staging",
            [BowireHttpAuth.MarkerKey] = """{"scheme":"digest","user":"ada","password":"pw"}""",
            ["__bowireSomethingNewer__"] = "x",
            ["Accept"] = "application/json",
            ["Content-Type"] = "application/merge-patch+json",
        });

        Assert.Equal("eu-central-1", options.AwsSigV4!.Region);
        Assert.Equal("staging", options.CookieEnvironment);
        Assert.Equal(BowireHttpAuthScheme.Digest, options.HttpAuth!.Scheme);
        Assert.Null(options.Mtls);
        Assert.Equal(
            new Dictionary<string, string> { ["Accept"] = "application/json", ["Content-Type"] = "application/merge-patch+json" },
            headers);
    }

    [Fact]
    public void Markers_That_Do_Not_Parse_Leave_Their_Option_Unset_And_Stay_Off_The_Wire()
    {
        var (options, headers) = RestConnectionOptions.Resolve(new Dictionary<string, string>
        {
            [RestInvoker.AwsSigV4MarkerKey] = "{not json",
            [CookieJar.MarkerKey] = "",
            ["X-Trace"] = "1",
        });

        Assert.Null(options.AwsSigV4);
        Assert.Null(options.CookieEnvironment);
        Assert.Equal(new Dictionary<string, string> { ["X-Trace"] = "1" }, headers);
    }
}
