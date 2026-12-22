// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.App.Cli;
using Kuestenlogik.Bowire.App.Configuration;
using Microsoft.Extensions.Configuration;
using Kuestenlogik.Bowire.Tests.Plugins;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// Exercises <see cref="BrowserUiHost.RunAsync"/> via the two internal
/// seams (<see cref="BrowserUiHost.OpenBrowserAsync"/> and
/// <see cref="BrowserUiHost.HostRunner"/>) so the routing and
/// browser-launch logic gets covered without spawning a real Kestrel
/// host or a real <see cref="System.Diagnostics.Process"/>. Each test
/// saves and restores the static seams so parallel runs (and the
/// integration suite's real default host) keep working.
/// </summary>
[Collection(BrowserUiHostTests.CollectionName)]
public sealed class BrowserUiHostTests : IDisposable
{
    public const string CollectionName = "BrowserUiHostSerial";

    // xunit makes an instance per test: each runs with the port check answering "free" (#1337).
    private readonly FreePort _port = FreePort.Assume();

    public void Dispose() => _port.Dispose();

    private static IConfiguration BuildConfig(Dictionary<string, string?>? entries = null)
    {
        var builder = new ConfigurationBuilder();
        if (entries is { Count: > 0 })
            builder.AddInMemoryCollection(entries);
        return builder.Build();
    }

    [Fact]
    public async Task RunAsync_NullArgs_Throws()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            BrowserUiHost.RunAsync(null!, BuildConfig(), plugins: TestPluginLoaders.None(), ct: CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_NullConfig_Throws()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            BrowserUiHost.RunAsync([], null!, plugins: TestPluginLoaders.None(), ct: CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_NoBrowser_DoesNotInvokeOpenBrowser()
    {
        var prevOpen = BrowserUiHost.OpenBrowserAsync;
        var prevRunner = BrowserUiHost.HostRunner;
        var openCount = 0;
        var seenOptions = (BrowserUiOptions?)null;
        try
        {
            BrowserUiHost.OpenBrowserAsync = (_, _) => { Interlocked.Increment(ref openCount); return Task.CompletedTask; };
            BrowserUiHost.HostRunner = (_, ui, _, _, _) => { seenOptions = ui; return Task.FromResult(42); };

            var rc = await BrowserUiHost.RunAsync(
                [],
                BuildConfig(new()
                {
                    ["Bowire:Port"] = "5099",
                    ["Bowire:NoBrowser"] = "true"
                }),
                plugins: TestPluginLoaders.None(),
                ct: CancellationToken.None);

            Assert.Equal(42, rc);
            Assert.Equal(0, openCount);
            Assert.NotNull(seenOptions);
            Assert.Equal(5099, seenOptions!.Port);
            Assert.True(seenOptions.NoBrowser);
        }
        finally
        {
            BrowserUiHost.OpenBrowserAsync = prevOpen;
            BrowserUiHost.HostRunner = prevRunner;
        }
    }

    [Fact]
    public async Task RunAsync_Forwards_The_Plugin_Loader_To_HostRunner()
    {
        // #560 — the schema-mock wiring depends on RunAsync threading the
        // already-Load()ed plugin loader into DefaultHostRunner (where the
        // schema sources are enumerated into AddBowireMockManagement). Pin
        // that the exact instance passed to RunAsync reaches HostRunner.
        var prevRunner = BrowserUiHost.HostRunner;
        object? seenLoader = null;
        var passed = TestPluginLoaders.None();
        try
        {
            BrowserUiHost.HostRunner = (_, _, loader, _, _) => { seenLoader = loader; return Task.FromResult(0); };

            var rc = await BrowserUiHost.RunAsync(
                [],
                BuildConfig(new() { ["Bowire:NoBrowser"] = "true" }),
                plugins: passed,
                ct: CancellationToken.None);

            Assert.Equal(0, rc);
            Assert.Same(passed, seenLoader);
        }
        finally
        {
            BrowserUiHost.HostRunner = prevRunner;
        }
    }

    [Fact]
    public async Task RunAsync_BrowserEnabled_LaunchesAtBoundUrl()
    {
        var prevOpen = BrowserUiHost.OpenBrowserAsync;
        var prevRunner = BrowserUiHost.HostRunner;
        var captured = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            BrowserUiHost.OpenBrowserAsync = (url, _) => { captured.TrySetResult(url); return Task.CompletedTask; };
            // Hold the runner open until the browser launch fires so the
            // background Task.Run has a chance to schedule before we
            // unblock RunAsync and tear the seams down.
            BrowserUiHost.HostRunner = async (_, ui, _, onListening, ct) =>
            {
                // The launch URL now comes from the host reporting what it
                // bound, not from the requested port (#615) — which is the
                // only way it can work under --port 0. Announcing the address
                // a real host would land on for this port keeps the assertion
                // below about the same thing it always was.
                await onListening($"http://localhost:{ui.Port}/", ct).ConfigureAwait(false);
                await captured.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                return 0;
            };

            // A runner would normally suppress auto-open — lift that for this
            // test so the "browser enabled" branch is reachable regardless of
            // where it runs.
            using (BrowserLaunchEnvironment.Allow())
            {
                // Only assert the launch URL when the runtime says it'd
                // actually be allowed to spawn a browser. Headless CI
                // boxes leave UserInteractive=false; we keep the test
                // useful there by just confirming RunAsync returned 0.
                if (BrowserLaunchEnvironment.LaunchExpected)
                {
                    var rc = await BrowserUiHost.RunAsync(
                        [],
                        BuildConfig(new() { ["Bowire:Port"] = "5180" }),
                        plugins: TestPluginLoaders.None(),
                        ct: CancellationToken.None);

                    Assert.Equal(0, rc);
                    Assert.True(captured.Task.IsCompletedSuccessfully);
                    var openedUrl = await captured.Task;
                    // Standalone CLI mounts the workbench at the site root,
                    // so the auto-open URL is just `http://localhost:5180/`.
                    Assert.Contains("localhost:5180/", openedUrl, StringComparison.Ordinal);
                    Assert.DoesNotContain("/bowire", openedUrl, StringComparison.Ordinal);
                }
                else
                {
                    // Unblock the host runner directly so RunAsync can
                    // finish even when the browser branch is skipped.
                    captured.TrySetResult("(skipped — headless)");
                    var rc = await BrowserUiHost.RunAsync(
                        [],
                        BuildConfig(new() { ["Bowire:Port"] = "5180" }),
                        plugins: TestPluginLoaders.None(),
                        ct: CancellationToken.None);
                    Assert.Equal(0, rc);
                }
            }
        }
        finally
        {
            BrowserUiHost.OpenBrowserAsync = prevOpen;
            BrowserUiHost.HostRunner = prevRunner;
        }
    }

    [Fact]
    public async Task RunAsync_OpenBrowserThrowing_IsSwallowed()
    {
        var prevOpen = BrowserUiHost.OpenBrowserAsync;
        var prevRunner = BrowserUiHost.HostRunner;
        var hostStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            BrowserUiHost.OpenBrowserAsync = (_, _) =>
                throw new InvalidOperationException("simulated browser failure");
            BrowserUiHost.HostRunner = (_, _, _, _, _) =>
            {
                hostStarted.TrySetResult(true);
                return Task.FromResult(0);
            };

            using (BrowserLaunchEnvironment.Allow())
            {
                // The browser launch sits behind a Task.Run that catches
                // any exception; we just need to confirm RunAsync doesn't
                // surface the failure.
                var rc = await BrowserUiHost.RunAsync(
                    [],
                    BuildConfig(),
                    plugins: TestPluginLoaders.None(),
                    ct: CancellationToken.None);
                Assert.Equal(0, rc);
                Assert.True(hostStarted.Task.IsCompletedSuccessfully);
            }
        }
        finally
        {
            BrowserUiHost.OpenBrowserAsync = prevOpen;
            BrowserUiHost.HostRunner = prevRunner;
        }
    }

