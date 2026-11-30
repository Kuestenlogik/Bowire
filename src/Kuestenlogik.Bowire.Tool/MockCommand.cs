// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.App.Cli;
using Kuestenlogik.Bowire.App.Configuration;
using Kuestenlogik.Bowire.App.Plugins;
using Kuestenlogik.Bowire.Mock;
using Kuestenlogik.Bowire.Mock.Chaos;
using Kuestenlogik.Bowire.Mock.Loading;
using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.PluginLoading;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// Handler for the <c>bowire mock</c> CLI subcommand — spins up a standalone
/// <see cref="MockServer"/> that replays a Bowire recording (or synthesises
/// one from an OpenAPI schema) as a real HTTP endpoint. CLI flags, env vars,
/// and <c>appsettings.json</c> (section <c>Bowire:Mock</c>) all feed the
/// same <see cref="MockCliOptions"/> binding — see
/// <c>BowireCli</c>.
/// </summary>
internal static class MockCommand
{
    // internal: tests swap this with a canned installer so the auto-install
    // path can be exercised without ever reaching nuget.org. Default
    // forwards to PluginManager.InstallAsync exactly as the old inline
    // call did.
    internal static Func<string, string?, IReadOnlyList<string>?, CancellationToken, Task<int>> AutoInstallInvoker { get; set; }
        = (packageId, pluginDir, sources, ct) =>
            PluginManager.InstallAsync(packageId, version: null, pluginDir, sources, ct: ct);

    public static async Task<int> RunAsync(MockCliOptions cli, IBowirePluginLoader plugins, TextWriter? stdout = null, TextWriter? stderr = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cli);
        ArgumentNullException.ThrowIfNull(plugins);
        var io = CommandIo.Resolve(stdout, stderr);

        var hasRecording = !string.IsNullOrEmpty(cli.RecordingPath);
        var hasSchema = !string.IsNullOrEmpty(cli.SchemaPath);
        var hasGrpcSchema = !string.IsNullOrEmpty(cli.GrpcSchemaPath);
        var hasGraphQlSchema = !string.IsNullOrEmpty(cli.GraphQlSchemaPath);
        ChaosOptions chaos;
        try
        {
            chaos = string.IsNullOrEmpty(cli.Chaos) ? new ChaosOptions() : ChaosOptions.Parse(cli.Chaos);
        }
        catch (FormatException ex)
        {
            await io.Err.WriteLineAsync("bowire mock: " + ex.Message).ConfigureAwait(false);
            return 2;
        }

