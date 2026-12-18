// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.App.Plugins;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.App.Configuration;

/// <summary>
/// Shared <see cref="IConfiguration"/> bootstrap for the <c>bowire</c> CLI.
/// Built once at the very start of <c>Program.cs</c>, before plugin loading
/// (which has to happen before ASP.NET's own <c>WebApplication.CreateBuilder</c>
/// runs its reflection pass), so the same config keys reach plugin loading
/// in browser-UI mode <i>and</i> the subcommands (<c>plugin</c>,
/// <c>mock</c>, <c>test</c>, …).
/// </summary>
/// <remarks>
/// <para>
/// Config source priority (highest wins) follows standard .NET conventions:
/// </para>
/// <list type="number">
///   <item>Command-line args (<c>--plugin-dir</c>, <c>--port</c>, …)</item>
///   <item>Legacy env-var translation (<c>BOWIRE_PLUGIN_DIR</c> → <c>Bowire:PluginDir</c>)</item>
///   <item>Prefixed environment variables (<c>BOWIRE_</c> prefix stripped; <c>__</c> → <c>:</c>)</item>
///   <item><c>appsettings.{Environment}.json</c> (optional)</item>
///   <item><c>appsettings.json</c> (optional)</item>
/// </list>
/// <para>
/// Per-plugin config follows the convention <c>Bowire:Plugins:&lt;PluginName&gt;</c>.
/// Plugin authors bind their section the standard .NET way inside
/// <c>IBowireProtocolServices.ConfigureServices</c>:
/// </para>
/// <code>
/// services.AddOptions&lt;MqttPluginOptions&gt;()
///         .BindConfiguration("Bowire:Plugins:Mqtt");
/// </code>
/// <para>
/// This works because <c>WebApplication.CreateBuilder(args)</c> registers
/// <see cref="IConfiguration"/> as a DI singleton, and <c>BindConfiguration</c>
/// resolves it lazily at options-resolution time.
/// </para>
/// </remarks>
internal static class BowireConfiguration
{
    /// <summary>Environment variable to select <c>appsettings.{Environment}.json</c>.</summary>
    public const string EnvironmentVarName = "BOWIRE_ENVIRONMENT";

    /// <summary>
    /// CLI flag → config-key mappings. Keeps the dashed flag names users
    /// already type (<c>--plugin-dir</c>) while binding them to idiomatic
    /// colon-separated config keys (<c>Bowire:PluginDir</c>). Adding a new
    /// flag is one line here — no per-command arg-parser changes.
    /// </summary>
    private static readonly Dictionary<string, string> s_switchMappings = new(StringComparer.Ordinal)
    {
        ["--plugin-dir"] = "Bowire:PluginDir",
        ["--port"] = "Bowire:Port",
        ["--port-file"] = "Bowire:PortFile",
        ["-p"] = "Bowire:Port",
        ["--host"] = "Bowire:Host",
        ["--title"] = "Bowire:Title",
        ["--url"] = "Bowire:ServerUrl",
        ["-u"] = "Bowire:ServerUrl",
        ["--no-browser"] = "Bowire:NoBrowser",
        ["--tray"] = "Bowire:Tray",
        ["--enable-mcp-adapter"] = "Bowire:EnableMcpAdapter",
        ["--auto-create-initial-workspace"] = "Bowire:AutoCreateInitialWorkspace",
        ["--update-check"] = "Bowire:PluginUpdateCheck:Enabled",
        ["--telemetry"] = "Bowire:Telemetry:Enabled",
        ["--telemetry-strip-method-labels"] = "Bowire:Telemetry:StripMethodLabels",
        ["--ai-provider"] = "Bowire:Ai:ProviderId",
        ["--ai-endpoint"] = "Bowire:Ai:Endpoint",
        ["--ai-model"] = "Bowire:Ai:Model",
        ["--auth-provider"] = "Bowire:Auth:ProviderId",
        // #486 — the interaction server the manual OAST panel (and the scanner)
        // use. Bridged into the web host's IConfiguration in DefaultHostRunner
        // so the workbench service actually reads it, not just the bootstrap cfg.
        ["--oast-server"] = "Bowire:Oast:Server",
        ["--oast-token"] = "Bowire:Oast:Token",
        ["--map-basemap"] = "Bowire:MapBasemap",
        // #680 — outbound network: proxy, bypass list, CA bundle.
        ["--proxy-url"] = "Bowire:Network:ProxyUrl",
        ["--no-proxy"] = "Bowire:Network:NoProxy",
        ["--ca-bundle"] = "Bowire:Network:CaBundle",
        // Subcommand-specific flags that also appear in the top-level
        // pass (because Program.cs builds the bootstrap config from the
        // whole arg list to resolve --plugin-dir). Bind them to
        // throwaway keys so AddCommandLine doesn't reject single-dash
        // short switches as unknown. The real bindings happen inside
        // the subcommand configs.
        ["--verbose"] = "Bowire:_Verbose",
        ["-v"] = "Bowire:_Verbose",
        ["-plaintext"] = "Bowire:_Plaintext",
        ["--plaintext"] = "Bowire:_Plaintext",
        ["--compact"] = "Bowire:_Compact",
        ["--no-watch"] = "Bowire:_NoWatch",
        ["--stateful"] = "Bowire:_Stateful",
        ["--stateful-once"] = "Bowire:_StatefulOnce",
        ["--loop"] = "Bowire:_Loop",
        ["--loop-interval-ms"] = "Bowire:_LoopIntervalMs"
    };

