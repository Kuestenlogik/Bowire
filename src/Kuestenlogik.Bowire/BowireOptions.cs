// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// Runtime configuration for a Bowire instance.
/// </summary>
/// <remarks>
/// <para>
/// Passed to <see cref="BowireEndpointRouteBuilderExtensions.MapBowire(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder, string, System.Action{BowireOptions})"/>
/// via the <c>configure</c> callback. Defaults are chosen so that a zero-config
/// <c>app.MapBowire()</c> produces a working embedded UI at <c>/bowire</c>.
/// </para>
/// <para>
/// All protocol-specific settings (gRPC proto sources, REST base URLs, SignalR
/// hub mappings, …) live either in protocol-plugin options classes or on the
/// plugin's own <see cref="BowirePluginSetting"/> contributions — not here.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// app.MapBowire(options =>
/// {
///     options.Title        = "Payments API workbench";
///     options.Description  = "Internal staging environment";
///     options.Theme        = BowireTheme.Dark;
///     options.ServerUrls.Add("https://payments.staging:443");
///     options.ServerUrls.Add("https://notifications.staging:443");
///     options.ShowInternalServices = false;
/// });
/// </code>
/// </example>
public sealed class BowireOptions
{
    /// <summary>
    /// Title shown in the browser tab and the top-left of the workbench header.
    /// Defaults to <c>"Bowire"</c>.
    /// </summary>
    public string Title { get; set; } = "Bowire";

    /// <summary>
    /// Short tagline rendered below the <see cref="Title"/> in the header.
    /// Defaults to <c>"Multi-protocol API workbench"</c>; set it to
    /// something meaningful for your service (e.g. the service name or
    /// environment).
    /// </summary>
    public string Description { get; set; } = "Multi-protocol API workbench";

    /// <summary>
    /// Initial UI theme. Users can flip theme from the header toggle at any
    /// time; the choice is persisted in <c>localStorage</c>, so this setting
    /// only affects the first visit from a given browser.
    /// </summary>
    public BowireTheme Theme { get; set; } = BowireTheme.Dark;

    /// <summary>
    /// URL path prefix at which the workbench is mounted (without leading
    /// slash). Overridden by the <c>pattern</c> parameter of
    /// <see cref="BowireEndpointRouteBuilderExtensions.MapBowire(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder, string, System.Action{BowireOptions})"/>
    /// — setting <c>RoutePrefix</c> in the configure callback has no effect.
    /// Default: <c>"bowire"</c>.
    /// </summary>
    public string RoutePrefix { get; set; } = "bowire";

    /// <summary>
    /// Override the Content-Security-Policy sent with the workbench page
    /// (#625). <c>{0}</c> is replaced with this response's script nonce.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Null keeps
    /// <see cref="BowireResponseHeaders.DefaultContentSecurityPolicyFormat"/>,
    /// which allows inline script only by nonce, permits inline styles because
    /// the workbench sets style attributes from script, and does not restrict
    /// egress because a tool for talking to arbitrary services has no fixed
    /// list to restrict it to.
    /// </para>
    /// <para>
    /// An empty string sends no policy at all. That exists for the embedded
    /// host whose own page composes Bowire with something this default
    /// forbids — better an operator who turned it off deliberately than one
    /// who finds a blank workbench and no explanation.
    /// </para>
    /// </remarks>
    public string? ContentSecurityPolicy { get; set; }

    /// <summary>
    /// #1062 — the limits a pre-request or post-response script runs under in
    /// the workbench: time and memory (QuickJS has no statement count; time
    /// covers a runaway loop there). The <c>bowire</c> tool sets them from
    /// <c>Bowire:Scripting:*</c>, the same keys <c>bowire test</c> reads.
    /// </summary>
    public Kuestenlogik.Bowire.Scripting.BowireScriptLimits ScriptLimits { get; set; } = new();

    /// <summary>
    /// Single discovery URL. Kept for backwards compatibility; when set, the
    /// value is merged into <see cref="ServerUrls"/> automatically.
    /// </summary>
    /// <remarks>
    /// Prefer <see cref="ServerUrls"/> for new code. When <c>null</c> (the
    /// default in embedded mode), Bowire discovers services against the host
    /// it is embedded in — no extra URL needed.
    /// </remarks>
    public string? ServerUrl { get; set; }