        FaultRuleSet faults;
        try
        {
            faults = string.IsNullOrEmpty(cli.FaultsPath)
                ? new FaultRuleSet()
                : FaultRuleSet.LoadJson(await File.ReadAllTextAsync(cli.FaultsPath, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            await io.Err.WriteLineAsync("bowire mock: --faults: " + ex.Message).ConfigureAwait(false);
            return 2;
        }

        MockConfiguration? mockConfig = null;
        try
        {
            if (!string.IsNullOrEmpty(cli.MockConfigPath))
            {
                mockConfig = MockConfiguration.Parse(
                    await File.ReadAllTextAsync(cli.MockConfigPath, ct).ConfigureAwait(false));
                // #1096 — a route without its bucket, or two buckets of one
                // name, is a mistake in the file: say so before starting.
                _ = new Kuestenlogik.Bowire.Mock.State.MockCrudRoutes(
                    new Kuestenlogik.Bowire.Mock.State.MockBucketStore(mockConfig.Buckets), mockConfig.CrudRoutes);
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            await io.Err.WriteLineAsync("bowire mock: --mock-config: " + ex.Message).ConfigureAwait(false);
            return 2;
        }

        // #1103 — the configuration's auth block guards the mock as it does in
        // the workbench. --require-auth is the flag form of the same thing, so
        // naming a requirement both ways is a usage error, not a silent pick.
        MockAuthGate authGate;
        if (!string.IsNullOrEmpty(cli.RequireAuth) && mockConfig?.Auth is { Required: true })
        {
            await io.Err.WriteLineAsync(
                "bowire mock: --require-auth and the auth block of --mock-config both name an auth requirement; keep one.").ConfigureAwait(false);
            return 2;
        }
        try
        {
            authGate = !string.IsNullOrEmpty(cli.RequireAuth)
                ? MockAuthGate.RequireBearer(cli.RequireAuth)
                : MockAuthGate.FromConfiguration(mockConfig, new Kuestenlogik.Bowire.App.Cli.WorkbenchAuthRecordingResolver(), workspaceId: null);
        }
        catch (InvalidOperationException ex)
        {
            await io.Err.WriteLineAsync("bowire mock: --mock-config: " + ex.Message).ConfigureAwait(false);
            return 2;
        }

        var sourceCount = (hasRecording ? 1 : 0) + (hasSchema ? 1 : 0)
            + (hasGrpcSchema ? 1 : 0) + (hasGraphQlSchema ? 1 : 0);
        // #1096 — a --mock-config with CRUD routes is a mock of its own.
        var crudOnly = sourceCount == 0 && mockConfig is { CrudRoutes.Count: > 0 };
        if (sourceCount != 1 && !crudOnly)
        {
            await io.Err.WriteLineAsync(
                sourceCount == 0
                    ? "bowire mock: one of --recording <path>, --schema <path>, --grpc-schema <path>, or --graphql-schema <path> is required, or a --mock-config with CRUD routes."
                    : "bowire mock: --recording, --schema, --grpc-schema, and --graphql-schema are mutually exclusive — pick one.").ConfigureAwait(false);
            await io.Err.WriteLineAsync(BowireLocale.T("cli.help.hint", ("command", "bowire mock"))).ConfigureAwait(false);
            return 2;
        }
        // #1098 — only an OpenAPI schema carries the resource shapes to derive from.
        if (cli.DeriveBuckets && !hasSchema)
        {
            await io.Err.WriteLineAsync(
                "bowire mock: --derive-buckets reads the resources of an OpenAPI schema; use it with --schema <path>.").ConfigureAwait(false);
            return 2;
        }


        try
        {
            // Load installed protocol plugins (if any) and pull their
            // mock-emitter contributions. Plugins that implement
            // `IBowireMockEmitter` (DIS, DDS, raw-UDP multicast, ...)
            // are discovered via the same ALC walk the workbench uses.
            // No-op when the plugin directory is empty.
            //
            // The directory comes from the injected loader, which is the
            // same instance Program.cs built from the real argv. This used
            // to rebuild the configuration from an EMPTY argument list,
            // so `bowire mock --plugin-dir X` structurally could not see
            // X — only appsettings and the environment reached it (#546).
            var pluginDir = plugins.Options.PluginDirectory;
            plugins.Load();
            var emitters = plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockEmitter>();
            var transportHosts = plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockTransportHost>();
            var schemaSources = plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockSchemaSource>();
            var liveSchemaHandlers = plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockLiveSchemaHandler>();
            var hostingExtensions = plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockHostingExtension>();

            // Plugin detection — only meaningful for recording-driven
            // mocks; schema-only modes (--schema / --grpc-schema /
            // --graphql-schema) don't reference protocols that need
            // plugin code.
            if (hasRecording)
            {
                var detection = await DetectMissingPluginsAsync(cli.RecordingPath!, cli.Select, ct);
                if (detection.Missing.Count > 0)
                {
                    if (cli.AutoInstall)
                    {
                        var ok = await TryAutoInstallAsync(detection.Missing, pluginDir, io, ct);
                        if (!ok) return 1;
                        // Reload plugins so the freshly-installed
                        // protocols show up in subsequent registry walks
                        // (this also reseats the emitter list for
                        // proactive replay).
                        plugins.Load();
                        emitters = plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockEmitter>();
                        transportHosts = plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockTransportHost>();
                        schemaSources = plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockSchemaSource>();
                        liveSchemaHandlers = plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockLiveSchemaHandler>();
                        hostingExtensions = plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockHostingExtension>();
                    }
                    else
                    {
                        PrintMissingPlugins(detection.Missing, io);
                        return 1;
                    }
                }
            }

            var options = new MockServerOptions
            {
                RecordingPath = cli.RecordingPath,
                SchemaPath = cli.SchemaPath,
                GrpcSchemaPath = cli.GrpcSchemaPath,
                GraphQlSchemaPath = cli.GraphQlSchemaPath,
                Host = cli.Host,
                Port = cli.Port,
                Https = cli.Https,
                HttpsPort = cli.HttpsPort,
                CertPath = cli.CertPath,
                CertPassword = cli.CertPassword,
                ProxyBaseUrl = cli.ProxyBaseUrl,
                ProxyRecordPath = cli.ProxyRecordPath,
                Select = cli.Select,
                Watch = !cli.NoWatch,
                Chaos = chaos,
                Faults = faults,
                // --stateful-once implies --stateful with wrap-around off;
                // either flag on its own is enough to enable stateful mode.
                Stateful = cli.Stateful || cli.StatefulOnce,
                StatefulWrapAround = !cli.StatefulOnce,
                CaptureMissPath = cli.CaptureMissPath,
                ReplaySpeed = cli.ReplaySpeed,
                ControlToken = cli.ControlToken,
                Loop = cli.Loop,
                LoopInterval = cli.LoopIntervalMs is { } ms
                    ? TimeSpan.FromMilliseconds(ms)
                    : null,
                Emitters = emitters,
                TransportHosts = transportHosts,
                SchemaSources = schemaSources,
                LiveSchemaHandlers = liveSchemaHandlers,
                HostingExtensions = hostingExtensions,
                MockConfig = mockConfig,
                MockConfigPath = string.IsNullOrEmpty(cli.MockConfigPath) ? null : Path.GetFullPath(cli.MockConfigPath),
                DeriveBuckets = cli.DeriveBuckets,
                Seed = cli.Seed,
                // #562: --require-auth <token> gates every HTTP/WebSocket mocked
                // request behind a matching bearer token (plugin transports —
                // MQTT/DIS/… — run on their own sockets and are not gated);
                // #1103: so does the auth block of --mock-config. Neither = no gate.
                AuthGate = authGate
                // TransportPorts left at default — per-transport ports
                // can be exposed as future CLI flags (e.g. --mqtt-port)
                // routed into this dictionary, but for now every host
                // picks its own default (MQTT plugin defaults to 1883)
                // or an OS-assigned port when 0 is configured.
            };

            await using var server = await MockServer.StartAsync(options, ct);

            // Graceful Ctrl+C: flip the cancellation token into the server
            // so it stops its Kestrel + watcher before the process exits.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            await server.WaitForShutdownAsync(cts.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        // Mock host run: WebApplication build + plugin transport starts —
        // unbounded failure surface. CLI semantics: report + exit 1.
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
#pragma warning restore CA1031
        {
            await io.Err.WriteLineAsync("bowire mock: " + ex.Message).ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>
    /// Load the recording, snapshot the loaded protocol ids, and
    /// compute the set of missing plugins. The recording load is
    /// paid for again inside <see cref="MockServer.StartAsync"/> —
    /// that's a single file read + JSON parse, deliberate trade-off
    /// to keep the detection layer free of any
    /// <see cref="MockServer"/> coupling.
    /// </summary>
    private static Task<DetectionResult> DetectMissingPluginsAsync(
        string recordingPath, string? select, CancellationToken ct)
    {
        _ = ct;
        var recording = RecordingLoader.Load(recordingPath, select);
        var registry = BowireProtocolRegistry.Discover();
        var loadedIds = registry.Protocols.Select(p => p.Id);
        var missing = MissingPluginDetector.Detect(recording, loadedIds);
        return Task.FromResult(new DetectionResult(missing));
    }

    /// <summary>
    /// Render a friendly multi-line error explaining which plugins
    /// the recording referenced but the host doesn't have, with the
    /// install command for each. <c>bowire plugin install …</c> is
    /// suggested first; the corresponding NuGet package id is shown
    /// as a fallback for embedded-host users.
    /// </summary>
    private static void PrintMissingPlugins(IReadOnlyList<MissingPlugin> missing, CommandIo io)
    {
        var word = missing.Count == 1 ? "protocol" : "protocols";
        io.ErrLine();
        io.ErrLine($"✗ Recording references {missing.Count} {word} whose plugin{(missing.Count == 1 ? " is" : "s are")} not installed:");
        foreach (var m in missing)
        {
            var pkg = m.SuggestedPackageId ?? "(unknown — third-party plugin?)";
            io.ErrLine($"    • {m.ProtocolId,-12} → {pkg}");
        }
        io.ErrLine();
        var resolvable = missing.Where(m => m.SuggestedPackageId is not null).ToList();
        if (resolvable.Count > 0)
        {
            io.ErrLine("  Install with:");
            foreach (var m in resolvable)
            {
                io.ErrLine($"    bowire plugin install {m.SuggestedPackageId}");
            }
            io.ErrLine();
            io.ErrLine("  Or re-run with --auto-install to fetch them now.");
        }
        else
        {
            io.ErrLine("  These protocol ids are not in Bowire's catalogue. If they're third-party");
            io.ErrLine("  plugins, install the matching NuGet package via `bowire plugin install`.");
        }
        io.ErrLine();
    }

    private sealed record DetectionResult(IReadOnlyList<MissingPlugin> Missing);

    /// <summary>
    /// Resolve and install every missing plugin that has a known NuGet
    /// package id. Returns true when all installs succeeded; false when
    /// any failed (or any of the missing protocols had no suggested
    /// package because they're third-party plugins outside Bowire's
    /// catalogue). Continues past per-package failures so the caller
    /// gets a complete tally before bailing.
    /// </summary>
    private static async Task<bool> TryAutoInstallAsync(
        IReadOnlyList<MissingPlugin> missing,
        string? pluginDir,
        CommandIo io,
        CancellationToken ct)
    {
        var unknown = missing.Where(m => m.SuggestedPackageId is null).ToList();
        if (unknown.Count > 0)
        {
            await io.Err.WriteLineAsync().ConfigureAwait(false);
            await io.Err.WriteLineAsync("✗ --auto-install can't help with these — they're not in Bowire's catalogue:").ConfigureAwait(false);
            foreach (var m in unknown) await io.Err.WriteLineAsync($"    • {m.ProtocolId}").ConfigureAwait(false);
            await io.Err.WriteLineAsync().ConfigureAwait(false);
            await io.Err.WriteLineAsync("  Install the matching NuGet package manually with:").ConfigureAwait(false);
            await io.Err.WriteLineAsync("    bowire plugin install <package-id>").ConfigureAwait(false);
            await io.Err.WriteLineAsync().ConfigureAwait(false);
            return false;
        }

        await io.Out.WriteLineAsync().ConfigureAwait(false);
        await io.Out.WriteLineAsync($"→ Installing {missing.Count} missing protocol plugin{(missing.Count == 1 ? "" : "s")}…").ConfigureAwait(false);
        var failures = 0;
        foreach (var m in missing)
        {
            // version=null + sources=null → InstallAsync uses the
            // default NuGet feed (nuget.org) plus whatever
            // appsettings/env-var configuration the host already has.
            // Routed through AutoInstallInvoker so tests can intercept.
            var exit = await AutoInstallInvoker(
                m.SuggestedPackageId!,
                pluginDir,
                null,
                ct);
            if (exit != 0) failures++;
        }
        await io.Out.WriteLineAsync().ConfigureAwait(false);
        if (failures > 0)
        {
            await io.Err.WriteLineAsync($"✗ {failures} of {missing.Count} install{(missing.Count == 1 ? "" : "s")} failed. See output above.").ConfigureAwait(false);
            await io.Err.WriteLineAsync().ConfigureAwait(false);
            return false;
        }
        await io.Out.WriteLineAsync($"✓ All {missing.Count} plugin{(missing.Count == 1 ? "" : "s")} installed. Continuing with mock startup…").ConfigureAwait(false);
        await io.Out.WriteLineAsync().ConfigureAwait(false);
        return true;
    }

}
