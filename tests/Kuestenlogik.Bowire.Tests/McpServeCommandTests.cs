// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Kuestenlogik.Bowire.App;
using Kuestenlogik.Bowire.Mcp;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// Tests the bind-value dispatch in <c>McpServeCommand.RunAsync</c>.
/// The two happy paths (stdio + http) normally launch a real host;
/// here we swap the internal runner seams so the dispatch + options
/// configuration can be exercised without ever binding stdin/stdout or
/// a TCP port. The unknown-bind error path remains a fast validation
/// unit.
/// </summary>
[Collection(McpServeCommandTests.CollectionName)]
public sealed class McpServeCommandTests
{
    public const string CollectionName = "McpServeCommandSerial";

    [Fact]
    public async Task RunAsync_UnknownBind_ReturnsUsageExit()
    {
        var rc = await McpServeCommand.RunAsync(
            bind: "nonsense",
            port: 5081,
            allowArbitraryUrls: false,
            noEnvAllowlist: false,
            stdout: TextWriter.Null, stderr: TextWriter.Null,
            ct: TestContext.Current.CancellationToken);
        Assert.Equal(2, rc);
    }

    [Fact]
    public async Task RunAsync_EmptyBind_ReturnsUsageExit()
    {
        // Empty string also doesn't match either case in the switch.
        var rc = await McpServeCommand.RunAsync(
            bind: "",
            port: 5081,
            allowArbitraryUrls: false,
            noEnvAllowlist: false,
            stdout: TextWriter.Null, stderr: TextWriter.Null,
            ct: TestContext.Current.CancellationToken);
        Assert.Equal(2, rc);
    }

    [Fact]
    public async Task RunAsync_StdioBind_RoutesToStdioRunnerWithConfiguredOptions()
    {
        var prevStdio = McpServeCommand.StdioRunner;
        var prevHttp = McpServeCommand.HttpRunner;
        McpServeCommand.McpServeConfig? seen = null;
        var httpCalls = 0;
        try
        {
            McpServeCommand.StdioRunner = (cfg, _) => { seen = cfg; return Task.FromResult(7); };
            McpServeCommand.HttpRunner = (_, _) => { httpCalls++; return Task.FromResult(99); };

            var rc = await McpServeCommand.RunAsync(
                bind: "stdio",
                port: 5081,
                allowArbitraryUrls: true,
                noEnvAllowlist: true,
                ct: TestContext.Current.CancellationToken);

            Assert.Equal(7, rc);
            Assert.Equal(0, httpCalls);
            Assert.NotNull(seen);
            Assert.Equal(5081, seen!.Port);
            Assert.True(seen.AllowArbitraryUrls);
            Assert.True(seen.NoEnvAllowlist);

            // ConfigureOptions closes over the typed inputs — apply it to
            // a fresh BowireMcpOptions instance and verify the projection.
            var opts = new BowireMcpOptions();
            seen.ConfigureOptions(opts);
            Assert.True(opts.AllowArbitraryUrls);
            Assert.False(opts.LoadAllowlistFromEnvironments); // noEnvAllowlist=true ⇒ Load=false
        }
        finally
        {
            McpServeCommand.StdioRunner = prevStdio;
            McpServeCommand.HttpRunner = prevHttp;
        }
    }

    [Fact]
    public async Task RunAsync_Hands_The_Plugins_Mock_Sources_To_The_Mcp_Host()
    {
        // #1105 — bowire.mock.start starts a schema mock with the same
        // sources `bowire mock --schema` takes from the plugin loader.
        var prevStdio = McpServeCommand.StdioRunner;
        McpServeCommand.McpServeConfig? seen = null;
        try
        {
            McpServeCommand.StdioRunner = (cfg, _) => { seen = cfg; return Task.FromResult(0); };

            await McpServeCommand.RunAsync(bind: "stdio", port: null, allowArbitraryUrls: false, noEnvAllowlist: true,
                plugins: Plugins.TestPluginLoaders.None(), ct: TestContext.Current.CancellationToken);

            Assert.Contains(seen!.MockSources!.SchemaSources, s => s.Kind == "openapi");
        }
        finally
        {
            McpServeCommand.StdioRunner = prevStdio;
        }
    }