    /// <summary>
    /// One or more discovery URLs for standalone or multi-target setups.
    /// Every installed protocol plugin tries every URL in parallel; the
    /// matching plugin wins per URL.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Typical uses:
    /// </para>
    /// <list type="bullet">
    /// <item><description>Running Bowire as a sidecar / CLI against a deployed service.</description></item>
    /// <item><description>Aggregating several microservices (gRPC + REST + SignalR) in one session.</description></item>
    /// <item><description>Comparing staging vs production side-by-side.</description></item>
    /// </list>
    /// </remarks>
    public List<string> ServerUrls { get; } = [];

    /// <summary>
    /// Plugin ids to exclude from the assembly-scan registry — handy
    /// when one of the installed plugins fails to load (broken DLL,
    /// missing dependency) or its discovery probe is too expensive
    /// for the current host's network. Wire it via
    /// <c>Bowire:DisabledPlugins</c> in <c>appsettings.json</c>, the
    /// <c>--disable-plugin</c> CLI flag, or by appending to this
    /// list directly when calling <c>AddBowire(opts =&gt;
    /// opts.DisabledPlugins.Add("grpc"))</c>. Matched case-
    /// insensitively against <see cref="IBowireProtocol.Id"/>.
    /// </summary>
    public List<string> DisabledPlugins { get; } = [];

    /// <summary>
    /// Whether Bowire finds its protocol plugins by scanning the loaded
    /// <c>Kuestenlogik.Bowire*</c> assemblies (the default). Set it to
    /// <c>false</c> in <c>AddBowire(o =&gt; o.ScanForProtocols = false)</c>
    /// and register each protocol with
    /// <see cref="BowireServiceCollectionExtensions.AddBowireProtocol{TProtocol}(Microsoft.Extensions.DependencyInjection.IServiceCollection)"/>
    /// to keep the reflection of the scan out of a trimmed or AOT host
    /// (#997). Sidecar plugins are still found from their manifests. Read at
    /// <c>AddBowire</c> time; setting it in the <c>MapBowire</c> callback
    /// has no effect.
    /// </summary>
    public bool ScanForProtocols { get; set; } = true;

    /// <summary>
    /// When <c>true</c>, the workbench is locked to its configured server
    /// URLs: the server-URL input in the UI is read-only, and every
    /// server-side endpoint that dials a target (invoke, streaming,
    /// channels, discovery, fuzz, parallel runs) refuses any other URL with
    /// a 403 problem-details response. Use this for CI, demos, or hardened
    /// deployments where users may browse the pre-configured service but
    /// must not point the workbench — and the host it runs on — at other
    /// hosts.
    /// </summary>
    /// <remarks>
    /// The allowed set is <see cref="ServerUrl"/>, <see cref="ServerUrls"/>,
    /// <see cref="AllowedServerUrls"/> and, in <see cref="BowireMode.Embedded"/>
    /// mode, the host's own origin. See
    /// <see cref="Net.BowireTargetPolicy"/> for how URLs are compared.
    /// </remarks>
    public bool LockServerUrl { get; set; }

    /// <summary>
    /// Additional server URLs the server-side endpoints may dial besides
    /// <see cref="ServerUrl"/> / <see cref="ServerUrls"/>. A non-empty list
    /// switches target enforcement on even without
    /// <see cref="LockServerUrl"/>: the UI stays editable, but a target
    /// outside the configured set is refused with a 403. Each entry is a
    /// URL whose path acts as a base path (<c>https://api.example.com/v1</c>
    /// also allows <c>https://api.example.com/v1/orders</c>); a
    /// <c>hint@</c> prefix is ignored. Bound from
    /// <c>Bowire:AllowedServerUrls</c> and <c>--allowed-server-url</c> by the
    /// CLI tool.
    /// </summary>
    public List<string> AllowedServerUrls { get; } = [];