    /// <summary>
    /// Flags that are bare toggles on the CLI (<c>--no-browser</c>)
    /// rather than key=value pairs. <see cref="ExpandBooleanFlags"/>
    /// rewrites them into the <c>--flag true</c> form so
    /// <c>AddCommandLine</c> can parse them — otherwise a bare flag
    /// would be interpreted as a key whose value is the next positional
    /// arg (or skipped entirely).
    /// </summary>
    /// <remarks>
    /// The union of every subcommand's bare-boolean flags so the
    /// top-level config builder doesn't misinterpret a subcommand flag
    /// (e.g. <c>plugin list --verbose --plugin-dir foo</c>). Each
    /// subcommand's builder still uses its own narrow set; this one is
    /// only for the pre-subcommand pass.
    /// </remarks>
    private static readonly HashSet<string> s_booleanFlags = new(StringComparer.Ordinal)
    {
        "--no-browser",
        "--tray",
        "--enable-mcp-adapter",
        "--auto-create-initial-workspace",
        "--update-check",
        "--no-watch",
        "--stateful",
        "--stateful-once",
        "--loop",
        "-plaintext",
        "--plaintext",
        "--verbose",
        "-v",
        "--compact"
    };

    /// <summary>
    /// Env-var → config-key translation for the short-form names Bowire
    /// already documented before the config stack existed. New options
    /// should use the standard <c>BOWIRE_Bowire__KeyName</c> shape
    /// (handled by <c>AddEnvironmentVariables("BOWIRE_")</c> directly,
    /// which strips the prefix and turns <c>__</c> into <c>:</c>).
    /// </summary>
    private static readonly Dictionary<string, string> s_legacyEnvVars = new(StringComparer.Ordinal)
    {
        [BowirePluginOptions.EnvVarName] = BowirePluginOptions.ConfigurationKey
    };

    /// <summary>
    /// Build the shared configuration. Pass the same <paramref name="args"/>
    /// into any downstream <c>CreateBuilder(args)</c> so the full ASP.NET
    /// config stack sees the same CLI overrides and nothing contradicts.
    /// </summary>
    public static IConfiguration Build(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return BuildCore(args, s_switchMappings, s_booleanFlags);
    }

