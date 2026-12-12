// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.App.Configuration;

/// <summary>
/// Typed configuration for <c>bowire</c>'s browser-UI mode (the default
/// when no subcommand is given). Bound from the shared
/// <see cref="BowireConfiguration"/> stack — appsettings.json +
/// <c>BOWIRE_*</c> env vars + CLI flags — so every knob reads from one
/// place regardless of how the user configured it.
/// </summary>
/// <remarks>
/// <para>
/// Keys sit under the <c>Bowire</c> section:
/// </para>
/// <code>
/// {
///   "Bowire": {
///     "Port": 5080,
///     "Title": "My Bowire",
///     "ServerUrl": "http://api.example.com",
///     "NoBrowser": false,
///     "EnableMcpAdapter": false
///   }
/// }
/// </code>
/// <para>
/// The matching CLI flags (<c>--port</c>, <c>--title</c>, <c>--url</c>,
/// <c>--no-browser</c>, <c>--enable-mcp-adapter</c>) and prefixed env
/// vars (<c>BOWIRE_Bowire__Port</c> etc.) resolve to the same keys via
/// <see cref="BowireConfiguration.Build"/>.
/// </para>
/// </remarks>
internal sealed class BrowserUiOptions
{
    /// <summary>
    /// TCP port the local HTTP server binds to. Defaults to 5080.
    /// </summary>
    /// <remarks>
    /// <c>0</c> is legal and means "let the OS pick a free one" (#615). It is
    /// only useful together with <see cref="PortFile"/>, since otherwise
    /// nothing can find out where the workbench landed.
    /// </remarks>
    public int Port { get; set; } = 5080;

    /// <summary>
    /// Whether <see cref="Port"/> came from the operator rather than from the
    /// default above (#634).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The distinction decides whether Bowire may call <c>UseUrls</c>, which
    /// sits at the top of ASP.NET's configuration precedence and therefore
    /// discards <c>ASPNETCORE_URLS</c> and <c>Kestrel:Endpoints</c> outright.
    /// A port the operator typed is a choice and may win. A port we picked
    /// because nobody said anything is not, and applying it as though it were
    /// is how a configured HTTPS endpoint ended up silently serving plaintext
    /// on 5080.
    /// </para>
    /// <para>
    /// Set by <c>BuildBrowserUiOptions</c> from the presence of the
    /// <c>Bowire:Port</c> key, which <c>--port</c>, <c>BOWIRE_Bowire__Port</c>
    /// and <c>appsettings.json</c> all resolve to.
    /// </para>
    /// </remarks>
    public bool PortExplicit { get; set; }

    /// <summary>
    /// Path to write the bound workbench URL to, once it is bound (#615).
    /// </summary>
    /// <remarks>
    /// The handoff for anything that starts Bowire as a child process — an
    /// editor plugin, a CI harness, a test fixture — instead of scraping the
    /// console banner, which is a log line and is printed before the bind is
    /// known to have succeeded. See <c>PortFile</c> for the contract.
    /// </remarks>
    public string? PortFile { get; set; }

    /// <summary>Title shown in the browser tab + UI header. Defaults to "Bowire".</summary>
    public string Title { get; set; } = "Bowire";

    /// <summary>
    /// Single discovery URL. Populated from <c>--url</c> / <c>appsettings</c>.
    /// When multiple <c>--url</c> flags are passed, the first one lands here;
    /// the rest go into <see cref="ServerUrls"/>.
    /// </summary>
    public string? ServerUrl { get; set; }

    /// <summary>
    /// All configured discovery URLs. Populated by repeated <c>--url</c>
    /// flags or by an array in appsettings.json:
    /// <code>
    /// "Bowire": { "ServerUrls": ["http://a", "http://b"] }
    /// </code>
    /// When non-empty, the browser-UI locks discovery to this list
    /// (users can't point it at arbitrary hosts from the landing page).
    /// </summary>
    public List<string> ServerUrls { get; set; } = [];

    /// <summary>
    /// Extra server URLs the workbench may dial besides <see cref="ServerUrls"/>.
    /// Bound from <c>Bowire:AllowedServerUrls</c> and merged with any
    /// <c>--allowed-server-url</c> flags by
    /// <see cref="BowireConfiguration.BuildBrowserUiOptions"/>, then forwarded
    /// into <see cref="BowireOptions.AllowedServerUrls"/>. Non-empty switches
    /// server-side target enforcement on.
    /// </summary>
    public List<string> AllowedServerUrls { get; set; } = [];