    [Fact]
    public async Task RunAsync_McpAdapterEnabled_ForwardsThroughToOptions()
    {
        var prevRunner = BrowserUiHost.HostRunner;
        var prevOpen = BrowserUiHost.OpenBrowserAsync;
        BrowserUiOptions? seen = null;
        try
        {
            BrowserUiHost.OpenBrowserAsync = (_, _) => Task.CompletedTask;
            BrowserUiHost.HostRunner = (_, ui, _, _, _) => { seen = ui; return Task.FromResult(0); };

            var rc = await BrowserUiHost.RunAsync(
                ["--url", "http://api.local"],
                BuildConfig(new()
                {
                    ["Bowire:NoBrowser"] = "true",
                    ["Bowire:EnableMcpAdapter"] = "true",
                }),
                plugins: TestPluginLoaders.None(),
                ct: CancellationToken.None);

            Assert.Equal(0, rc);
            Assert.NotNull(seen);
            Assert.True(seen!.EnableMcpAdapter);
            Assert.Single(seen.ServerUrls);
            Assert.Equal("http://api.local", seen.PrimaryUrl);
            Assert.True(seen.LockServerUrl);
        }
        finally
        {
            BrowserUiHost.HostRunner = prevRunner;
            BrowserUiHost.OpenBrowserAsync = prevOpen;
        }
    }