    /// <summary>
    /// Shared builder used by the top-level <see cref="Build"/> and by
    /// every subcommand's config (each passes its own switch-mapping +
    /// boolean-flag set). All four config layers (appsettings, env,
    /// legacy env, CLI) read from the same sources — only the final
    /// AddCommandLine mapping shifts, so <c>bowire --port 5080</c> hits
    /// <c>Bowire:Port</c> while <c>bowire mock --port 6000</c> hits
    /// <c>Bowire:Mock:Port</c>.
    /// </summary>
    private static IConfiguration BuildCore(
        string[] args,
        IDictionary<string, string> switchMappings,
        HashSet<string> booleanFlags)
    {
        // #818 — --auth-<provider>-<setting> flags become Bowire:Auth:* entries;
        // AddCommandLine would file them under a meaningless root key.
        var (cliArgs, authSettings) = AuthProviderFlags.Extract(args);

        // AddCommandLine treats `--no-browser` (no value) ambiguously; an
        // explicit `true` behind the bare flag makes the binding obvious.
        var expandedArgs = ExpandBooleanFlags(cliArgs, booleanFlags, switchMappings);

        var environment =
            Environment.GetEnvironmentVariable(EnvironmentVarName)
            ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
            ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? "Production";

        var legacyEnvBindings = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (envName, configKey) in s_legacyEnvVars)
        {
            var value = Environment.GetEnvironmentVariable(envName);
            // Whitespace counts as unset. This layer outranks appsettings,
            // so an all-blank BOWIRE_PLUGIN_DIR used to shadow a perfectly
            // good Bowire:PluginDir from the config file — and then read
            // back as null, because PluginDir() rejects whitespace. The
            // two guards have to agree on what "empty" means.
            if (!string.IsNullOrWhiteSpace(value))
            {
                legacyEnvBindings[configKey] = value;
            }
        }

        // The base path drives where appsettings.json is looked up. Prefer
        // the current directory (where the user launched `bowire` from)
        // so project-local config works without an absolute path; fall
        // back to the tool's install directory so the dotnet-tool install
        // can still ship defaults alongside the binary.
        var cwd = Directory.GetCurrentDirectory();

        var builder = new ConfigurationBuilder()
            .SetBasePath(cwd)
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile($"appsettings.{environment}.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables(prefix: "BOWIRE_")
            .AddInMemoryCollection(legacyEnvBindings)
            .AddCommandLine(expandedArgs, switchMappings)
            .AddInMemoryCollection(authSettings);

        return builder.Build();
    }

    /// <summary>
    /// Bind the browser-UI configuration section and merge in any
    /// multi-value <c>--url</c> flags from the command line. Multi-URL
    /// is the one shape AddCommandLine's switch mappings can't handle
    /// natively (last-wins semantics), so repeated flags get collected
    /// here and appended to <see cref="BrowserUiOptions.ServerUrls"/>
    /// on top of whatever appsettings.json provided.
    /// </summary>
    public static BrowserUiOptions BuildBrowserUiOptions(IConfiguration configuration, string[] args)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(args);

        var options = new BrowserUiOptions();
        configuration.GetSection("Bowire").Bind(options);

        // #634 — the binder cannot tell a configured 5080 from the default
        // 5080, and the difference decides whether Bowire is allowed to
        // override ASPNETCORE_URLS / Kestrel:Endpoints. The key's presence is
        // the only place that information still exists.
        options.PortExplicit = configuration["Bowire:Port"] is { Length: > 0 };

        var cliUrls = ExtractRepeatedUrls(args);
        cliUrls.AddRange(ReadUrlFiles(args));
        if (cliUrls.Count > 0)
        {
            // CLI wins — replace appsettings' list entirely so users
            // can override a config-file default by retyping --url.
            options.ServerUrls.Clear();
            options.ServerUrls.AddRange(cliUrls);
        }

        // --disable-plugin merges with whatever Bowire:DisabledPlugins
        // already gave us. Repeated flag and comma-separated forms are
        // both supported (System.CommandLine handles repeats; we split
        // each captured token on ','). Same idea as ServerUrls but no
        // 'CLI wins' replace — disabling on top of the appsettings list
        // is the natural intent.
        var cliDisabled = ExtractRepeatedTokens(args, "--disable-plugin");
        foreach (var raw in cliDisabled)
        {
            var fresh = raw
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(part => !options.DisabledPlugins.Contains(part, StringComparer.OrdinalIgnoreCase));
            foreach (var part in fresh)
            {
                options.DisabledPlugins.Add(part);
            }
        }

