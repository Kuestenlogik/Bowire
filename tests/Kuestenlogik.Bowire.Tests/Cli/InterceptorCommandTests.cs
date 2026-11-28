// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Net;
using Kuestenlogik.Bowire.App;

namespace Kuestenlogik.Bowire.Tests.Cli;

/// <summary>
/// Smoke test for the <c>bowire interceptor</c> CLI subcommand (#307 —
/// Phase C of #153). Mirrors <see cref="Proxy.ProxyCommandTests"/>: boots
/// on dynamic ports, exercises the validation paths, and asserts the
/// graceful shutdown / port-collision branches return the expected exit
/// codes so a CI shell can branch on them.
/// </summary>
public sealed class InterceptorCommandTests
{
    [Fact]
    public async Task RunAsync_NullOptions_Throws()
    {
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await InterceptorCommand.RunAsync(null!, cancellationToken: ct));
    }

    [Fact]
    public async Task RunAsync_MissingUpstream_ReturnsUsageError()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await InterceptorCommand.RunAsync(
            new InterceptorCommand.InterceptorOptions { Upstream = "" },
            stdout, stderr, ct);
        Assert.Equal(64, code);
        Assert.Contains("--upstream is required", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_InvalidUpstreamScheme_ReturnsUsageError()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await InterceptorCommand.RunAsync(
            new InterceptorCommand.InterceptorOptions { Upstream = "ftp://example.com" },
            stdout, stderr, ct);
        Assert.Equal(64, code);
    }

    [Fact]
    public async Task RunAsync_BadListen_ReturnsUsageError()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await InterceptorCommand.RunAsync(
            new InterceptorCommand.InterceptorOptions
            {
                Upstream = "http://localhost:9999",
                Listen = "not-a-host-port",
            },
            stdout, stderr, ct);
        Assert.Equal(64, code);
    }

    [Fact]
    public async Task RunAsync_StartsOnDynamicPortsAndExitsGracefully()
    {
        // Stops once the command says it is listening, not after a fixed time:
        // a timer that fires during the bind tests the machine's load.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var stdout = new ReadyWriter("press Ctrl-C to stop", cts);
        using var stderr = new StringWriter();

        var options = new InterceptorCommand.InterceptorOptions
        {
            Upstream = "http://127.0.0.1:9", // discard service — never accepts
            Listen = "127.0.0.1:0",
            ApiPort = 0,
            Capacity = 10,
        };
        var code = await InterceptorCommand.RunAsync(options, stdout, stderr, cts.Token);
        Assert.True(code == 0, $"exit {code}: {stderr}");
        Assert.Contains("edge listening on", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_CancelledBeforeItFinishesStarting_StillExitsCleanly()
    {
        // A stop before the listeners are up is the same event as one after:
        // exit 0, no exception for the caller to render.
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var options = new InterceptorCommand.InterceptorOptions
        {
            Upstream = "http://127.0.0.1:9",
            Listen = "127.0.0.1:0",
            ApiPort = 0,
            Capacity = 10,
        };
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await InterceptorCommand.RunAsync(options, stdout, stderr, cts.Token);
        Assert.True(code == 0, $"exit {code}: {stderr}");
    }

    /// <summary>Cancels <paramref name="cts"/> when a line containing <paramref name="ready"/> is written.</summary>
    private sealed class ReadyWriter(string ready, CancellationTokenSource cts) : StringWriter(CultureInfo.InvariantCulture)
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value?.Contains(ready, StringComparison.Ordinal) == true) cts.Cancel();
        }

        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task RunAsync_ApiPortInUse_ReturnsErrorCode1()
    {
        var ct = TestContext.Current.CancellationToken;
        using var blocker = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var occupied = ((IPEndPoint)blocker.LocalEndpoint).Port;

        var options = new InterceptorCommand.InterceptorOptions
        {
            Upstream = "http://127.0.0.1:9",
            Listen = "127.0.0.1:0",
            ApiPort = occupied,
            Capacity = 10,
        };
        var code = await InterceptorCommand.RunAsync(options, cancellationToken: ct);
        Assert.Equal(1, code);
    }

    [Theory]
    [InlineData("127.0.0.1:8080", "127.0.0.1", 8080)]
    [InlineData("0.0.0.0:9000", "0.0.0.0", 9000)]
    [InlineData(":8080", "127.0.0.1", 8080)]
    public void TryParseListen_ValidValues_Parse(string raw, string expectedHost, int expectedPort)
    {
        Assert.True(InterceptorCommand.TryParseListen(raw, out var addr, out var port, out _));
        Assert.Equal(IPAddress.Parse(expectedHost), addr);
        Assert.Equal(expectedPort, port);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no-colon")]
    [InlineData("host:not-a-number")]
    [InlineData("999.999.999.999:8080")]
    [InlineData("127.0.0.1:99999")]
    public void TryParseListen_InvalidValues_Fail(string raw)
    {
        Assert.False(InterceptorCommand.TryParseListen(raw, out _, out _, out var error));
        Assert.NotEmpty(error);
    }
}
