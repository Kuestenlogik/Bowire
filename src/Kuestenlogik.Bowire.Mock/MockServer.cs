// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Mock.Loading;
using Kuestenlogik.Bowire.Mocking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Mock;

/// <summary>
/// Standalone mock host used by the <c>bowire mock</c> CLI subcommand.
/// Spins up a minimal Kestrel pipeline with <c>UseBowireMock</c> mounted
/// at the root and no fallback service behind it, so unmatched requests
/// return <c>404</c> instead of falling through.
/// </summary>
/// <remarks>
/// <para>
/// Construct the server with <see cref="StartAsync"/>; it runs until
/// <see cref="WaitForShutdownAsync"/> returns or the instance is disposed.
/// Cancelling the cancellation token passed into <see cref="StartAsync"/>
/// is equivalent to <see cref="DisposeAsync"/>.
/// </para>
/// </remarks>
public sealed class MockServer : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly MockKestrelHostedService _kestrel;

    private MockServer(IHost host, MockKestrelHostedService kestrel, Chaos.FaultRuleSet faults, MockAuthGate authGate)
    {
        _host = host;
        _kestrel = kestrel;
        Faults = faults;
        AuthGate = authGate;
    }

    /// <summary>
    /// #562: the live auth gate — the same instance the request pipeline reads,
    /// so swapping <see cref="MockAuthGate.Current"/> on it toggles the 401
    /// requirement on a RUNNING mock (management endpoint / UI toggle) without
    /// a restart. Mirrors <see cref="Faults"/>.
    /// </summary>
    public MockAuthGate AuthGate { get; }

    /// <summary>
    /// Live fault-injection rules (#170) — the same instance the request
    /// pipeline reads, so swapping <see cref="Chaos.FaultRuleSet.Rules"/>
    /// on it re-configures a RUNNING mock (management endpoint / UI
    /// editor). Reference assignment is atomic; in-flight requests keep
    /// the list they already picked up.
    /// </summary>
    public Chaos.FaultRuleSet Faults { get; }

    /// <summary>
    /// The live mock request handler, captured after the pipeline is built
    /// (#404). Exposes per-stub CRUD for the management API. Null until the
    /// host has started building its pipeline.
    /// </summary>
    public MockHandler? Handler => _kestrel.Handler;

    /// <summary>
    /// TCP port the server is actually listening on. Equal to
    /// <see cref="MockServerOptions.Port"/> when the caller specified one;
    /// when the caller passed <c>0</c>, this returns the OS-assigned port
    /// picked at bind time. Useful for tests that don't want to race on
    /// a hard-coded port number.
    /// </summary>
    public int Port => _kestrel.BoundPort;

    /// <summary>
    /// Bound ports for every plugin-contributed transport host that
    /// started successfully. Keyed by
    /// <see cref="IBowireMockTransportHost.Id"/> — typical entries are
    /// <c>"mqtt"</c> (when the MQTT plugin is loaded and the recording
    /// has MQTT steps), <c>"amqp"</c>, etc.
    /// </summary>
    public IReadOnlyDictionary<string, int> TransportPorts => _kestrel.TransportPorts;

    /// <summary>
    /// #1161 — why a transport host that should have started did not, keyed
    /// like <see cref="TransportPorts"/>. The mock runs on without it; this
    /// says why its port is missing.
    /// </summary>
    public IReadOnlyDictionary<string, string> TransportFailures => _kestrel.TransportFailures;

    /// <summary>
    /// Build, start and return a running mock server. Throws on startup
    /// failure (invalid recording, port already in use, ...).
    /// </summary>
    public static async Task<MockServer> StartAsync(MockServerOptions options, CancellationToken ct)
    {
        var builder = Host.CreateApplicationBuilder(Kuestenlogik.Bowire.Hosting.BowireHostArgs.With());

        if (options.LoggerFactory is not null)
        {
            builder.Services.AddSingleton(options.LoggerFactory);
        }
        else
        {
            builder.Logging.ClearProviders();
            builder.Logging.AddSimpleConsole(fmt =>
            {
                fmt.TimestampFormat = "HH:mm:ss ";
                fmt.SingleLine = true;
            });
            builder.Logging.SetMinimumLevel(LogLevel.Information);
        }

        builder.Services.AddSingleton(options);
        // Register the hosted service as both IHostedService (so the host
        // starts it) and as itself (so MockServer can pull the bound-port
        // back out after Kestrel has chosen one).
        builder.Services.AddSingleton<MockKestrelHostedService>();
        builder.Services.AddSingleton<IHostedService>(sp =>
            sp.GetRequiredService<MockKestrelHostedService>());

        var host = builder.Build();
        try
        {
            await host.StartAsync(ct);
        }
        catch
        {
            // Startup failed — e.g. a malformed schema (#560's workbench paste
            // box routes that here), a busy port, or a bad recording. Dispose
            // the built host so its ServiceProvider + the SimpleConsole logger's
            // background processor thread don't leak; ownership hasn't reached
            // the returned MockServer yet. IHost is only IDisposable on the
            // interface; the concrete host is IAsyncDisposable.
            if (host is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            else
                host.Dispose();
            throw;
        }
        var kestrel = host.Services.GetRequiredService<MockKestrelHostedService>();
        return new MockServer(host, kestrel, options.Faults, options.AuthGate);
    }

    /// <summary>Block until the host shuts down (Ctrl+C, explicit stop).</summary>
    public Task WaitForShutdownAsync(CancellationToken ct) => _host.WaitForShutdownAsync(ct);

    /// <summary>Stops the mock's host and releases its listeners and services.</summary>
    public ValueTask DisposeAsync()
    {
        if (_host is IAsyncDisposable async) return async.DisposeAsync();
        _host.Dispose();
        return ValueTask.CompletedTask;
    }

    // Hosted service that boots the actual Kestrel pipeline once the outer
    // host has wired up DI. Separate from the builder flow so Kestrel's
    // IServer lives inside IHostedService.StartAsync / StopAsync semantics.
    private sealed class MockKestrelHostedService : IHostedService, IAsyncDisposable
    {
        private readonly MockServerOptions _options;
        private readonly ILoggerFactory _loggerFactory;
        private WebApplication? _app;
        private readonly List<IBowireMockEmitter> _startedEmitters = new();
        private readonly List<IBowireMockTransportHost> _startedTransports = new();
        private readonly Dictionary<string, int> _transportPorts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _transportFailures = new(StringComparer.OrdinalIgnoreCase);
        private System.Security.Cryptography.X509Certificates.X509Certificate2? _httpsCert;

        public MockKestrelHostedService(MockServerOptions options, ILoggerFactory loggerFactory)
        {
            _options = options;
            _loggerFactory = loggerFactory;
        }

        /// <summary>
        /// Port Kestrel actually bound — equal to <see cref="MockServerOptions.Port"/>
        /// when specified, or the OS-assigned port when the caller passed 0.
        /// Populated during <see cref="StartAsync"/> after the first listener
        /// is active.
        /// </summary>
        public int BoundPort { get; private set; }

        /// <summary>The mock request handler captured during pipeline build (#404).</summary>
        public MockHandler? Handler { get; private set; }

        /// <summary>
        /// Per-transport-id bound ports — populated as each
        /// <see cref="IBowireMockTransportHost"/> in
        /// <see cref="MockServerOptions.TransportHosts"/> reports its
        /// listener address back. Read by <see cref="MockServer.TransportPorts"/>.
        /// </summary>
        public IReadOnlyDictionary<string, int> TransportPorts => _transportPorts;

        /// <summary>Why a transport host failed to start. Read by <see cref="MockServer.TransportFailures"/>.</summary>
        public IReadOnlyDictionary<string, string> TransportFailures => _transportFailures;

        public async Task StartAsync(CancellationToken ct)
        {
            // Exactly one of RecordingPath / SchemaPath / GrpcSchemaPath /
            // GraphQlSchemaPath must be set — CLI and embedded API validate
            // this, but we guard here too so programmatic callers get a clean
            // error instead of a null dereference.
            var hasRecording = !string.IsNullOrEmpty(_options.RecordingPath);
            var hasSchema = !string.IsNullOrEmpty(_options.SchemaPath);
            var hasGrpcSchema = !string.IsNullOrEmpty(_options.GrpcSchemaPath);
            var hasGraphQlSchema = !string.IsNullOrEmpty(_options.GraphQlSchemaPath);
            var sourceCount = (hasRecording ? 1 : 0) + (hasSchema ? 1 : 0)
                + (hasGrpcSchema ? 1 : 0) + (hasGraphQlSchema ? 1 : 0);
            // #1096 — a configuration with CRUD routes is a mock of its own:
            // a small backend over its buckets, with no recording behind it.
            var crudOnly = sourceCount == 0 && _options.MockConfig is { CrudRoutes.Count: > 0 };
            if (sourceCount != 1 && !crudOnly)
            {
                throw new InvalidOperationException(
                    "MockServerOptions requires exactly one of RecordingPath, SchemaPath, GrpcSchemaPath, or GraphQlSchemaPath, or a MockConfig with CRUD routes.");
            }

            // Load (or synthesise) the recording up front so we can pick
            // the right Kestrel protocol level. Plaintext HTTP/2 and
            // HTTP/1.1 can't share a port without TLS+ALPN, so the mock
            // supports one or the other per port — any plugin-contributed
            // hosting extension that says RequiresHttp2 forces HTTP/2,
            // otherwise HTTP/1.1 stays curl-testable.
            //
            // Schema-only modes delegate to the matching plugin
            // contribution: openapi → Protocol.Rest, protobuf →
            // Protocol.Grpc, graphql → Protocol.GraphQL (live handler).
            BowireRecording recording;
            IBowireMockLiveSchemaHandler? liveSchemaHandler = null;
            if (hasGrpcSchema)
            {
                recording = await LoadFromSchemaAsync("protobuf", _options.GrpcSchemaPath!, ct).ConfigureAwait(false);
            }
            else if (hasSchema)
            {
                recording = await LoadFromSchemaAsync("openapi", _options.SchemaPath!, ct).ConfigureAwait(false);
            }
            else if (hasGraphQlSchema)
            {
                recording = await LoadFromSchemaAsync("graphql", _options.GraphQlSchemaPath!, ct).ConfigureAwait(false);
                liveSchemaHandler = _options.LiveSchemaHandlers.FirstOrDefault(h =>
                    string.Equals(h.Kind, "graphql", StringComparison.OrdinalIgnoreCase));
                if (liveSchemaHandler is not null)
                {
                    await liveSchemaHandler.LoadAsync(
                        _options.GraphQlSchemaPath!,
                        _loggerFactory.CreateLogger("Kuestenlogik.Bowire.Mock.LiveSchemaHandler"),
                        ct).ConfigureAwait(false);
                }
            }
            else if (crudOnly)
            {
                recording = new BowireRecording { Id = "crud", Name = "CRUD routes" };
            }
            else
            {
                recording = Loading.RecordingLoader.Load(_options.RecordingPath!, _options.Select);
            }

            // #558: apply the operator's per-field response overrides onto the
            // synthesised recording before it's served. No-op when no config is
            // set or it carries no field overrides. Only reaches the schema-only
            // modes — a recording-file mock mounts the middleware from disk below.
            if (_options.MockConfig is not null)
            {
                recording = MockConfigApplier.Apply(recording, _options.MockConfig);
            }

            // #1098 — the resources the OpenAPI schema makes obvious become
            // buckets with CRUD routes, under the operator's own.
            var mockConfig = _options.MockConfig;
            MockConfiguration? derived = null;
            if (_options.DeriveBuckets && hasSchema)
            {
                derived = State.MockBucketDerivation.Derive(recording.Steps);
                if (derived.CrudRoutes.Count > 0) mockConfig = State.MockBucketDerivation.Merge(mockConfig, derived);
                else derived = null;
            }

            var needsHttp2 = _options.HostingExtensions.Any(e => e.RequiresHttp2(recording));

            // #410: HTTPS listener. Source the cert once (supplied PFX/PEM, or a
            // fresh self-signed localhost cert) and keep it for the process
            // lifetime — disposed in DisposeAsync.
            if (_options.Https)
            {
                _httpsCert = string.IsNullOrEmpty(_options.CertPath)
                    ? MockDevCertificate.CreateSelfSigned()
                    : MockDevCertificate.Load(_options.CertPath, _options.CertPassword);
            }
            var bindPort = _options.Https ? (_options.HttpsPort ?? _options.Port) : _options.Port;

            var builder = WebApplication.CreateBuilder(Kuestenlogik.Bowire.Hosting.BowireHostArgs.With());

            builder.WebHost.ConfigureKestrel(opts =>
            {
                opts.Listen(System.Net.IPAddress.Parse(_options.Host), bindPort, lo =>
                {
                    lo.Protocols = needsHttp2
                        ? HttpProtocols.Http2
                        : HttpProtocols.Http1;
                    if (_httpsCert is not null) lo.UseHttps(_httpsCert);
                });
            });

            builder.Services.AddSingleton(_loggerFactory);

            // Hand the recording over to every plugin-contributed
            // hosting extension so it can register protocol-specific
            // services (gRPC ReflectionServiceImpl is the canonical
            // example). Extensions whose protocol isn't represented in
            // the recording typically no-op.
            foreach (var extension in _options.HostingExtensions)
            {
                extension.ConfigureServices(builder.Services, recording, _loggerFactory);
            }

            _app = builder.Build();

            // Explicit pipeline so endpoint routing (for gRPC Reflection)
            // and the mock middleware don't step on each other:
            //   UseRouting    → resolve the matched endpoint (if any)
            //   mock mw       → pass-through on specific-endpoint match,
            //                   otherwise try to replay the recording
            //   UseEndpoints  → dispatch the matched endpoint (reflection)
            //   app.Run       → terminal 404 for truly unmatched paths
            _app.UseRouting();
            // Enable the WebSocket middleware so Phase-2e duplex replays can
            // accept upgrade requests. Cheap enough to turn on unconditionally;
            // recordings without WS steps never trigger the upgrade path.
            _app.UseWebSockets();

            // #562: auth gate — 401 before ANY replay (including the GraphQL
            // live handler) when the current requirement demands a credential
            // the request doesn't present. The control surface
            // (/__bowire/mock/*) has its own token and is exempt.
            var authGate = _options.AuthGate;
            _app.Use(async (ctx, next) =>
            {
                // Exempt the control surface case-SENSITIVELY: MockHandler
                // short-circuits it with an Ordinal StartsWith, so a broader
                // (case-insensitive) exemption here would wave mixed-case
                // /__bowire/Mock/* paths past the gate that then fall through to
                // the replay matcher / forward-on-miss proxy unauthenticated.
                if (!ctx.Request.Path.StartsWithSegments("/__bowire/mock", StringComparison.Ordinal)
                    && !authGate.IsAuthorized(ctx))
                {
                    ctx.Response.StatusCode = 401;
                    ctx.Response.Headers["WWW-Authenticate"] = "Bearer";
                    ctx.Response.ContentType = "application/json; charset=utf-8";
                    await ctx.Response.WriteAsync(
                        "{\"error\":\"Authentication required.\"}", ctx.RequestAborted).ConfigureAwait(false);
                    return;
                }
                await next().ConfigureAwait(false);
            });

            // Two mount paths:
            //   - recording on disk: the file-path overload wires in the
            //     RecordingWatcher for hot-reload semantics.
            //   - schema-only: we already have the synthesised recording in
            //     memory; the in-memory overload skips watching. Re-starting
            //     the host reloads the schema.
            Action<MockOptions> configure = opts =>
            {
                opts.Watch = hasRecording && _options.Watch;
                opts.Select = _options.Select;
                opts.Matcher = _options.Matcher;
                opts.ReplaySpeed = _options.ReplaySpeed;
                opts.Chaos = _options.Chaos;
                opts.Faults = _options.Faults;
                opts.Stateful = _options.Stateful;
                opts.StatefulWrapAround = _options.StatefulWrapAround;
                opts.CaptureMissPath = _options.CaptureMissPath;
                opts.ControlToken = _options.ControlToken;
                opts.PassThroughOnMiss = false; // standalone host has nothing behind it
                opts.ProxyBaseUrl = _options.ProxyBaseUrl; // #407: forward-on-miss upstream
                opts.ProxyRecordPath = _options.ProxyRecordPath; // #430: record-through capture
                opts.RequestObserver = _options.RequestObserver;
                opts.MockConfig = mockConfig; // #1096: buckets and CRUD routes, #1098: derived ones
                opts.DerivedData = derived;
                opts.Seed = _options.Seed; // #1099
                opts.MockConfigPath = _options.MockConfigPath; // #1100: reload
                opts.OnHandlerCreated = h =>
                {
                    Handler = h; // #404: capture for per-stub CRUD
                    // #1109: the configuration's conditional rules become
                    // higher-priority stubs, as the workbench's live apply
                    // makes them. The baseline stays without them, so a later
                    // apply recomputes from it rather than stacking rules.
                    if (!hasRecording && mockConfig is { ConditionalRules.Count: > 0 } withRules)
                    {
                        h.ReplaceStubs(MockConfigApplier.ApplyToStubs(h.BaselineStubs(), withRules));
                    }
                };
            };

            // Live-schema handlers (GraphQL today) sit in front of the
            // recording-replay middleware — they own a specific request
            // shape end-to-end (POST /graphql) and return false for
            // everything else so downstream middleware still serves
            // health checks / reflection / etc.
            if (liveSchemaHandler is not null)
            {
                var captured = liveSchemaHandler;
                _app.Use(async (ctx, next) =>
                {
                    if (await captured.TryHandleAsync(ctx, ctx.RequestAborted).ConfigureAwait(false)) return;
                    await next().ConfigureAwait(false);
                });
            }

            if (hasRecording)
                _app.UseBowireMock(_options.RecordingPath!, configure);
            else
                _app.UseBowireMock(recording, configure);

            _app.UseEndpoints(endpoints =>
            {
                foreach (var extension in _options.HostingExtensions)
                {
                    extension.MapEndpoints(endpoints, recording);
                }
            });

            _app.Run(async ctx =>
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await ctx.Response.WriteAsync(
                    "{\"error\":\"No recorded step matches this request.\"}",
                    ctx.RequestAborted);
            });

            await _app.StartAsync(ct);

            // Read the bound port back from Kestrel's address feature — this
            // is the real listener address, which differs from _options.Port
            // when the caller passed 0 (OS-assigned).
            BoundPort = ResolveBoundPort(_app, _options.Port);

            var logger = _loggerFactory.CreateLogger<MockServer>();
            var sourceLabel =
                hasGraphQlSchema ? "graphql-schema:" + _options.GraphQlSchemaPath :
                hasGrpcSchema ? "grpc-schema:" + _options.GrpcSchemaPath :
                hasSchema ? "schema:" + _options.SchemaPath :
                crudOnly ? "crud-routes:" + _options.MockConfig!.CrudRoutes.Count :
                "recording:" + _options.RecordingPath;
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(
                    "Bowire mock listening on {Scheme}://{Host}:{Port} (source={Source}, steps={StepCount}, watch={Watch})",
                    _options.Https ? "https" : "http", _options.Host, BoundPort, sourceLabel,
                    recording.Steps.Count,
                    hasRecording && _options.Watch);
                if (derived is not null)
                {
                    logger.LogInformation(
                        "Derived buckets with CRUD routes from the schema: {Routes}",
                        string.Join(", ", derived.CrudRoutes.Select(r => r.Path + " → " + r.Bucket)));
                }
            }
            if (_options.DeriveBuckets && hasSchema && derived is null && logger.IsEnabled(LogLevel.Warning))
            {
                logger.LogWarning("--derive-buckets: the schema makes no resource obvious (a collection path and an item path under it over the same shape).");
            }

            // Plugin-contributed transport hosts — MQTT broker since the
            // plugin-isation refactor (was hardcoded here previously),
            // and any future broker / participant the user has loaded
            // via the plugin directory. Each host owns its own port; we
            // ask it whether the recording is relevant and start the
            // ones that say yes.
            await StartTransportHostsAsync(recording, logger, ct).ConfigureAwait(false);

            // Per-protocol replayability summary (#511) — silent
            // truncation used to read as "covered everything": a step
            // the matcher can never reach only surfaced as a request-
            // time no-match 404. Say it up front instead.
            LogReplayabilitySummary(recording, logger);

            // Plugin-contributed emitters (DIS, DDS, raw UDP, ...).
            // Each emitter inspects the recording, decides whether it
            // has relevant steps, and — if so — starts its own
            // transport. Failures are logged but don't abort startup:
            // a misconfigured DIS plugin shouldn't kill the mock's
            // REST replay.
            if (_options.Emitters.Count > 0)
            {
                var mockOptions = new MockOptions
                {
                    Watch = false,
                    Select = _options.Select,
                    Matcher = _options.Matcher,
                    ReplaySpeed = _options.ReplaySpeed,
                    Chaos = _options.Chaos,
                    Faults = _options.Faults,
                    Stateful = _options.Stateful,
                    StatefulWrapAround = _options.StatefulWrapAround,
                    CaptureMissPath = _options.CaptureMissPath,
                    ControlToken = _options.ControlToken,
                    Loop = _options.Loop,
                    LoopInterval = _options.LoopInterval,
                    PassThroughOnMiss = false
                };
                foreach (var emitter in _options.Emitters)
                {
                    // Plugin emitter StartAsync: 3rd-party transport
                    // (MQTT broker connect, Pulsar producer create, ...).
                    // One bad emitter must not abort the rest.
#pragma warning disable CA1031 // Do not catch general exception types
                    try
                    {
                        if (!emitter.CanEmit(recording)) continue;
                        await emitter.StartAsync(recording, mockOptions.ForEmitter(), logger, ct);
                        _startedEmitters.Add(emitter);
                        if (logger.IsEnabled(LogLevel.Information))
                        {
                            logger.LogInformation("mock-emitter started: {EmitterId}", emitter.Id);
                        }
                    }
                    catch (Exception ex)
#pragma warning restore CA1031
                    {
                        logger.LogWarning(ex, "mock-emitter '{EmitterId}' failed to start; skipping.", emitter.Id);
                    }
                }
            }
        }

        /// <summary>
        /// One log line per protocol group in the recording: how its
        /// steps replay, or a warning naming exactly why they can't.
        /// </summary>
        private void LogReplayabilitySummary(BowireRecording recording, ILogger logger)
        {
            foreach (var group in recording.Steps
                .GroupBy(s => string.IsNullOrEmpty(s.Protocol) ? "(none)" : s.Protocol.ToUpperInvariant())
                .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var protocol = group.Key;
                // Display label keeps the recording's own casing (protocol
                // ids are lower-case by convention) — CA1308 forbids
                // lower-casing the normalised key back.
                var display = group.Select(s => s.Protocol)
                    .FirstOrDefault(p => !string.IsNullOrEmpty(p)) ?? "(none)";
                var count = group.Count();
                // A plugin built on gRPC records under its own id and its
                // steps carry the wire bytes; they replay over gRPC like
                // any other, and the summary says so under their name.
                if (protocol != "GRPC" && group.All(Mocking.GrpcWire.IsGrpcStep))
                {
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        logger.LogInformation("steps[{Protocol}]: {Count} — carry gRPC wire bytes, replay over gRPC (HTTP/2)", display, count);
                    }
                    continue;
                }
                switch (protocol)
                {
                    case "GRPC":
                        var replayable = group.Count(s =>
                            !string.IsNullOrEmpty(s.ResponseBinary)
                            || s.ReceivedMessages is { Count: > 0 });
                        if (replayable == count)
                        {
                            if (logger.IsEnabled(LogLevel.Information))
                            {
                                logger.LogInformation("steps[grpc]: {Count} — replay over gRPC (HTTP/2)", count);
                            }
                        }
                        else
                            logger.LogWarning(
                                "steps[grpc]: {Missing}/{Count} have no responseBinary wire bytes — those cannot replay. Re-record with a current Bowire, or serve the contract schema-only via --grpc-schema.",
                                count - replayable, count);
                        break;

                    case "MQTT":
                        if (_transportPorts.TryGetValue("mqtt", out var mqttPort))
                        {
                            if (logger.IsEnabled(LogLevel.Information))
                            {
                                logger.LogInformation("steps[mqtt]: {Count} — replay via embedded broker on port {Port}", count, mqttPort);
                            }
                        }
                        else
                            logger.LogWarning(
                                "steps[mqtt]: {Count} — no MQTT broker started (MQTT plugin not loaded, or the steps carry nothing to replay) — those cannot replay.",
                                count);
                        break;

                    case "SOCKETIO":
                        if (logger.IsEnabled(LogLevel.Information))
                        {
                            logger.LogInformation("steps[socketio]: {Count} — replay on GET /socket.io/ upgrades", count);
                        }
                        break;

                    default:
                        var routed = group.Count(s => !string.IsNullOrEmpty(s.HttpPath) && !string.IsNullOrEmpty(s.HttpVerb));
                        if (routed == count)
                        {
                            if (logger.IsEnabled(LogLevel.Information))
                            {
                                logger.LogInformation(
                                    "steps[{Protocol}]: {Count} — replay on {Routes}",
                                    display, count,
                                    string.Join(", ", group.Select(s => $"{s.HttpVerb} {s.HttpPath}").Distinct(StringComparer.Ordinal)));
                            }
                        }
                        else
                        {
                            logger.LogWarning(
                                "steps[{Protocol}]: {Missing}/{Count} carry no HTTP routing (httpVerb + httpPath, or a serverUrl to derive them from) — those cannot replay.",
                                display, count - routed, count);
                        }
                        break;
                }
            }
        }

        private async Task<BowireRecording> LoadFromSchemaAsync(string kind, string path, CancellationToken ct)
        {
            var source = _options.SchemaSources.FirstOrDefault(s =>
                string.Equals(s.Kind, kind, StringComparison.OrdinalIgnoreCase));
            if (source is null)
            {
                var pluginHint = kind switch
                {
                    "openapi"  => "Kuestenlogik.Bowire.Protocol.Rest",
                    "protobuf" => "Kuestenlogik.Bowire.Protocol.Grpc",
                    "graphql"  => "Kuestenlogik.Bowire.Protocol.GraphQL",
                    _ => "(third-party plugin)"
                };
                throw new InvalidOperationException(
                    $"No IBowireMockSchemaSource registered for schema kind '{kind}'. " +
                    $"Install the matching plugin ({pluginHint}) or supply " +
                    $"MockServerOptions.SchemaSources programmatically.");
            }
            return await source.BuildAsync(path, ct).ConfigureAwait(false);
        }

        private async Task StartTransportHostsAsync(
            BowireRecording recording, ILogger logger, CancellationToken ct)
        {
            if (_options.TransportHosts.Count == 0) return;

            var bindIp = System.Net.IPAddress.Parse(_options.Host);
            foreach (var host in _options.TransportHosts)
            {
                if (!host.ShouldStart(recording)) continue;

                var requestedPort = _options.TransportPorts.TryGetValue(host.Id, out var p) ? p : 0;
                var ctx = new MockTransportContext(
                    Host: bindIp,
                    RequestedPort: requestedPort,
                    ReplaySpeed: _options.ReplaySpeed,
                    Loop: _options.Loop,
                    Logger: logger,
                    LoopInterval: _options.LoopInterval);

                try
                {
                    var bound = await host.StartAsync(recording, ctx, ct).ConfigureAwait(false);
                    _transportPorts[host.Id] = bound;
                    _startedTransports.Add(host);
                    if (logger.IsEnabled(LogLevel.Information))
                    {
                        logger.LogInformation(
                            "mock-transport started: id={Id} port={Port}", host.Id, bound);
                    }
                }
                // Plugin transport host StartAsync: 3rd-party socket bind,
                // protocol-specific handshake. Same isolation rule as
                // emitter starts above.
#pragma warning disable CA1031 // Do not catch general exception types
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    _transportFailures[host.Id] = $"{ex.GetType().Name}: {ex.Message}";
                    logger.LogWarning(ex,
                        "mock-transport '{Id}' failed to start; mock continues without it.", host.Id);
                }
            }
        }

        private static int ResolveBoundPort(WebApplication app, int requestedPort)
        {
            if (requestedPort > 0) return requestedPort;

            var addressFeature = app.Services
                .GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features
                .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>();
            var first = addressFeature?.Addresses.FirstOrDefault();
            if (first is null) return 0;

            // IServerAddressesFeature returns strings like "http://127.0.0.1:51234".
            var uri = new Uri(first);
            return uri.Port;
        }

        public async Task StopAsync(CancellationToken ct)
        {
            await DisposePluginEmittersAsync();
            await StopTransportHostsAsync(ct).ConfigureAwait(false);
            if (_app is not null) await _app.StopAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            await DisposePluginEmittersAsync();
            await StopTransportHostsAsync(CancellationToken.None).ConfigureAwait(false);
            if (_app is not null) await _app.DisposeAsync();
            _httpsCert?.Dispose();
        }

        private async Task StopTransportHostsAsync(CancellationToken ct)
        {
            if (_startedTransports.Count == 0) return;
            for (var i = _startedTransports.Count - 1; i >= 0; i--)
            {
                try { await _startedTransports[i].StopAsync(ct).ConfigureAwait(false); }
                catch { /* host owns cleanup; swallow to finish shutdown */ }
            }
            _startedTransports.Clear();
            _transportPorts.Clear();
            _transportFailures.Clear();
        }

        private async Task DisposePluginEmittersAsync()
        {
            if (_startedEmitters.Count == 0) return;
            // Dispose in reverse order of startup so later emitters
            // that may depend on earlier ones see the right lifetime.
            for (var i = _startedEmitters.Count - 1; i >= 0; i--)
            {
                try { await _startedEmitters[i].DisposeAsync(); }
                catch { /* emitters own cleanup; swallow to finish host shutdown */ }
            }
            _startedEmitters.Clear();
        }
    }
}