    [Fact]
    public async Task RunAsync_HttpBind_PortPassed_IsMarkedExplicit()
    {
        // #635 — only a port the operator named may override the address
        // ASP.NET was configured with, so the provenance has to survive the
        // trip from the command line into the host.
        var seen = await CaptureHttpConfig(port: 6543);

        Assert.Equal(6543, seen.Port);
        Assert.True(seen.PortExplicit);
    }

    [Fact]
    public async Task RunAsync_HttpBind_NoPort_DefaultsWithoutClaimingItWasChosen()
    {
        var seen = await CaptureHttpConfig(port: null);

        // The default still applies — a plain `bowire mcp serve --bind http`
        // is unchanged — but it does not pretend to be a decision, which is
        // what let the old code discard ASPNETCORE_URLS.
        Assert.Equal(McpServeCommand.DefaultHttpPort, seen.Port);
        Assert.False(seen.PortExplicit);
    }

    [Fact]
    public async Task RunAsync_HttpBind_PortRepeatingTheDefault_IsStillExplicit()
    {
        // Indistinguishable from the default by value; distinguishable only
        // because the option is nullable. Someone who types 5081 means it.
        var seen = await CaptureHttpConfig(port: McpServeCommand.DefaultHttpPort);

        Assert.True(seen.PortExplicit);
    }

    private static async Task<McpServeCommand.McpServeConfig> CaptureHttpConfig(int? port)
    {
        var prevHttp = McpServeCommand.HttpRunner;
        McpServeCommand.McpServeConfig? seen = null;
        try
        {
            McpServeCommand.HttpRunner = (cfg, _) => { seen = cfg; return Task.FromResult(0); };

            await McpServeCommand.RunAsync(
                bind: "http",
                port: port,
                allowArbitraryUrls: false,
                noEnvAllowlist: false,
                ct: TestContext.Current.CancellationToken);
        }
        finally
        {
            McpServeCommand.HttpRunner = prevHttp;
        }

        Assert.NotNull(seen);
        return seen!;
    }

    [Fact]
    public async Task RunAsync_HttpBind_RoutesToHttpRunnerWithConfiguredOptions()
    {
        var prevStdio = McpServeCommand.StdioRunner;
        var prevHttp = McpServeCommand.HttpRunner;
        McpServeCommand.McpServeConfig? seen = null;
        var stdioCalls = 0;
        try
        {
            McpServeCommand.StdioRunner = (_, _) => { stdioCalls++; return Task.FromResult(99); };
            McpServeCommand.HttpRunner = (cfg, _) => { seen = cfg; return Task.FromResult(13); };

            var rc = await McpServeCommand.RunAsync(
                bind: "http",
                port: 6543,
                allowArbitraryUrls: false,
                noEnvAllowlist: false,
                ct: TestContext.Current.CancellationToken);

            Assert.Equal(13, rc);
            Assert.Equal(0, stdioCalls);
            Assert.NotNull(seen);
            Assert.Equal(6543, seen!.Port);
            Assert.False(seen.AllowArbitraryUrls);
            Assert.False(seen.NoEnvAllowlist);

            var opts = new BowireMcpOptions();
            seen.ConfigureOptions(opts);
            Assert.False(opts.AllowArbitraryUrls);
            Assert.True(opts.LoadAllowlistFromEnvironments); // noEnvAllowlist=false ⇒ Load=true
        }
        finally
        {
            McpServeCommand.StdioRunner = prevStdio;
            McpServeCommand.HttpRunner = prevHttp;
        }
    }