    /// <summary>
    /// Origins besides the workbench's own that may open the call channel's
    /// WebSocket. Bound from <c>Bowire:AllowedChannelOrigins</c>, forwarded
    /// into <see cref="BowireOptions.AllowedChannelOrigins"/>.
    /// </summary>
    public List<string> AllowedChannelOrigins { get; set; } = [];

    /// <summary>
    /// Identity-provider URLs the auth helpers may call. Bound from
    /// <c>Bowire:AllowedAuthUrls</c> and merged with any
    /// <c>--allowed-auth-url</c> flags, then forwarded into
    /// <see cref="BowireOptions.AllowedAuthUrls"/>.
    /// </summary>
    public List<string> AllowedAuthUrls { get; set; } = [];

    /// <summary>
    /// Plugin ids to skip when scanning for protocol implementations.
    /// Bound from <c>Bowire:DisabledPlugins</c> in appsettings.json
    /// and merged with any <c>--disable-plugin</c> CLI flags by
    /// <see cref="BowireConfiguration.BuildBrowserUiOptions"/>.
    /// </summary>
    public List<string> DisabledPlugins { get; set; } = [];

    /// <summary>
    /// Suppress auto-opening the browser on startup. Also implied in
    /// headless environments (<c>DOTNET_RUNNING_IN_CONTAINER</c>,
    /// <c>CI</c>, or when the process isn't user-interactive).
    /// </summary>
    public bool NoBrowser { get; set; }

    /// <summary>
    /// #1073 — show the tray item although the process has a console. A
    /// launch from the Windows desktop shows it anyway; on Linux nothing tells
    /// a menu launch from a terminal, so the desktop entry asks for it.
    /// </summary>
    public bool Tray { get; set; }

    /// <summary>
    /// Expose the discovered services as MCP tools at
    /// <c>/bowire/mcp</c> (opt-in — off by default so a Bowire pointed
    /// at an internal API isn't silently reachable by local MCP clients).
    /// </summary>
    public bool EnableMcpAdapter { get; set; }

    /// <summary>
    /// Host stance on seeding a workspace on first run. Bound from
    /// <c>Bowire:AutoCreateInitialWorkspace</c> and the
    /// <c>--auto-create-initial-workspace</c> flag, then forwarded into
    /// <see cref="BowireOptions.AutoCreateInitialWorkspace"/>.
    /// </summary>
    /// <remarks>
    /// Nullable on purpose: "not configured" has to stay distinguishable
    /// from an explicit <c>false</c>, because only the explicit value
    /// locks the per-browser Settings → General toggle. <c>Bind</c>
    /// leaves it null when the key is absent, which the workbench reads
    /// as "no host stance — use the mode default" (standalone: off).
    /// </remarks>
    public bool? AutoCreateInitialWorkspace { get; set; }

    /// <summary>
    /// Resolved plugin directory. Populated separately by
    /// <see cref="BowireConfiguration.PluginDir"/> so its three-source
    /// precedence (flag → legacy env → appsettings → default) stays in
    /// one place.
    /// </summary>
    public string? PluginDir { get; set; }

    /// <summary>
    /// Basemap alias / tile-URL / style-URL forwarded to the MapLibre
    /// widget via <c>window.__BOWIRE_CONFIG__.mapBasemap</c>. Bound from
    /// <c>Bowire:MapBasemap</c> in appsettings.json and overrideable via
    /// the <c>--map-basemap</c> CLI flag. See
    /// <see cref="BowireOptions.MapBasemap"/> for the accepted shapes.
    /// </summary>
    public string? MapBasemap { get; set; }

    /// <summary>
    /// Seconds of track the control panel's map keeps behind the vehicle,
    /// bound from <c>Bowire:MapTrackSeconds</c>. See
    /// <see cref="BowireOptions.MapTrackSeconds"/>.
    /// </summary>
    public double? MapTrackSeconds { get; set; }

    /// <summary>
    /// True when the user (or config) locked discovery to a fixed URL
    /// list — the UI disables the URL input in that case, and the
    /// server-side endpoints refuse every target outside
    /// <see cref="ServerUrls"/> + <see cref="AllowedServerUrls"/>.
    /// </summary>
    public bool LockServerUrl => ServerUrls.Count > 0;

    /// <summary>Primary URL for status messages and the MCP adapter's default base.</summary>
    public string PrimaryUrl => ServerUrl ?? ServerUrls.FirstOrDefault() ?? "";
}
