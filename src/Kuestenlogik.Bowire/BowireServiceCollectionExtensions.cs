// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Net;
using Kuestenlogik.Bowire.PluginLoading;
using Kuestenlogik.Bowire.Environments;
using Kuestenlogik.Bowire.Plugins;
using Kuestenlogik.Bowire.Projects;
using Kuestenlogik.Bowire.Recording;
using Kuestenlogik.Bowire.Semantics;
using Kuestenlogik.Bowire.Semantics.Detectors;
using Kuestenlogik.Bowire.Semantics.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire;

/// <summary>
/// DI-container extensions that wire Bowire and its installed protocol
/// plugins into an ASP.NET application.
/// </summary>
/// <remarks>
/// Paired with
/// <see cref="BowireEndpointRouteBuilderExtensions.MapBowire(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder, string, System.Action{BowireOptions})"/>:
/// call <c>AddBowire()</c> in <c>Program.cs</c> before <c>builder.Build()</c>,
/// then <c>MapBowire()</c> on the resulting app.
/// </remarks>
public static class BowireServiceCollectionExtensions
{
    /// <summary>
    /// Registers Bowire and auto-configures the DI prerequisites for every
    /// installed protocol plugin.
    /// </summary>
    /// <param name="services">The application's service collection.</param>
    /// <returns>
    /// The same <paramref name="services"/> instance, so calls can be chained
    /// (for example with <c>.AddBowire().AddAuthentication(…)</c>).
    /// </returns>
    /// <remarks>
    /// <para>
    /// Scans every loaded assembly whose name starts with <c>Kuestenlogik.Bowire</c>
    /// for types that implement <see cref="IBowireProtocolServices"/> and
    /// invokes <see cref="IBowireProtocolServices.ConfigureServices"/> on
    /// each. Only protocols whose NuGet package is actually referenced by
    /// the host project are activated — no gRPC reference means no gRPC
    /// Server Reflection is registered, no SignalR reference means no hub
    /// enumeration, and so on.
    /// </para>
    /// <para>
    /// A preliminary pass force-loads every <c>Kuestenlogik.Bowire*.dll</c> from the
    /// application's output directory so that plugins shipped as runtime
    /// dependencies (but not touched by the CLR yet) are discovered too.
    /// Assemblies that fail to enumerate types are silently skipped to keep
    /// startup resilient in misconfigured deployments.
    /// </para>
    /// </remarks>
    /// <example>
    /// Without <c>AddBowire</c>, protocols must be configured by hand:
    /// <code>
    /// builder.Services.AddGrpc();
    /// builder.Services.AddGrpcReflection();
    /// // ... and every other protocol's own setup ...
    /// var app = builder.Build();
    /// app.MapBowire();
    /// </code>
    ///
    /// With <c>AddBowire</c>, a single line covers every referenced plugin:
    /// <code>
    /// builder.Services.AddBowire();
    /// var app = builder.Build();
    /// app.MapBowire();
    /// </code>
    /// </example>
    /// <seealso cref="IBowireProtocolServices"/>
    /// <seealso cref="BowireEndpointRouteBuilderExtensions.MapBowire(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder, string, System.Action{BowireOptions})"/>
    [RequiresUnreferencedCode(BowireTrimming.Unreferenced)]
    [RequiresDynamicCode(BowireTrimming.Dynamic)]
    public static IServiceCollection AddBowire(this IServiceCollection services)
        => AddBowire(services, configure: null);

    /// <summary>
    /// Register a specific rail contribution explicitly (in addition to
    /// the auto-discovery pass driven by <see cref="AddBowire(IServiceCollection)"/>).
    /// Useful when (a) the host wants to override a built-in rail's
    /// metadata without forking the contributing package, or (b) the
    /// rail descriptor lives in an assembly that isn't loaded by the
    /// auto-scan reach.
    /// </summary>
    /// <typeparam name="TRail">
    /// Rail contribution type. Must implement
    /// <see cref="IBowireRailContribution"/> and expose a parameterless
    /// constructor — the registry instantiates the descriptor without
    /// passing dependencies (it's a metadata object).
    /// </typeparam>
    public static IServiceCollection AddBowireRail<TRail>(this IServiceCollection services)
        where TRail : class, IBowireRailContribution, new()
    {
        ArgumentNullException.ThrowIfNull(services);
        // Register as IBowireRailContribution so the registry's
        // Discover pass can resolve every contribution through one
        // DI seam; an explicit AddBowireRail<T>() lands in the same
        // catalogue alongside the auto-discovered ones.
        services.AddSingleton<IBowireRailContribution, TRail>();
        return services;
    }

