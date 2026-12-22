// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.AgentHub;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kuestenlogik.Bowire;

/// <summary>
/// Top-level entry point for Bowire's REST surface — wires the index
/// HTML route and dispatches to per-feature endpoint extension methods
/// in <see cref="Kuestenlogik.Bowire.Endpoints"/>. This file used to host all
/// 17 endpoints in a single 1000-line block; the per-feature classes
/// (Discovery, Invoke, Channel, Upload, Environment, Auth) are easier
/// to navigate and let related records / helpers stay private to the
/// file that uses them.
/// </summary>
internal static class BowireApiEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints, BowireOptions options)
    {
        // Resolve a logger from the host's DI for one-shot startup messages
        // (mostly plugin-load failures from BowireProtocolRegistry). Falls
        // back to NullLogger if the host hasn't registered ILoggerFactory
        // (unusual for ASP.NET apps, but possible in minimal test hosts).
        // Per-request endpoint logging uses BowireEndpointHelpers.GetLogger
        // instead of a static field — see that method for the reasoning.
        var loggerFactory = endpoints.ServiceProvider.GetService<ILoggerFactory>();
        var startupLogger = loggerFactory?.CreateLogger("Kuestenlogik.Bowire") ?? NullLogger.Instance;

        // Discover protocols once at startup and hand the registry to the
        // helper class so every endpoint shares the same cached instance.
        // Plugins receive the app's service provider here so they can
        // resolve their own dependencies later.
        // Honour Bowire:DisabledPlugins (or options.DisabledPlugins
        // populated by the CLI's --disable-plugin flag) so a known-bad
        // plugin can be muted at host startup before its load path
        // ever runs.
        var registry = BowireProtocolRegistry.Discover(options.DisabledPlugins, startupLogger);
        foreach (var protocol in registry.Protocols)
        {
            protocol.Initialize(endpoints.ServiceProvider);

            // Let plugins that implement IBowireProtocolServices map their
            // discovery endpoints (e.g. gRPC Reflection). This is the Map-phase
            // counterpart to AddBowire()'s ConfigureServices calls.
            //
            // Only meaningful in Embedded mode: there, Bowire is mounted
            // inside the customer's gRPC / SignalR / whatever host, and the
            // plugin exposes that host's reflection / hub-list / etc. so the
            // workbench UI can introspect it through bowire's own endpoint.
            // In Standalone mode Bowire is the *client* — there's no host
            // surface to reflect, so calling MapGrpcReflectionService here
            // would just log a spurious "required services not registered"
            // warning on a no-op endpoint.
            if (options.Mode == BowireMode.Embedded && protocol is IBowireProtocolServices setup)
            {
                // Plugin MapDiscoveryEndpoints calls into 3rd-party
                // wiring — unbounded failure surface. A single bad plugin
                // must not abort host startup; log and continue.
#pragma warning disable CA1031 // Do not catch general exception types
                try { setup.MapDiscoveryEndpoints(endpoints); }
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    startupLogger.LogWarning(ex,
                        "Protocol plugin {Plugin} failed to map discovery endpoints",
                        protocol.Id);
                }
            }
        }
        BowireEndpointHelpers.SetRegistry(registry);
        endpoints.ServiceProvider.GetService<BowireHostRegistry>()?.Set(registry);
        endpoints.ServiceProvider.GetService<BowireHostRegistry>()?.SetOptions(options);

        // #680 — the host configuration's Bowire:Network:* layer (appsettings,
        // BOWIRE_Bowire__Network__*, the CLI flags) for every outbound connection.
        Net.BowireNetworkPolicy.UseConfiguration(
            endpoints.ServiceProvider.GetService<Microsoft.Extensions.Configuration.IConfiguration>());

        // #294 — Discover the rail + module contributions and merge in
        // any descriptors that the host registered explicitly via
        // services.AddBowireRail<T>() / AddBowireModule<T>(). Built once
        // per host startup (the catalogue is static for the lifetime of
        // the process) and handed to BowireHtmlGenerator so the JS
        // bundle's `__BOWIRE_CONFIG__.rails` / `.modules` seed renders
        // data-driven instead of from the old hardcoded JS arrays.
        var railRegistry = BowireRailRegistry.Discover(startupLogger);
        foreach (var rail in endpoints.ServiceProvider.GetServices<IBowireRailContribution>())
        {
            railRegistry.Register(rail);
        }
        var moduleRegistry = BowireModuleRegistry.Discover(startupLogger);
        foreach (var module in endpoints.ServiceProvider.GetServices<IBowireModuleContribution>())
        {
            moduleRegistry.Register(module);
        }
        BowireHtmlGenerator.SetContributions(railRegistry, moduleRegistry);

        // basePath is the URL fragment all routes are anchored under:
        //   • RoutePrefix = "bowire"  →  basePath = "/bowire"  (embedded default)
        //   • RoutePrefix = ""        →  basePath = ""         (standalone CLI: workbench at root)
        // Pre-computing it once (vs. re-formatting per-route with
        // `$"/{prefix}"`) avoids the `"//api/..."` glitch when the prefix
        // collapses to empty.
        var trimmedPrefix = options.RoutePrefix.TrimStart('/').TrimEnd('/');
        var basePath = trimmedPrefix.Length == 0 ? string.Empty : "/" + trimmedPrefix;

        // Serve the HTML UI at the root of the prefix.
        var uiPath = basePath.Length == 0 ? "/" : basePath;
        endpoints.MapGet(uiPath, (HttpContext ctx) =>
        {
            // #625 — a nonce per response, carried on both inline script
            // blocks. The bundle and the config block are inline, so a policy
            // without it would serve an empty shell.
            var nonce = BowireResponseHeaders.NewNonce();
            BowireResponseHeaders.ApplyForDocument(
                ctx.Response, nonce, options.ContentSecurityPolicy);

            var html = BowireHtmlGenerator.GenerateIndexHtml(options, ctx.Request, nonce);
            return Results.Content(html, "text/html");
        }).ExcludeFromDescription();

        // All Bowire feature endpoints land inside one anonymous-named
        // route group ("") so the auth-provider gate below can apply
        // .RequireAuthorization(...) once and have it propagate to every
        // child route. The HTML UI route (mapped above) is *outside*
        // the group on purpose: the bootstrap HTML has to load before
        // the user can sign in.
        var bowireGroup = endpoints.MapGroup(string.Empty);

        // #625 — nosniff and friends on every Bowire response. A filter on the
        // group rather than host middleware: an embedded host owns its
        // pipeline, and adding headers to everything it serves would be
        // reaching outside our mount.
        bowireGroup.AddEndpointFilter(async (context, next) =>
        {
            BowireResponseHeaders.ApplyBaseline(context.HttpContext.Response);

            // The policy this request is served under, for the handler that
            // meets a redirect and has only the next URL in hand.
            Net.BowireTargetPolicyScope.Stamp(
                context.HttpContext, Net.BowireTargetPolicy.For(options, context.HttpContext.Request));

            // #640 — name the workspace for the rest of the call, so a plugin
            // asked for a setting inside DiscoverAsync knows whose it is. The
            // workspace arrives as a query parameter and the plugin contract
            // carries a URL and a token; this is the seam between them, and it
            // is the same trade tenancy makes.
            var scope = Endpoints.WorkspaceScopeQuery.From(context.HttpContext);
            using (Plugins.BowirePluginSettingsScope.Enter(scope.WorkspaceId, scope.StorageRoot))
            {
                return await next(context).ConfigureAwait(false);
            }
        });

        bowireGroup
            .MapBowireDiscoveryEndpoints(options, basePath)
            .MapBowireUploadEndpoints(options, basePath)
            .MapBowireEnvironmentEndpoints(options, basePath)
            // #311 - three route families left this chain for the packages
            // that own their UI, and arrive through the endpoint-contribution
            // seam further down: /api/flows (Flows), /api/recordings/* and
            // /api/recording/session/* (Recordings). Their stores stay in
            // core, where the CLI and the replay pipeline reach them.
            .MapBowireCollectionEndpoints(options, basePath)
            .MapBowireScriptSandboxEndpoints(basePath)
            .MapBowireMethodScriptEndpoints(basePath)
            .MapBowireMcpAppEndpoints(basePath)
            .MapBowireMcpAppHarnessEndpoints(basePath)
            .MapBowireParallelEndpoints(basePath, options)
            .MapBowirePresetEndpoints(basePath)
            .MapBowireMockConfigEndpoints(basePath, options)
            .MapBowireProjectEndpoints(basePath)
            .MapBowireLintEndpoints(basePath)
            .MapBowireNetworkEndpoints(basePath, options)
            .MapBowireReportEndpoints(basePath)
            .MapBowireSchemaChangeEndpoints(basePath)
            .MapBowireAuthEndpoints(options, basePath)
            .MapBowireWorkspaceEndpoints(basePath)
            .MapBowirePluginEndpoints(basePath)
            .MapBowireMigrationEndpoints(basePath)
            .MapBowireIdentityEndpoints(basePath)
            .MapBowireImpersonationEndpoints(basePath)
            .MapBowireSemanticsEndpoints(basePath)
            .MapBowireTraceEndpoints(basePath)
            .MapBowireSecurityEndpoints(basePath, options)
            // #311 - /api/help/* and /help/topic/{id} moved to
            // Kuestenlogik.Bowire.Help; they arrive through the seam below.
            .MapBowireCatalogueEndpoints(basePath);
        // The WebSocket form of bowire.invoke.v1.Invoke/Channel.
        Invocation.ChannelSocket.MapBowireChannelSocket(bowireGroup, options, basePath);

        // bowire.invoke.v1 with its transcoded routes under the base path. Its
        // services come from AddBowire; a host that maps Bowire without it gets
        // the workbench without calls, and says so at startup.
        if (endpoints.ServiceProvider.GetService<Grpc.AspNetCore.Server.IGrpcServiceActivator<Invocation.InvokeGrpcService>>() is not null)
        {
            (string.IsNullOrEmpty(basePath) ? bowireGroup : bowireGroup.MapGroup(basePath))
                .MapGrpcService<Invocation.InvokeGrpcService>();
        }
        else
        {
            AuthGateLog.InvokeServiceMissing(startupLogger);
        }

        // #128 - this Bowire as a hub (Bowire:Hub:Enabled) and/or as an
        // agent of one (Bowire:Agent:HubUrl). The hub's /hub/* surface sits
        // outside the workbench group: agents and catalogue readers are
        // machines with the hub token, not signed-in users.
        var config = endpoints.ServiceProvider.GetService<IConfiguration>();
        var hubEnabled = BowireHubEndpoints.IsEnabled(config);
        if (hubEnabled) endpoints.MapBowireHub();
        bowireGroup.MapBowireHubWorkbenchEndpoints(basePath, hubEnabled);
        StartAgent(endpoints.ServiceProvider, options, config, basePath, startupLogger);

        // #325 (v2.1) — Endpoint contributions discovered from sibling
        // packages. The Kuestenlogik.Bowire.Interceptor package
        // contributes /api/intercepted/* (+ /api/traffic/* alias) and
        // /api/tools/reverse-proxy/* via this seam; Core no longer
        // references the interceptor endpoint types directly. The
        // contributions land inside the auth-gated bowireGroup so
        // --token / IBowireAuthProvider gates them automatically.
        BowireHtmlGenerator.SetFeatures(DiscoverAndMapEndpointContributions(bowireGroup, basePath, startupLogger));

        // Apply the auth gate exactly once when an IBowireAuthProvider
        // is registered (AddBowireAuth resolved it from the
        // --auth-provider flag / Bowire:Auth:ProviderId config). Without
        // a registered provider Bowire stays open — same as today's
        // laptop default.
        var authProvider = endpoints.ServiceProvider.GetService<IBowireAuthProvider>();
        if (authProvider is not null)
        {
            bowireGroup.RequireAuthorization(BowireAuthPolicies.Default);
            AuthGateLog.GateActive(startupLogger, authProvider.Name, authProvider.Id);
        }
    }

    /// <summary>
    /// #128 - when a hub URL is configured, register with it once the host
    /// listens (the callback URL needs the bound address) and deregister
    /// when it stops.
    /// </summary>
    private static void StartAgent(IServiceProvider services, BowireOptions options, IConfiguration? config, string basePath, ILogger logger)
    {
        options.Agent.ApplyConfiguration(config);
        if (string.IsNullOrWhiteSpace(options.Agent.HubUrl)) return;
        var lifetime = services.GetService<IHostApplicationLifetime>();
        if (lifetime is null) return;
        var applicationName = services.GetService<IHostEnvironment>()?.ApplicationName;

        BowireAgentPublisher? publisher = null;
        lifetime.ApplicationStarted.Register(() =>
        {
            var callback = options.Agent.CallbackUrl
                ?? BowireAgentPublisher.DeriveCallbackUrl(
                    services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses.ToList() ?? [], basePath);
            if (callback is null)
            {
                AgentLog.NoCallback(logger);
                return;
            }
            var registration = BowireAgentPublisher.BuildRegistration(options, callback, applicationName);
            publisher = new BowireAgentPublisher(options.Agent, () => registration, logger);
            publisher.Start();
        });
        lifetime.ApplicationStopping.Register(() =>
        {
            publisher?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        });
    }

    /// <summary>
    /// #325 — Walk every loaded Kuestenlogik.Bowire.* assembly for
    /// public concrete <see cref="IBowireEndpointContribution"/>
    /// implementations, instantiate each via its parameterless ctor,
    /// and call <see cref="IBowireEndpointContribution.MapEndpoints"/>.
    /// Mirrors the rail / module / protocol-services discovery shape so
    /// sibling packages can splice endpoints into the workbench's auth-
    /// gated group without Core taking a compile-time reference on
    /// their types (the interceptor surface lives in
    /// <c>Kuestenlogik.Bowire.Interceptor</c> since v2.1; Core doesn't
    /// even see those types at build time).
    /// </summary>
    private static List<string> DiscoverAndMapEndpointContributions(
        IEndpointRouteBuilder bowireGroup, string basePath, ILogger startupLogger)
    {
        // #1065 — the feature ids of the contributions that mapped, for the page.
        var features = new List<string>();
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.FullName?.Contains("Bowire", StringComparison.Ordinal) == true))
        {
            Type[] types;
            try { types = assembly.GetTypes(); }
#pragma warning disable CA1031 // Do not catch general exception types
            catch (Exception ex)
#pragma warning restore CA1031
            {
                // Cheap guard for CA1873: only build the FullName string
                // when the debug level is actually enabled.
                if (startupLogger.IsEnabled(LogLevel.Debug))
                {
                    startupLogger.LogDebug(ex,
                        "Skipped Bowire assembly during endpoint-contribution scan: {Assembly}",
                        assembly.FullName);
                }
                continue;
            }

            foreach (var type in types)
            {
                if (type.IsAbstract || type.IsInterface) continue;
                if (!typeof(IBowireEndpointContribution).IsAssignableFrom(type)) continue;
                try
                {
                    if (Activator.CreateInstance(type) is IBowireEndpointContribution contribution)
                    {
                        contribution.MapEndpoints(bowireGroup, basePath);
                        if (!string.IsNullOrEmpty(contribution.FeatureId) && !features.Contains(contribution.FeatureId))
                            features.Add(contribution.FeatureId);
                    }
                }
#pragma warning disable CA1031 // Do not catch general exception types
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    startupLogger.LogWarning(ex,
                        "Endpoint contribution {Type} failed to map", type.FullName);
                }
            }
        }
        return features;
    }
}

/// <summary>Source-generated logger for the auth-gate startup message.</summary>
internal static partial class AuthGateLog
{
    [LoggerMessage(
        EventId = 9101,
        Level = LogLevel.Warning,
        Message = "Bowire is mapped without AddBowire(): the invoke service (bowire.invoke.v1) is not registered, so the workbench cannot call anything. Call builder.Services.AddBowire() before Build().")]
    internal static partial void InvokeServiceMissing(ILogger logger);

    [LoggerMessage(
        EventId = 100,
        Level = LogLevel.Information,
        Message = "Bowire auth provider active: {Provider} ({Id}). Workbench API requires authentication.")]
    public static partial void GateActive(ILogger logger, string provider, string id);
}

/// <summary>Source-generated logger for the #128 agent start.</summary>
internal static partial class AgentLog
{
    [LoggerMessage(
        EventId = 1283,
        Level = LogLevel.Warning,
        Message = "Bowire:Agent:HubUrl is set but the host's address is unknown; set Bowire:Agent:CallbackUrl. Not registering with the hub.")]
    public static partial void NoCallback(ILogger logger);
}