    [Fact]
    public async Task RunAsync_StdioBind_PropagatesRunnerReturn()
    {
        var prevStdio = McpServeCommand.StdioRunner;
        try
        {
            McpServeCommand.StdioRunner = (_, _) => Task.FromResult(42);
            var rc = await McpServeCommand.RunAsync("stdio", 0, false, false, ct: TestContext.Current.CancellationToken);
            Assert.Equal(42, rc);
        }
        finally
        {
            McpServeCommand.StdioRunner = prevStdio;
        }
    }

    [Fact]
    public async Task RunAsync_DefaultStdioRunner_PreCancelledTokenExitsCleanly()
    {
        // Drive the real DefaultServeStdio with a pre-cancelled token so
        // it sets up the host, hits the warning line (AllowArbitraryUrls
        // = true), then RunAsync(ct) trips the OperationCanceled catch
        // and returns 0.
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var rc = await McpServeCommand.RunAsync(
            bind: "stdio",
            port: 0,
            allowArbitraryUrls: true,
            noEnvAllowlist: false,
            stdout: TextWriter.Null, stderr: TextWriter.Null,
            ct: cts.Token);
        Assert.Equal(0, rc);
    }

    [Fact]
    public async Task RunAsync_DefaultHttpRunner_PreCancelledTokenExitsCleanly()
    {
        // DefaultServeHttp: builder.Build() + MapMcp run, then
        // app.RunAsync wrapped in WaitAsync(ct) trips immediately with
        // the pre-cancelled token, the catch calls StopAsync and we
        // return 0.
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var rc = await McpServeCommand.RunAsync(
            bind: "http",
            port: GetFreePort(),
            allowArbitraryUrls: true,
            noEnvAllowlist: true,
            stdout: TextWriter.Null, stderr: TextWriter.Null,
            ct: cts.Token);
        Assert.Equal(0, rc);
    }

    [Fact]
    public async Task RunAsync_DefaultHttpRunner_Port_In_Use_Ends_As_A_Message_Not_A_Stack_Trace()
    {
        // #730's third criterion. The port is the one thing the operator
        // chose, and a taken one used to end this command in an unhandled
        // IOException — the same shape the missing registry produced.
        //
        // Both loopback addresses have to be occupied: --port resolves to
        // "localhost", which Kestrel treats as 127.0.0.1 *and* [::1], and it
        // only gives up when neither can be had. A single wildcard listener
        // is not enough either — Windows lets a later socket bind the more
        // specific address underneath it.
        // On a host without IPv6 there is only 127.0.0.1 to occupy.
        var port = GetFreePort();
        using var v4 = new TcpListener(IPAddress.Loopback, port);
        using var v6 = Socket.OSSupportsIPv6 ? new TcpListener(IPAddress.IPv6Loopback, port) : null;
        v4.Start();
        v6?.Start();

        // A deadline of its own: if the bind ever succeeds again this test
        // must fail on the return code, not hang on a server that runs.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));

        using var stderr = new StringWriter();
        try
        {
            var rc = await McpServeCommand.RunAsync(
                bind: "http",
                port: port,
                allowArbitraryUrls: false,
                noEnvAllowlist: true,
                stdout: TextWriter.Null, stderr: stderr,
                ct: deadline.Token);

            Assert.Equal(2, rc);
            var text = stderr.ToString();
            Assert.Contains("cannot listen", text, StringComparison.Ordinal);
            // Names the port, so the operator knows which one to change.
            Assert.Contains(port.ToString(CultureInfo.InvariantCulture), text, StringComparison.Ordinal);
            // A message, not a stack trace.
            Assert.DoesNotContain("   at ", text, StringComparison.Ordinal);
        }
        finally
        {
            v4.Stop();
            v6?.Stop();
        }
    }

    private static int GetFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

[CollectionDefinition(McpServeCommandTests.CollectionName, DisableParallelization = true)]
#pragma warning disable CA1515 // xUnit collection definitions must be public.
#pragma warning disable CA1711 // Suffix "Collection" is xUnit convention.
public sealed class McpServeCommandTestsCollection { }
#pragma warning restore CA1711
#pragma warning restore CA1515