    /// <summary>
    /// Register a protocol plugin explicitly (#997). Bowire uses it next to
    /// the ones its assembly scan finds, and in place of a scanned one with
    /// the same id; with <see cref="BowireOptions.ScanForProtocols"/> off it
    /// is how a trimmed or AOT host names its protocols without reflection.
    /// A protocol that also implements <see cref="IBowireProtocolServices"/>
    /// gets its <see cref="IBowireProtocolServices.ConfigureServices"/> call
    /// here, once, however often it is registered or scanned.
    /// </summary>
    /// <typeparam name="TProtocol">
    /// The protocol type. Needs a parameterless constructor, as for the scan;
    /// <see cref="IBowireProtocol.Initialize"/> hands it the service provider.
    /// </typeparam>
    /// <example>
    /// <code>
    /// builder.Services.AddBowire(o => o.ScanForProtocols = false)
    ///     .AddBowireProtocol&lt;BowireGrpcProtocol&gt;()
    ///     .AddBowireProtocol&lt;BowireRestProtocol&gt;();
    /// </code>
    /// </example>
    public static IServiceCollection AddBowireProtocol<TProtocol>(this IServiceCollection services)
        where TProtocol : class, IBowireProtocol, new()
    {
        ArgumentNullException.ThrowIfNull(services);
        var ledger = ProtocolServicesLedger(services);
        if (!ledger.Registered.Add(typeof(TProtocol))) return services;

        var protocol = new TProtocol();
        services.AddSingleton<IBowireProtocol>(protocol);
        if (protocol is IBowireProtocolServices setup && ledger.Configured.Add(typeof(TProtocol)))
            setup.ConfigureServices(services);
        return services;
    }

    /// <summary>
    /// Which protocol types have been registered explicitly and which have
    /// had <see cref="IBowireProtocolServices.ConfigureServices"/> run, kept
    /// on the service collection so <see cref="AddBowire(IServiceCollection, Action{BowireOptions}?)"/>
    /// and <see cref="AddBowireProtocol{TProtocol}(IServiceCollection)"/> work
    /// in either order.
    /// </summary>
    private static BowireProtocolServicesLedger ProtocolServicesLedger(IServiceCollection services)
    {
        if (services.FirstOrDefault(d => d.ServiceType == typeof(BowireProtocolServicesLedger))?.ImplementationInstance
            is BowireProtocolServicesLedger existing)
        {
            return existing;
        }
        var ledger = new BowireProtocolServicesLedger();
        services.AddSingleton(ledger);
        return ledger;
    }