    /// <summary>
    /// Origins besides Bowire's own from which a browser may open the call
    /// channel's WebSocket (<c>{basePath}/api/v1/channel</c>), as
    /// <c>scheme://host[:port]</c>. A browser lets a page read what comes back
    /// on a WebSocket of another site, so an upgrade whose <c>Origin</c> is
    /// neither the request's own nor listed here is refused with 403. A client
    /// that sends no <c>Origin</c> (not a browser) is not affected. Bound from
    /// <c>Bowire:AllowedChannelOrigins</c> by the CLI tool.
    /// </summary>
    public List<string> AllowedChannelOrigins { get; } = [];

    /// <summary>
    /// Identity-provider URLs the auth helpers may call on the caller's
    /// behalf — the OAuth token proxies (<c>/api/auth/oauth-*</c>), the
    /// custom-token proxy (<c>/api/auth/custom-token</c>) and auth-flow
    /// capture. Token endpoints usually live on another host than the API,
    /// so they are listed separately from <see cref="AllowedServerUrls"/>.
    /// </summary>
    /// <remarks>
    /// Checked whenever <see cref="LockServerUrl"/> is set or either
    /// allowlist is non-empty; the auth helpers may then call the server URLs
    /// plus these. A non-empty list on its own restricts only the auth
    /// helpers, not invoke/discovery. Same matching rules as
    /// <see cref="AllowedServerUrls"/> (the path is a base path, so
    /// <c>https://idp.example.com/realms/acme</c> covers its
    /// <c>…/protocol/openid-connect/token</c>). Bound from
    /// <c>Bowire:AllowedAuthUrls</c> and <c>--allowed-auth-url</c> by the CLI
    /// tool.
    /// </remarks>
    public List<string> AllowedAuthUrls { get; } = [];

    /// <summary>
    /// When <c>true</c>, the sidebar lists well-known internal services such
    /// as <c>grpc.reflection.v1alpha.ServerReflection</c> and the gRPC health
    /// endpoint. Useful for debugging reflection itself; hidden by default
    /// because it clutters the service tree for most users.
    /// </summary>
    public bool ShowInternalServices { get; set; }

    /// <summary>
    /// Host stance on seeding a workspace for first-run users. Tri-state:
    /// <list type="bullet">
    /// <item><description><c>null</c> (the default) — no host stance. The
    /// workbench resolves it from <see cref="Mode"/>: an
    /// <see cref="BowireMode.Embedded"/> host seeds one workspace named
    /// after the host app and lands on the Discover rail, because the
    /// host's own API is already the subject and an empty Home reads as a
    /// dead end. A <see cref="BowireMode.Standalone"/> install keeps the
    /// empty Home + "Create your first workspace" CTA so the operator
    /// learns the concept before pointing at anything.</description></item>
    /// <item><description><c>true</c> / <c>false</c> — an explicit host
    /// stance. It wins over the per-browser Settings → General toggle,
    /// which is then shown read-only.</description></item>
    /// </list>
    /// Set from appsettings.json (<c>Bowire:AutoCreateInitialWorkspace</c>),
    /// the <c>--auto-create-initial-workspace</c> CLI flag, or directly on
    /// the options object in an embedded host.
    /// </summary>
    public bool? AutoCreateInitialWorkspace { get; set; }

    /// <summary>
    /// UI operating mode — controls whether the URL bar is shown and whether
    /// service discovery runs in-process or against remote URLs.
    /// </summary>
    /// <remarks>
    /// Defaults to <see cref="BowireMode.Embedded"/> because
    /// <c>app.MapBowire()</c> implies an in-process host. The standalone
    /// <c>dotnet tool</c> (<c>Kuestenlogik.Bowire.Tool</c>) flips this to
    /// <see cref="BowireMode.Standalone"/> explicitly.
    /// </remarks>
    public BowireMode Mode { get; set; } = BowireMode.Embedded;

    /// <summary>
    /// Override for the user-local schema-hints file path. When
    /// <c>null</c> (the default), Bowire resolves to
    /// <c>~/.bowire/schema-hints.json</c> — the canonical location
    /// described by the frame-semantics-framework ADR. Set this to
    /// redirect the file (e.g. for tests that need an isolated path,
    /// or for hardened deployments that pin the location). Setting it
    /// to the empty string disables the user-local layer entirely;
    /// only the project-local file (when present) and session edits
    /// will contribute to <c>User</c>-priority annotations.
    /// </summary>
    public string? SchemaHintsPath { get; set; }