        // --allowed-server-url / --allowed-auth-url merge with their
        // Bowire:* lists the same way --disable-plugin does: repeatable,
        // comma-separable, additive.
        MergeRepeatedList(args, "--allowed-server-url", options.AllowedServerUrls);
        MergeRepeatedList(args, "--allowed-auth-url", options.AllowedAuthUrls);

        // Keep ServerUrl and ServerUrls in sync. When the list is
        // non-empty the primary is always its first element — this
        // matters most when AddCommandLine's switch mapping picked the
        // *last* --url (last-wins scalar semantics) but the manual
        // repeated-flag extraction captured the full list in order.
        if (options.ServerUrls.Count > 0)
        {
            options.ServerUrl = options.ServerUrls[0];
        }
        else if (!string.IsNullOrEmpty(options.ServerUrl))
        {
            options.ServerUrls.Add(options.ServerUrl);
        }

        options.PluginDir = PluginDir(configuration);
        return options;
    }

    // Walk the raw args once and pull out every --url / -u value. Kept
    // separate from AddCommandLine so the multi-value shape survives —
    // switch mappings overwrite, which is correct for scalar knobs but
    // wrong for a list that users expect to grow with each flag.
    private static List<string> ExtractRepeatedUrls(string[] args)
    {
        var urls = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.StartsWith("--url=", StringComparison.Ordinal))
            {
                urls.Add(a["--url=".Length..]);
            }
            else if (a.StartsWith("-u=", StringComparison.Ordinal))
            {
                urls.Add(a["-u=".Length..]);
            }
            else if ((a == "--url" || a == "-u") && i + 1 < args.Length)
            {
                urls.Add(args[++i]);
            }
        }
        return urls;
    }

    /// <summary>
    /// Read every <c>--url-file</c> and return the URLs inside, in order.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The option was declared on the root command and documented in
    /// <c>docs/setup/sidecar.md</c> for months, but nothing ever read it
    /// (#604). Passing it was silently a no-op: Bowire started, discovered
    /// nothing, and the docs said it should have worked. A flag that does not
    /// exist fails loudly and the operator moves on; one that parses and does
    /// nothing costs an afternoon.
    /// </para>
    /// <para>
    /// Blank lines and <c>#</c> comments are skipped so a list can be
    /// annotated and sections commented out — the whole point of keeping URLs
    /// in a file rather than on the command line. Everything else is taken
    /// verbatim; validating URL shape belongs to discovery, which already
    /// reports what it could not reach.
    /// </para>
    /// <para>
    /// A missing file, an unreadable one, or one with no usable lines is a
    /// hard error naming the path. Quiet is exactly the failure mode this
    /// method exists to remove, so degrading to an empty list would
    /// reintroduce it in a new place.
    /// </para>
    /// </remarks>
    private static List<string> ReadUrlFiles(string[] args)
    {
        var urls = new List<string>();

        foreach (var path in ExtractRepeatedTokens(args, "--url-file"))
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                throw new InvalidOperationException(
                    $"--url-file '{path}' could not be read: {ex.Message}", ex);
            }

            var found = lines
                .Select(line => line.Trim())
                .Where(line => line.Length > 0 && !line.StartsWith('#'))
                .ToList();

            if (found.Count == 0)
            {
                throw new InvalidOperationException(
                    $"--url-file '{path}' contains no URLs (blank lines and lines starting with '#' are ignored).");
            }

            urls.AddRange(found);
        }

        return urls;
    }

    /// <summary>
    /// Generic version of <see cref="ExtractRepeatedUrls"/> for any
    /// repeated string-array CLI flag. Captures both <c>--flag value</c>
    /// and <c>--flag=value</c> forms, in order of appearance. Caller is
    /// responsible for any further splitting (e.g. comma-separated).
    /// </summary>
    private static void MergeRepeatedList(string[] args, string flagName, List<string> target)
    {
        foreach (var raw in ExtractRepeatedTokens(args, flagName))
        {
            var fresh = raw
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(part => !target.Contains(part, StringComparer.OrdinalIgnoreCase));
            foreach (var part in fresh)
            {
                target.Add(part);
            }
        }
    }

    private static List<string> ExtractRepeatedTokens(string[] args, string flagName)
    {
        var prefix = flagName + "=";
        var tokens = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.StartsWith(prefix, StringComparison.Ordinal))
            {
                tokens.Add(a[prefix.Length..]);
            }
            else if (a == flagName && i + 1 < args.Length)
            {
                tokens.Add(args[++i]);
            }
        }
        return tokens;
    }

    /// <summary>
    /// #537 — expand the bare boolean flags using the shared
    /// <see cref="s_booleanFlags"/> vocabulary. Exposed because
    /// <c>BrowserUiHost.DefaultHostRunner</c> feeds the RAW args into a
    /// second <c>AddCommandLine</c> (the one carrying the
    /// <c>--oast-*</c> / <c>--catalogue-*</c> switch mappings), and
    /// <c>CommandLineConfigurationProvider</c> reads the token after a
    /// bare flag as that flag's value — so <c>--no-browser
    /// --catalogue-provider local</c> silently swallowed
    /// <c>--catalogue-provider</c> and the flag did nothing.
    /// </summary>
    internal static string[] ExpandKnownBooleanFlags(string[] args)
        => ExpandBooleanFlags(args, s_booleanFlags, s_switchMappings);

    /// <summary>
    /// Give every bare switch an explicit <c>true</c>, so
    /// <c>AddCommandLine</c> never reads the next switch as its value.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A switch counts as bare when nothing but another switch (or the end
    /// of the line) follows it. That covers the known toggles in
    /// <paramref name="booleanFlags"/> and, since #1235, every switch this
    /// pass does not know: the command line is the whole invocation, so it
    /// carries the subcommands' own toggles too. <c>mcp serve
    /// --allow-arbitrary-urls --plugin-dir C:\x</c> read <c>--plugin-dir</c>
    /// as the value of <c>--allow-arbitrary-urls</c>, the plugin directory was
    /// never set, and the plugins loaded from the default one. Only the order
    /// of the flags decided it.
    /// </para>
    /// <para>
    /// A switch in <paramref name="valueSwitches"/> that is not a toggle takes
    /// a value and is left alone, as is a switch followed by a value: when
    /// the next token is not switch-shaped, the pair means what it says. A
    /// negative number is a value, not a switch.
    /// </para>
    /// </remarks>
    private static string[] ExpandBooleanFlags(
        string[] args, HashSet<string> booleanFlags, IDictionary<string, string> valueSwitches)
    {
        List<string>? expanded = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                // Everything after it is positional; nothing there is a switch.
                if (expanded is not null) expanded.AddRange(args.AsSpan(i).ToArray());
                break;
            }

            var bare = IsSwitch(arg)
                && (booleanFlags.Contains(arg) || !valueSwitches.ContainsKey(arg))
                && (i + 1 >= args.Length || IsSwitch(args[i + 1]) || args[i + 1] == "--");

            if (bare && expanded is null)
            {
                // First bare switch: copy what came before it.
                expanded = new List<string>(args.Length + 4);
                expanded.AddRange(args.AsSpan(0, i).ToArray());
            }
            expanded?.Add(arg);
            if (bare) expanded!.Add("true");
        }
        return expanded?.ToArray() ?? args;
    }

    /// <summary>
    /// A token that names a switch: starts with a dash, carries no
    /// <c>=</c> value of its own, and is not a negative number.
    /// </summary>
    private static bool IsSwitch(string token)
        => token.Length > 1
            && token[0] == '-'
            && token != "--"
            && !token.Contains('=', StringComparison.Ordinal)
            && !double.TryParse(token, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out _);

    /// <summary>Resolve the active plugin directory.</summary>
    /// <remarks>
    /// Returns the absolute path when a value is configured, or
    /// <c>null</c> when none of the layers set
    /// <see cref="BowirePluginOptions.ConfigurationKey"/> — in which case
    /// <see cref="BowirePluginOptions.Resolve"/> falls back to
    /// <see cref="BowirePluginOptions.DefaultDirectory"/>.
    /// </remarks>
    public static string? PluginDir(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var raw = configuration[BowirePluginOptions.ConfigurationKey];
        return string.IsNullOrWhiteSpace(raw) ? null : Path.GetFullPath(raw);
    }
}