    /// <summary>
    /// Counterpart to <see cref="AddBowireRail{TRail}(IServiceCollection)"/>
    /// for cross-cutting modules (AI, Assistant, var-resolver, …).
    /// </summary>
    public static IServiceCollection AddBowireModule<TModule>(this IServiceCollection services)
        where TModule : class, IBowireModuleContribution, new()
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IBowireModuleContribution, TModule>();
        return services;
    }

    /// <summary>
    /// Overload that exposes a configuration callback for the subset of
    /// <see cref="BowireOptions"/> that needs to be settled at
    /// <c>AddServices</c> time rather than at
    /// <see cref="BowireEndpointRouteBuilderExtensions.MapBowire(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder, string, System.Action{BowireOptions})"/>
    /// time. Today the only such option is
    /// <see cref="BowireOptions.SchemaHintsPath"/> — the user-local
    /// schema-hints file path that the
    /// <see cref="LayeredAnnotationStore"/> singleton needs at
    /// construction. Everything else still flows through the regular
    /// <c>MapBowire</c> callback.
    /// </summary>
    [RequiresUnreferencedCode(BowireTrimming.Unreferenced)]
    [RequiresDynamicCode(BowireTrimming.Dynamic)]
    public static IServiceCollection AddBowire(
        this IServiceCollection services,
        Action<BowireOptions>? configure)
    {
        // Force-load all Kuestenlogik.Bowire*.dll assemblies from the output directory
        // so assembly scanning finds protocol plugins that haven't been touched
        // by the CLR yet (same logic as BowireProtocolRegistry.Discover).
        ForceLoadBowireAssemblies();

        // The redirect guard (BowireTargetPolicyScope) reads the policy of
        // the request being served, which outlives the endpoint's own async
        // flow when a response is streamed. Idempotent.
        services.AddHttpContextAccessor();

        // #591 — where collections, environments and recordings live. Resolved
        // here rather than per surface so the standalone tool, an embedding
        // host and an IDE extension all reach the same answer for the same
        // checkout: the repo's own .bowire/ when its manifest opts in,
        // ~/.bowire/ otherwise (the unchanged default).
        //
        // Before this, the root was a static readonly field computed from the
        // user profile, which is why "run the CLI with the workspace as its
        // working directory and the data lands next to the code" was never
        // true — the working directory had no say in it at all.
        BowireStorageRoot.Apply();

        // #616 — one resolver decides where anything gets stored, and it is
        // registered so that code with a constructor can take it rather than
        // reaching for the static facade. The facade is refreshed here too:
        // Apply() above may have just moved the data root, and a resolver
        // built before that would keep answering with the old one.
        BowirePaths.Current = new BowirePathResolver();
        services.TryAddSingleton<IBowirePathResolver>(_ => BowirePaths.Current);

        // #640 — the values behind IBowireProtocol.Settings. A singleton
        // because its cache is keyed by workspace path and shared across
        // requests; which workspace a given call is for comes from
        // BowirePluginSettingsScope, not from the lifetime.
        services.TryAddSingleton<BowirePluginSettingsStore>();

        // #1151 - what plugins learn per workspace (plugin-state.json), the
        // same scoping as their settings.
        services.TryAddSingleton<IBowirePluginState, BowirePluginStateStore>();

        services.AddBowireInvokeRpc();
        services.TryAddSingleton<IBowirePluginSettings>(sp =>
            sp.GetRequiredService<BowirePluginSettingsStore>());

        // Materialise the bootstrap options. MapBowire builds its own
        // BowireOptions later — that's the one bound to the workbench
        // UI surface. The one here only carries the AddServices-time
        // settings (SchemaHintsPath today), so the two never drift.
        var bootstrapOptions = new BowireOptions();
        configure?.Invoke(bootstrapOptions);
        // #997 - MapBowire reads the scan switch from here.
        services.TryAddSingleton(new BowireProtocolScan(bootstrapOptions.ScanForProtocols));

        RegisterSemanticsStore(services, bootstrapOptions);
        RegisterFrameDetectors(services, bootstrapOptions);

        // #285 — server-side active-recording lifecycle. Lives as a
        // singleton so the workbench HTTP surface, the MCP tool surface
        // (bowire.record.start / stop / replay), and any in-process
        // capture hook all share one source of truth. Pre-#285 the
        // state was browser localStorage-only; MCP couldn't reach it.
        services.TryAddSingleton<BowireRecordingSession>();
        // #1052 — what this Bowire saw of each trace: calls, frames, OTLP spans.
        services.TryAddSingleton(sp => new Kuestenlogik.Bowire.Tracing.BowireTraceLog(
            sp.GetService<IConfiguration>()?.GetValue("Bowire:Traces:Capacity", Kuestenlogik.Bowire.Tracing.BowireTraceLog.DefaultCapacity)
                ?? Kuestenlogik.Bowire.Tracing.BowireTraceLog.DefaultCapacity));
        // #313 — the chained log of distributed parallel runs, next to the
        // impersonation audit log under the data root.
        // #128 - the hub's agent list; only read when Bowire:Hub:Enabled.
        services.TryAddSingleton<Kuestenlogik.Bowire.AgentHub.BowireHubRegistry>(_ => new Kuestenlogik.Bowire.AgentHub.BowireHubRegistry());
        services.TryAddSingleton(sp => new Kuestenlogik.Bowire.Parallel.BowireParallelAuditLog(
            (sp.GetService<IBowirePathResolver>() ?? BowirePaths.Current).Root(BowireStorageScope.Data)));

        // #185 — durable per-workspace schema-change log. The schema
        // watch diffs in the browser; the singleton store is what lets
        // "what changed since I last looked" survive reloads and reach
        // other clients of the same workspace.
        services.TryAddSingleton<SchemaChangeLogStore>();

        // #153 — Bowire-as-transparent-interceptor (flow store +
        // mock store + reverse-proxy registry) moved out of Core into
        // Kuestenlogik.Bowire.Interceptor (v2.1, #325). The package's
        // own contribution surface (IBowireServiceContribution +
        // IBowireEndpointContribution implementations) registers its
        // services through the auto-discovery pass at the bottom of
        // this method — Core doesn't take a compile-time reference on
        // the interceptor types any more, so embedded hosts that don't
        // depend on the package lose the entire interceptor stack
        // (rails, middleware, endpoints).

        // PluginUpdateCheckService is always registered so the manual
        // GET /api/plugins/check-updates endpoint can resolve it; the
        // hosted background loop short-circuits when
        // PluginUpdateCheck.Enabled is false (opt-in). The options
        // bind via the standard config pipeline so operators can flip
        // it through appsettings.json / env vars without touching
        // code, and the standalone tool's --update-check flag injects
        // an in-memory override into the same chain.
        services.TryAddSingleton<PluginUpdateCheckService>();
        services.AddOptions<BowirePluginUpdateCheckOptions>()
                .BindConfiguration("Bowire:PluginUpdateCheck");
        services.AddHostedService<PluginUpdateCheckHostedService>();


        // Auth provider seam is *separate* — embedded hosts call
        // services.AddBowireAuth(builder.Configuration) explicitly when
        // they want Bowire to gate its own endpoints; otherwise the
        // host's existing auth pipeline (if any) keeps full control.
        // Standalone uses BrowserUiHost.RunAsync which wires the call.

        // Named HttpClient for the OAuth proxy endpoints in
        // BowireAuthEndpoints. IHttpClientFactory pools the underlying
        // HttpMessageHandler (avoids socket-exhaustion under churn) and
        // gives tests a clean DI seam — ConfigurePrimaryHttpMessageHandler
        // can swap in a mock handler without touching the endpoint code.
        // The primary handler is built through BowireHttpClientFactory so
        // the same Bowire:TrustLocalhostCert / Bowire:oauth:TrustLocalhostCert
        // opt-in that the protocol plugins honour also covers OAuth-proxy
        // calls against a local IdP with a self-signed cert.
        services.AddHttpClient(Endpoints.BowireEndpointHelpers.OAuthClient, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        }).ConfigurePrimaryHttpMessageHandler(sp =>
            BowireHttpClientFactory.CreateHandler(
                sp.GetService<IConfiguration>(), "oauth"));
        // The same client for a host whose auth targets are restricted
        // (LockServerUrl / AllowedServerUrls / AllowedAuthUrls): redirects
        // are not followed, so the allowlist check on the token URL is also
        // the last word on where the request goes.
        services.AddHttpClient(Endpoints.BowireEndpointHelpers.OAuthLockedClient, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        }).ConfigurePrimaryHttpMessageHandler(sp =>
        {
            var handler = BowireHttpClientFactory.CreateHandler(sp.GetService<IConfiguration>(), "oauth");
            handler.AllowAutoRedirect = false;
            return handler;
        });

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.FullName?.Contains("Bowire") == true))
        {
            try
            {
                // #997 - a host that registers its protocols explicitly
                // (ScanForProtocols = false) configures them through
                // AddBowireProtocol<T>() instead.
                foreach (var type in assembly.GetTypes()
                    .Where(t => bootstrapOptions.ScanForProtocols
                        && !t.IsAbstract && !t.IsInterface && typeof(IBowireProtocolServices).IsAssignableFrom(t)))
                {
                    if (ProtocolServicesLedger(services).Configured.Add(type)
                        && Activator.CreateInstance(type) is IBowireProtocolServices setup)
                    {
                        setup.ConfigureServices(services);
                    }
                }

                // #325 — Service contributions from sibling packages
                // (Kuestenlogik.Bowire.Interceptor since v2.1). Same
                // auto-discovery shape as the IBowireProtocolServices
                // sweep above; failures are silently swallowed because
                // we don't have a logger at the AddServices stage.
                foreach (var type in assembly.GetTypes()
                    .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IBowireServiceContribution).IsAssignableFrom(t)))
                {
                    if (Activator.CreateInstance(type) is IBowireServiceContribution contribution)
                    {
                        contribution.ConfigureServices(services);
                    }
                }
            }
            catch
            {
                // Skip assemblies that fail to enumerate types (e.g. missing deps).
                // BowireProtocolRegistry.Discover logs these; we stay silent here
                // to avoid requiring a logger at the AddServices stage.
            }
        }

        return services;
    }

    /// <summary>
    /// Load every <c>.dll</c> under <paramref name="pluginDir"/> into the
    /// default <see cref="System.Runtime.Loader.AssemblyLoadContext"/> so
    /// the subsequent <see cref="AddBowire(IServiceCollection)"/> reflection pass picks the
    /// plugins up. Intended for embedded hosts that want to extend the
    /// workbench with out-of-tree protocol plugins without depending on
    /// the <c>bowire</c> CLI tool.
    /// </summary>
    /// <param name="services">The application's service collection (returned unchanged, for chaining).</param>
    /// <param name="pluginDir">
    /// Directory to scan. Per-package subdirectories
    /// (<c>pluginDir/&lt;package&gt;/*.dll</c>) are the primary layout —
    /// matches what <c>bowire plugin install</c> produces — but loose
    /// DLLs at the top level are picked up too.
    /// </param>
    /// <remarks>
    /// Non-existent paths are treated as empty (no throw) so callers can
    /// blindly pass a configured directory even when no plugins have been
    /// installed yet. DLLs that fail to load are silently skipped — the
    /// equivalent behaviour to the <c>bowire</c> CLI's plugin loader.
    /// Call this <i>before</i> <see cref="AddBowire(IServiceCollection)"/>.
    /// </remarks>
    [RequiresUnreferencedCode(BowireTrimming.Unreferenced)]
    [RequiresDynamicCode(BowireTrimming.Dynamic)]
    public static IServiceCollection AddBowirePlugins(
        this IServiceCollection services, string pluginDir)
    {
        ArgumentNullException.ThrowIfNull(pluginDir);
        if (string.IsNullOrWhiteSpace(pluginDir)) return services;

        var absolute = Path.GetFullPath(pluginDir);
        if (!Directory.Exists(absolute)) return services;

        // One BowirePluginLoadContext per package subdirectory so
        // plugins with conflicting private deps don't clobber each
        // other. Shared prefixes (Kuestenlogik.Bowire*, System.*, Microsoft.*)
        // delegate to the default ALC — type identity of contract
        // interfaces stays intact across the boundary.
        //
        // The host is registered as a singleton so embedded hosts can
        // resolve it later and hot-reload plugins via
        // BowirePluginHost.Reload(...) after a disk-side update.
        var host = services.GetOrAddPluginHost();

        foreach (var sub in Directory.EnumerateDirectories(absolute))
        {
            TryLoadPlugin(host, sub);
        }

        // Loose DLLs directly at the plugin-root level get a context
        // named for the root dir. In practice this branch rarely fires
        // — `bowire plugin install` always writes into subdirs — but
        // embedded hosts that drop a single plugin into the root still
        // work.
        if (Directory.EnumerateFiles(absolute, "*.dll").Any())
        {
            TryLoadPlugin(host, absolute);
        }

        return services;
    }

    private static void TryLoadPlugin(BowirePluginHost host, string pluginDir)
    {
        try { host.Load(pluginDir); }
        catch { /* skip directories that fail to load */ }
    }

    private static BowirePluginHost GetOrAddPluginHost(this IServiceCollection services)
    {
        // Manual singleton bookkeeping because we need the instance
        // right now (to load plugins) — deferring to the DI provider
        // would require Build() which we can't do mid-ConfigureServices.
        var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(BowirePluginHost));
        if (descriptor?.ImplementationInstance is BowirePluginHost existing) return existing;

        var host = new BowirePluginHost();
        services.AddSingleton(host);
        return host;
    }

    /// <summary>
    /// Overload that reads the plugin directory from a bound
    /// <see cref="IConfiguration"/>. Looks at <c>Bowire:PluginDir</c>;
    /// returns unchanged when the key is unset so callers can wire this
    /// into their startup pipeline unconditionally.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the preferred wiring for embedded hosts that already
    /// build an <see cref="IConfiguration"/> from <c>appsettings.json</c>
    /// or similar:
    /// </para>
    /// <code>
    /// builder.Services
    ///        .AddBowirePlugins(builder.Configuration)
    ///        .AddBowire();
    /// </code>
    /// <para>
    /// Plugins themselves read their own config section via the standard
    /// .NET options pattern:
    /// </para>
    /// <code>
    /// public void ConfigureServices(IServiceCollection services)
    /// {
    ///     services.AddOptions&lt;MyPluginOptions&gt;()
    ///             .BindConfiguration("Bowire:Plugins:MyPlugin");
    /// }
    /// </code>
    /// </remarks>
    [RequiresUnreferencedCode(BowireTrimming.Unreferenced)]
    [RequiresDynamicCode(BowireTrimming.Dynamic)]
    public static IServiceCollection AddBowirePlugins(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var dir = configuration["Bowire:PluginDir"];
        // Tell the rest of Core where the plugins live, not just the
        // loader (#549). Before this, an embedded host that set
        // Bowire:PluginDir in appsettings.json loaded from that directory
        // while the workbench's plugin list, the update check and sidecar
        // discovery all read the storage default. Safe to call with a
        // blank value: that clears the override and falls back to the
        // resolver, which is exactly what an unset key should mean.
        Plugins.BowirePluginRoot.Apply(dir);
        return string.IsNullOrWhiteSpace(dir) ? services : services.AddBowirePlugins(dir);
    }

    /// <summary>
    /// Wire the <see cref="LayeredAnnotationStore"/> singleton plus
    /// supporting layers for the frame-semantics framework. The store
    /// is constructed lazily from a factory so the
    /// <see cref="BowireProtocolRegistry"/> doesn't have to exist at
    /// AddServices time — embedded hosts typically build it later,
    /// inside the request pipeline.
    /// </summary>
    private static void RegisterSemanticsStore(
        IServiceCollection services, BowireOptions bootstrapOptions)
    {
        // Resolve user / project file paths up-front. The empty-string
        // sentinel on SchemaHintsPath disables the user-local file
        // entirely — for hardened deployments that don't want any
        // disk side-effect from Bowire.
        var userFilePath = bootstrapOptions.SchemaHintsPath ?? DefaultUserSchemaHintsPath();
        var projectFilePath = DefaultProjectSchemaHintsPath();

        services.AddSingleton<LayeredAnnotationStore>(sp =>
        {
            // Empty user-file path is the opt-out: no user-local file
            // layer at all. Otherwise build the layer eagerly and let
            // its first Load happen lazily on first access.
            JsonFileAnnotationLayer? userLayer = string.IsNullOrEmpty(userFilePath)
                ? null
                : new JsonFileAnnotationLayer(userFilePath);

            JsonFileAnnotationLayer? projectLayer
                = projectFilePath is not null && File.Exists(projectFilePath)
                    ? new JsonFileAnnotationLayer(projectFilePath)
                    : null;

            // Plugin hints are pulled lazily from the registered
            // BowireProtocolRegistry (when one exists). The store
            // calls back through this lambda per (service, method)
            // query — caching is the registry's responsibility.
            IEnumerable<Annotation> PluginHints(string serviceId, string methodId)
            {
                // A host that maps Bowire holds its registry in
                // BowireHostRegistry (#1089); none registers the registry
                // itself, so without the fallback a plugin's hints were
                // never asked (#1048: the Akka tap's parties).
                var registry = sp.GetService<BowireProtocolRegistry>()
                    ?? sp.GetService<BowireHostRegistry>()?.Registry;
                if (registry is null) yield break;
                foreach (var hints in registry.Protocols.OfType<IBowireSchemaHints>())
                {
                    foreach (var annotation in hints.GetSchemaHints(serviceId, methodId).Where(a => a is not null))
                    {
                        yield return annotation;
                    }
                }
            }

            return new LayeredAnnotationStore(
                userSessionLayer: new InMemoryAnnotationLayer(),
                userFileLayer: userLayer,
                projectFileLayer: projectLayer,
                autoDetectorLayer: new InMemoryAnnotationLayer(),
                pluginHints: PluginHints);
        });

        // Expose the read interface so consumers that only need to
        // resolve effective tags can take an IAnnotationStore without
        // depending on the layer concrete types.
        services.AddSingleton<IAnnotationStore>(sp => sp.GetRequiredService<LayeredAnnotationStore>());
    }

    /// <summary>
    /// Wire the Phase-2 auto-detector layer: the five built-in
    /// <see cref="IBowireFieldDetector"/> instances (opt-out via
    /// <see cref="BowireOptions.DisableBuiltInDetectors"/>) plus the
    /// <see cref="IFrameProber"/> singleton that the SSE stream
    /// endpoint feeds frames into.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The detectors are registered as <see cref="IEnumerable{T}"/> of
    /// <see cref="IBowireFieldDetector"/> so the prober (and any future
    /// consumer) can pull the whole set with one DI resolution. Each
    /// detector type is also registered as a singleton on itself, which
    /// keeps it reachable for diagnostic / introspection code without
    /// duplicating instances.
    /// </para>
    /// <para>
    /// The prober pulls its auto layer from the existing
    /// <see cref="LayeredAnnotationStore"/> singleton, so writes land
    /// in the same store the resolver reads from. Phase 1 left
    /// <see cref="LayeredAnnotationStore.AutoDetectorLayer"/> empty
    /// for Phase 2 to fill — this is the wiring that does it.
    /// </para>
    /// </remarks>
    private static void RegisterFrameDetectors(
        IServiceCollection services, BowireOptions bootstrapOptions)
    {
        if (!bootstrapOptions.DisableBuiltInDetectors)
        {
            // Singleton-per-detector + IEnumerable<IBowireFieldDetector>
            // alias so consumers that just need "every registered
            // detector" can take an enumerable and stay decoupled from
            // the concrete types.
            services.AddSingleton<Wgs84CoordinateDetector>();
            services.AddSingleton<GeoJsonPointDetector>();
            services.AddSingleton<ImageBytesDetector>();
            services.AddSingleton<AudioBytesDetector>();
            services.AddSingleton<TimestampDetector>();
            services.AddSingleton<MessagePartiesDetector>();
            services.AddSingleton<TraceParentDetector>();
            services.AddSingleton<TopologyDetector>();

            services.AddSingleton<IBowireFieldDetector>(sp => sp.GetRequiredService<Wgs84CoordinateDetector>());
            services.AddSingleton<IBowireFieldDetector>(sp => sp.GetRequiredService<GeoJsonPointDetector>());
            services.AddSingleton<IBowireFieldDetector>(sp => sp.GetRequiredService<ImageBytesDetector>());
            services.AddSingleton<IBowireFieldDetector>(sp => sp.GetRequiredService<AudioBytesDetector>());
            services.AddSingleton<IBowireFieldDetector>(sp => sp.GetRequiredService<TimestampDetector>());
            services.AddSingleton<IBowireFieldDetector>(sp => sp.GetRequiredService<MessagePartiesDetector>());
            services.AddSingleton<IBowireFieldDetector>(sp => sp.GetRequiredService<TraceParentDetector>());
            services.AddSingleton<IBowireFieldDetector>(sp => sp.GetRequiredService<TopologyDetector>());
        }

        // #(auto-discovery) — sweep every loaded Kuestenlogik.Bowire*
        // assembly for [BowireExtension]-marked IBowireFieldDetector
        // types and register them additively. De-duped by concrete
        // type against detectors already in `services`, so:
        //   (a) built-ins that ARE hand-registered above AND carry
        //       the [BowireExtension] marker as a reference example
        //       don't fire twice;
        //   (b) hosts that pre-register a specific detector by hand
        //       (services.AddSingleton<IBowireFieldDetector, ...>)
        //       still win — the sweep skips their concrete type;
        //   (c) DisableBuiltInDetectors continues to opt the five
        //       Core built-ins out even when they carry the marker,
        //       because the sweep only sees the marker on assemblies
        //       loaded next to the host — the built-ins skip via the
        //       hand-registered-type guard when they're wired above,
        //       and the guard is a no-op when they're NOT wired.
        //   Third-party detectors in sibling packages
        //   (Kuestenlogik.Bowire.*) always land through this path
        //   without any host-side wiring — the goal the extension
        //   framework promises.
        RegisterAutoDiscoveredDetectors(services, bootstrapOptions);

        services.AddSingleton<IFrameProber>(sp =>
        {
            var store = sp.GetRequiredService<LayeredAnnotationStore>();
            var detectors = sp.GetServices<IBowireFieldDetector>();
            return new FrameProber(detectors, store.AutoDetectorLayer);
        });
    }

    /// <summary>
    /// Sweep the loaded assemblies through
    /// <see cref="BowireExtensionRegistry.Discover"/> and add every
    /// discovered <see cref="IBowireFieldDetector"/> as a singleton,
    /// de-duped against detectors already in <paramref name="services"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// De-dup key is the detector's concrete <see cref="Type"/>. Two
    /// registration shapes signal "already there":
    /// </para>
    /// <list type="bullet">
    ///   <item><description>A <c>ServiceDescriptor</c> for
    ///     <c>IBowireFieldDetector</c> whose
    ///     <see cref="ServiceDescriptor.ImplementationType"/> matches
    ///     (the plain <c>AddSingleton&lt;IBowireFieldDetector, TDetector&gt;()</c>
    ///     shape hosts commonly use).</description></item>
    ///   <item><description>A <c>ServiceDescriptor</c> for the concrete
    ///     detector type itself — the built-in shape uses
    ///     <c>AddSingleton&lt;Wgs84CoordinateDetector&gt;()</c> followed
    ///     by a factory that resolves the same concrete out of the
    ///     provider, so scanning for the concrete's own descriptor is
    ///     what catches the built-in-plus-marker double-register.</description></item>
    /// </list>
    /// <para>
    /// The instance produced by the registry sweep is what actually
    /// lands in DI — <see cref="Activator.CreateInstance(Type)"/> once
    /// per <see cref="BowireExtensionRegistry.Discover"/> call, then
    /// captured by the singleton factory closure. Detector authors
    /// must ship a parameterless constructor.
    /// </para>
    /// </remarks>
    private static void RegisterAutoDiscoveredDetectors(
        IServiceCollection services, BowireOptions bootstrapOptions)
    {
        BowireExtensionRegistry registry;
        try
        {
            registry = BowireExtensionRegistry.Discover();
        }
        catch (Exception ex) when (ex is TypeLoadException or FileLoadException or FileNotFoundException or BadImageFormatException)
        {
            // Discover already swallows per-assembly failures; a top-level
            // catch protects the AddBowire pipeline from a genuinely
            // catastrophic reflection failure.
            return;
        }

        // DisableBuiltInDetectors flag: opts out of Core's five
        // built-ins even when they carry the [BowireExtension] marker.
        // The sweep filters them by assembly identity, so a host that
        // ships its own coordinate detector in a sibling package still
        // gets it auto-registered while Core's Wgs84 stays silent.
        var coreAssembly = typeof(Wgs84CoordinateDetector).Assembly;

        foreach (var detector in registry.FieldDetectors)
        {
            var type = detector.GetType();

            if (bootstrapOptions.DisableBuiltInDetectors && type.Assembly == coreAssembly)
            {
                continue;
            }

            // Already registered as IBowireFieldDetector? Three
            // registration shapes count as "already there":
            //   (a) ImplementationType set to the concrete
            //       (services.AddSingleton<IBowireFieldDetector, T>()).
            //   (b) ImplementationInstance set to an instance of the
            //       concrete (services.AddSingleton<IBowireFieldDetector>(instance)).
            //   (c) A companion descriptor for the concrete type itself
            //       — the built-in shape uses
            //       AddSingleton<TDetector>() + a factory that pulls it
            //       back out as IBowireFieldDetector, so the concrete
            //       descriptor is what we can see statically.
            var registeredAsInterface = services.Any(d =>
                d.ServiceType == typeof(IBowireFieldDetector) &&
                (d.ImplementationType == type
                 || d.ImplementationInstance?.GetType() == type));
            if (registeredAsInterface) continue;

            var registeredAsConcrete = services.Any(d => d.ServiceType == type);
            if (registeredAsConcrete) continue;

            // Capture the instance so the same object flows out of DI
            // as the one the registry sweep produced.
            var captured = detector;
            services.AddSingleton(typeof(IBowireFieldDetector), _ => captured);
        }
    }

    /// <summary>
    /// Canonical default for the user-local schema-hints file:
    /// <c>~/.bowire/schema-hints.json</c>. Returns the empty string
    /// when the user-profile directory can't be resolved, signalling
    /// "no user-local layer" — Bowire degrades to session-only +
    /// project-file semantics rather than crashing.
    /// </summary>
    internal static string DefaultUserSchemaHintsPath()
    {
        // Routes through the IBowireUserStore seam (#28) so single-user
        // installs land at ~/.bowire/schema-hints.json (unchanged) and
        // multi-tenant installs get the per-identity slot once SCIM
        // (Phase C) wires an AsyncLocal resolver.
        //
        // The probe for an empty home directory that used to guard this is
        // gone: BowirePathResolver answers with a usable absolute root in that
        // case rather than a relative ".bowire", so there is nothing left here
        // to defend against (#616).
        return BowirePaths.Resolve(BowireStorageScope.Data, "schema-hints.json");
    }

    /// <summary>
    /// Canonical default for the project-local schema-hints file:
    /// <c>bowire.schema-hints.json</c> in the current working directory.
    /// Returns the path unconditionally (existence-check lives in the
    /// store factory), or <c>null</c> when the CWD can't be resolved.
    /// </summary>
    internal static string? DefaultProjectSchemaHintsPath()
    {
        try
        {
            return Path.Combine(Environment.CurrentDirectory, "bowire.schema-hints.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // Environment.CurrentDirectory can throw on platforms where
            // the CWD has been deleted out from under the process.
            // Treat that as "no project file."
            _ = ex;
            return null;
        }
    }

    private static void ForceLoadBowireAssemblies()
    {
        var entry = Assembly.GetEntryAssembly();
        if (entry is null) return;

        string? baseDir;
        try { baseDir = Path.GetDirectoryName(entry.Location); }
        catch { return; }
        if (string.IsNullOrEmpty(baseDir) || !Directory.Exists(baseDir)) return;

        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.FullName)
            .Where(n => n is not null))
        {
            loaded.Add(name!.Split(',')[0].Trim());
        }

        foreach (var dll in Directory.EnumerateFiles(baseDir, "Kuestenlogik.Bowire*.dll"))
        {
            var simpleName = Path.GetFileNameWithoutExtension(dll);
            if (loaded.Contains(simpleName)) continue;
            try { Assembly.LoadFrom(dll); } catch { /* skip */ }
        }
    }

    /// <summary>
    /// Declare an environment from the host's own configuration (#49).
    /// </summary>
    /// <param name="services">The host's container.</param>
    /// <param name="name">What it is called in the workbench's switcher.</param>
    /// <param name="configure">Fills in the variables.</param>
    /// <example>
    /// <code>
    /// services.AddBowire();
    /// services.AddBowireEnvironment("Staging", env => env
    ///     .Set("baseUrl", configuration["Api:BaseUrl"])
    ///     .Set("tenant", options.Value.TenantId));
    /// </code>
    /// </example>
    /// <remarks>
    /// <para>
    /// An embedded host already knows its base URLs and tenant ids; without
    /// this the only way to use them in the workbench was to read them out of
    /// <c>appsettings.json</c> and type them in again, leaving two copies of
    /// which one goes quietly wrong the moment the other changes.
    /// </para>
    /// <para>
    /// Declared environments are contributed on every start and never written
    /// to <c>environments.json</c>. Change the host's configuration, restart,
    /// and the environment changes with it — nothing stale left behind, and
    /// nothing for the workbench to save back and end up holding twice.
    /// </para>
    /// <para>
    /// Call it once per environment. A second call with the same name replaces
    /// the first, so a host composing configuration in layers gets the last
    /// word rather than two entries sharing a name.
    /// </para>
    /// </remarks>
    public static IServiceCollection AddBowireEnvironment(
        this IServiceCollection services, string name, Action<BowireProvisionedEnvironment> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);

        var environment = new BowireProvisionedEnvironment { Name = name.Trim() };
        configure(environment);

        // Last call wins on the same name. Registered as a singleton instance
        // so the order the host sees is its own registration order, which is
        // what someone reading their Program.cs expects.
        var existing = services.FirstOrDefault(d =>
            d.ServiceType == typeof(BowireProvisionedEnvironment)
            && d.ImplementationInstance is BowireProvisionedEnvironment e
            && string.Equals(e.Id, environment.Id, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) services.Remove(existing);

        services.AddSingleton(environment);
        return services;
    }

    /// <summary>
    /// bowire.invoke.v1 and what it needs: the host's protocol registry, gRPC
    /// with JSON transcoding, the scope interceptor and the WebSocket
    /// middleware for the channel. Part of <c>AddBowire</c>; a slim host that
    /// serves only calls (the MCP App test host) registers it on its own.
    /// </summary>
    internal static IServiceCollection AddBowireInvokeRpc(this IServiceCollection services)
    {
        // #1089 — this host's protocol registry, filled by MapBowire, so a
        // surface mounted on the host reads its own plugins and not those of
        // whichever host in the process mapped last.
        services.TryAddSingleton<BowireHostRegistry>();

        // bowire.invoke.v1 — every invoke, stream and channel. Idempotent: a host
        // that runs gRPC of its own keeps its options; transcoding adds the HTTP
        // routes, and the scope interceptor runs for Bowire's service only.
        services.AddGrpc().AddJsonTranscoding();
        services.AddGrpc().AddServiceOptions<Invocation.InvokeGrpcService>(
            o => o.Interceptors.Add<Invocation.BowireGrpcScopeInterceptor>());
        // The channel's WebSocket form needs the WebSocket middleware; added
        // once, at the front of the pipeline, whether or not the host has it.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<
            Microsoft.AspNetCore.Hosting.IStartupFilter, Invocation.BowireWebSocketsStartupFilter>());
        // ErrorInfo in the type registry, so the transcoded error JSON carries
        // details[0].reason instead of an opaque Any.
        services.PostConfigure<Microsoft.AspNetCore.Grpc.JsonTranscoding.GrpcJsonTranscodingOptions>(o =>
            o.TypeRegistry = Google.Protobuf.Reflection.TypeRegistry.FromMessages(Google.Rpc.ErrorInfo.Descriptor));
        return services;
    }
}

/// <summary>Bookkeeping for <see cref="BowireServiceCollectionExtensions.AddBowireProtocol{TProtocol}"/>.</summary>
internal sealed class BowireProtocolServicesLedger
{
    public HashSet<Type> Registered { get; } = [];
    public HashSet<Type> Configured { get; } = [];
}

/// <summary>The <see cref="BowireOptions.ScanForProtocols"/> value <c>AddBowire</c> was given (#997).</summary>
internal sealed record BowireProtocolScan(bool Enabled);