    /// <summary>
    /// When <c>true</c>, the five built-in
    /// <c>IBowireFieldDetector</c>s shipped by Bowire core
    /// (WGS84 coordinate, GeoJSON Point, image bytes, audio bytes,
    /// timestamp) are NOT registered. Useful for hardened deployments
    /// that want to ship their own detector set without the
    /// built-ins racing them, or for tests pinning a deterministic
    /// detector list. The <see cref="Semantics.Detectors.IFrameProber"/>
    /// singleton is still registered — it just has nothing to run
    /// until the host adds its own detectors to the container.
    /// </summary>
    public bool DisableBuiltInDetectors { get; set; }

    /// <summary>
    /// Basemap that the MapLibre map widget paints under its pins. Read
    /// from <c>Bowire:MapBasemap</c> when surfaced through configuration;
    /// flows out to the JS bundle as <c>window.__BOWIRE_CONFIG__.mapBasemap</c>
    /// for the widget's <c>bowireMapBasemapSpec()</c> to consume.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three shapes the widget accepts:
    /// </para>
    /// <list type="bullet">
    ///   <item><description>Named alias — <c>"osm"</c> (OpenStreetMap raster tiles),
    ///   <c>"satellite"</c> (ESRI World Imagery), <c>"demotiles"</c> (MapLibre's
    ///   free demo vector style — the implicit default when this is null),
    ///   or <c>"none"</c> for the true offline blank-style fallback.</description></item>
    ///   <item><description>Custom raster URL — anything with <c>{z}/{x}/{y}</c>
    ///   placeholders is treated as a tile-server URL the widget wraps in its
    ///   own raster style.</description></item>
    ///   <item><description>Custom style URL — a URL ending in <c>.json</c> is
    ///   treated as a MapLibre style.json that the map constructor consumes
    ///   directly.</description></item>
    /// </list>
    /// <para>
    /// Unset (the default) means "let the widget pick its built-in default" —
    /// currently the demotiles vector style. The opt-in aliases each contact
    /// exactly one documented external host (locked down by the
    /// <c>MapLibreOfflineLockdownTests</c>); no implicit external egress
    /// happens until an operator sets this key.
    /// </para>
    /// </remarks>
    public string? MapBasemap { get; set; }

    /// <summary>
    /// Seconds of track the control panel's map keeps behind the vehicle
    /// (#1195). Read from <c>Bowire:MapTrackSeconds</c>; flows out to the JS
    /// bundle as <c>window.__BOWIRE_CONFIG__.mapTrackSeconds</c>. Unset, the
    /// map shows the vehicle without a track.
    /// </summary>
    public double? MapTrackSeconds { get; set; }

    /// <summary>
    /// Registers this Bowire with a central Bowire hub (#128). Off until
    /// <see cref="AgentHub.BowireAgentOptions.HubUrl"/> is set here or as
    /// <c>Bowire:Agent:HubUrl</c>.
    /// </summary>
    public AgentHub.BowireAgentOptions Agent { get; } = new();
}

/// <summary>
/// Bowire UI operating mode — chooses between in-process discovery
/// (embedded) and user-driven URL entry (standalone).
/// </summary>
public enum BowireMode
{
    /// <summary>
    /// In-process: the URL bar is hidden and services are discovered via the
    /// host's <see cref="System.IServiceProvider"/>. Any URLs configured via
    /// <see cref="BowireOptions.ServerUrls"/> are still used silently for
    /// transport-level discovery (e.g. MQTT broker introspection, OData
    /// <c>$metadata</c> fetches).
    /// </summary>
    Embedded,

    /// <summary>
    /// External: the URL bar is visible and the user can add / edit /
    /// remove discovery URLs at runtime. Used by the standalone CLI tool
    /// and any hosted test environment where Bowire is not colocated with
    /// the target service.
    /// </summary>
    Standalone
}

/// <summary>
/// Initial colour theme for the Bowire UI. Users can always override this
/// from the theme toggle in the header; the selected theme is persisted per
/// browser in <c>localStorage</c>.
/// </summary>
public enum BowireTheme
{
    /// <summary>Dark theme (default).</summary>
    Dark,

    /// <summary>Light theme.</summary>
    Light
}