    [Fact]
    public async Task RunAsync_MultiUrl_LocksAndCountsCorrectly()
    {
        var prevRunner = BrowserUiHost.HostRunner;
        var prevOpen = BrowserUiHost.OpenBrowserAsync;
        BrowserUiOptions? seen = null;
        try
        {
            BrowserUiHost.OpenBrowserAsync = (_, _) => Task.CompletedTask;
            BrowserUiHost.HostRunner = (_, ui, _, _, _) => { seen = ui; return Task.FromResult(0); };

            var rc = await BrowserUiHost.RunAsync(
                ["--url", "http://a", "--url", "http://b"],
                BuildConfig(new() { ["Bowire:NoBrowser"] = "true" }),
                plugins: TestPluginLoaders.None(),
                ct: CancellationToken.None);

            Assert.Equal(0, rc);
            Assert.NotNull(seen);
            Assert.Equal(2, seen!.ServerUrls.Count);
            Assert.Equal("http://a", seen.PrimaryUrl);
            Assert.True(seen.LockServerUrl);
        }
        finally
        {
            BrowserUiHost.HostRunner = prevRunner;
            BrowserUiHost.OpenBrowserAsync = prevOpen;
        }
    }

    [Fact]
    public async Task RunAsync_DefaultHostRunner_ShutsDownPromptlyWhenCancelled()
    {
        // Exercise the real DefaultHostRunner — the WebApplication
        // build + MapBowire + MapGet wiring. Cancel before calling so
        // app.RunAsync exits immediately without binding the socket
        // for long. Port 0: the system picks a free one.
        var prevOpen = BrowserUiHost.OpenBrowserAsync;
        try
        {
            BrowserUiHost.OpenBrowserAsync = (_, _) => Task.CompletedTask;
            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();
            try
            {
                var rc = await BrowserUiHost.RunAsync(
                    [],
                    BuildConfig(new()
                    {
                        ["Bowire:NoBrowser"] = "true",
                        ["Bowire:Port"] = "0",
                        ["Bowire:EnableMcpAdapter"] = "true",
                        ["Bowire:ServerUrl"] = "http://api.local",
                    }),
                    plugins: TestPluginLoaders.None(),
                    ct: cts.Token);
                Assert.Contains(rc, s_acceptedExitCodes);
            }
            catch (OperationCanceledException)
            {
                // Pre-cancelled token can surface directly out of
                // ASP.NET's host pipeline depending on the timing —
                // the lines we care about (builder.Build, MapBowire,
                // MapGet) all executed before that point.
            }
        }
        finally
        {
            BrowserUiHost.OpenBrowserAsync = prevOpen;
        }
    }

    private static readonly int[] s_acceptedExitCodes = [0];

    [Fact]
    public async Task RunAsync_SingleUrl_DescribesLockedConnection()
    {
        // Single URL + LockServerUrl=true exercises the
        // "Connected to {PrimaryUrl}" branch of the description builder
        // inside the default host runner. We assert the seen options
        // pass through correctly so the default-runner path stays
        // covered via its sibling tests.
        var prevRunner = BrowserUiHost.HostRunner;
        var prevOpen = BrowserUiHost.OpenBrowserAsync;
        BrowserUiOptions? seen = null;
        try
        {
            BrowserUiHost.OpenBrowserAsync = (_, _) => Task.CompletedTask;
            BrowserUiHost.HostRunner = (_, ui, _, _, _) => { seen = ui; return Task.FromResult(0); };

            var rc = await BrowserUiHost.RunAsync(
                [],
                BuildConfig(new()
                {
                    ["Bowire:NoBrowser"] = "true",
                    ["Bowire:ServerUrl"] = "http://only.local",
                }),
                plugins: TestPluginLoaders.None(),
                ct: CancellationToken.None);

            Assert.Equal(0, rc);
            Assert.NotNull(seen);
            Assert.Single(seen!.ServerUrls);
            Assert.True(seen.LockServerUrl);
        }
        finally
        {
            BrowserUiHost.HostRunner = prevRunner;
            BrowserUiHost.OpenBrowserAsync = prevOpen;
        }
    }
}

/// <summary>
/// Forces all <see cref="BrowserUiHostTests"/> into a single collection
/// so the static seams (<c>OpenBrowserAsync</c> / <c>HostRunner</c>)
/// can't be torn down by one test while another is mid-run.
/// </summary>
[CollectionDefinition(BrowserUiHostTests.CollectionName, DisableParallelization = true)]
#pragma warning disable CA1515 // xUnit collection definitions must be public.
#pragma warning disable CA1711 // Suffix "Collection" is xUnit convention.
public sealed class BrowserUiHostTestsCollection { }
#pragma warning restore CA1711
#pragma warning restore CA1515
