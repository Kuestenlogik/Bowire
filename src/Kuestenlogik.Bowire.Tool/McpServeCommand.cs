// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.App.Cli;
using Kuestenlogik.Bowire.Mcp;
using Kuestenlogik.Bowire.Mcp.Apps;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Kuestenlogik.Bowire.Control.Tools;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// Handler for <c>bowire mcp serve</c>. Two transports:
/// <list type="bullet">
///   <item><c>--bind stdio</c> (default) — JSON-RPC over stdin/stdout
///         for Claude Desktop / Cursor wiring.</item>
///   <item><c>--bind http</c> — Streamable-HTTP transport at
///         <c>/mcp</c> (standalone-CLI prefix, matches the workbench's
///         own <c>/</c> mount). Embedded hosts that route Bowire under
///         <c>/bowire/</c> use <c>/bowire/mcp</c> via their own
///         <c>MapBowireMcp("/bowire/mcp")</c> call.</item>
/// </list>
/// In stdio mode every console-logger write goes to stderr — the SDK
/// owns stdout for JSON-RPC framing and any stray stdout byte derails
/// the protocol. Since #1231 the process's standard output itself goes to
/// stderr too, and the protocol has the original handle to itself (see
/// <see cref="Cli.StdioProtocolChannel"/>), so a plugin's native output
/// cannot reach the client either.
///
/// <para>
/// Two additional modes layer on top of the transport choice:
/// </para>
/// <list type="bullet">
///   <item><c>--attach &lt;parent-addr&gt;</c> — forwarder mode (#286).
///         No local tool registry; every incoming MCP request is relayed
///         to a running parent Bowire MCP server.</item>
///   <item><c>--token &lt;secret&gt;</c> — bearer-auth gate on the
///         <c>--bind http</c> endpoint. Pair with <c>--attach-token</c>
///         on the child.</item>
/// </list>
/// </summary>
internal static class McpServeCommand
{
    // internal: lets tests intercept the actual stdio/http host launch
    // without spawning a real process or binding a port. Defaults
    // reproduce the original inline behaviour exactly when called with
    // CancellationToken.None.
    /// <summary>
    /// The port <c>--bind http</c> uses when nobody names one (#635).
    /// </summary>
    /// <remarks>
    /// Applied here rather than as the option's default value, because an
    /// option default is indistinguishable from a typed one by the time it
    /// reaches this method — and that difference decides whether the address
    /// may override <c>ASPNETCORE_URLS</c>.
    /// </remarks>
    internal const int DefaultHttpPort = 5081;

    internal static Func<McpServeConfig, CancellationToken, Task<int>> StdioRunner { get; set; } = DefaultServeStdio;
    internal static Func<McpServeConfig, CancellationToken, Task<int>> HttpRunner { get; set; } = DefaultServeHttp;

    /// <summary>
    /// Subset of the <c>RunAsync</c> typed inputs the test seams
    /// need to assert wiring without actually launching a host. Keeps
    /// the seam type-stable when new flags get added.
    /// </summary>
    /// <param name="ConfigureOptions">Applied to the local
    /// <see cref="BowireMcpOptions"/> when not in forwarder mode.</param>
    /// <param name="Port">HTTP-bind port; ignored for stdio.</param>
    /// <param name="PortExplicit">
    /// Whether <paramref name="Port"/> is the operator's choice rather than the
    /// built-in default (#635). Only the former may override the address
    /// ASP.NET was configured with.
    /// </param>
    /// <param name="AllowArbitraryUrls">Mirror of <see cref="BowireMcpOptions.AllowArbitraryUrls"/>.</param>
    /// <param name="NoEnvAllowlist">Inverse of <see cref="BowireMcpOptions.LoadAllowlistFromEnvironments"/>.</param>
    /// <param name="AllowInvoke">Inverse of <see cref="BowireMcpOptions.LoadAllowlistFromTypedUrls"/>'s default-off.</param>
    /// <param name="NoConfirm">Inverse of <see cref="BowireMcpOptions.RequireConfirmationForMutations"/>.</param>
    /// <param name="Io">Diagnostic sink (stderr in stdio mode, stdout in http mode).</param>
    /// <param name="AttachEndpoint">Forwarder target; <c>null</c> disables forwarder mode.</param>
    /// <param name="AttachToken">Bearer token sent to the parent during forwarding.</param>
    /// <param name="ServerToken">Bearer token expected on inbound requests in <c>--bind http</c>.</param>
    /// <param name="MockSources">The loaded plugins' mock contributions for <c>bowire.mock.start</c> (#1105); null when no loader was passed.</param>
    internal sealed record McpServeConfig(
        Action<BowireMcpOptions> ConfigureOptions,
        int Port,
        bool AllowArbitraryUrls,
        bool NoEnvAllowlist,
        bool AllowInvoke,
        bool NoConfirm,
        CommandIo Io,
        Uri? AttachEndpoint = null,
        string? AttachToken = null,
        string? ServerToken = null,
        bool PortExplicit = false,
        BowireMcpMockSources? MockSources = null);

    public static Task<int> RunAsync(string bind, int port, bool allowArbitraryUrls, bool noEnvAllowlist)
        => RunAsync(bind, port, allowArbitraryUrls, noEnvAllowlist,
            allowInvoke: false, noConfirm: false,
            stdout: null, stderr: null, ct: CancellationToken.None);

    public static Task<int> RunAsync(string bind, int port, bool allowArbitraryUrls, bool noEnvAllowlist,
        bool allowInvoke, bool noConfirm)
        => RunAsync(bind, port, allowArbitraryUrls, noEnvAllowlist,
            allowInvoke, noConfirm, stdout: null, stderr: null, ct: CancellationToken.None);

    // internal: tests pass a pre-cancelled token so DefaultServeStdio /
    // DefaultServeHttp exit promptly without blocking on stdin/stdout
    // or a Kestrel socket. Public surface is the CT-less overload above
    // — production callers keep that.
    internal static Task<int> RunAsync(string bind, int? port, bool allowArbitraryUrls, bool noEnvAllowlist,
        bool allowInvoke = false, bool noConfirm = false,
        TextWriter? stdout = null, TextWriter? stderr = null,
        string? attach = null, string? attachToken = null, string? token = null,
        Kuestenlogik.Bowire.App.Plugins.IBowirePluginLoader? plugins = null,
        CancellationToken ct = default)
    {
        Action<BowireMcpOptions> configureOpts = o =>
        {
            o.AllowArbitraryUrls = allowArbitraryUrls;
            o.LoadAllowlistFromEnvironments = !noEnvAllowlist;
            // --allow-invoke widens the allowlist to every URL the
            // user has typed at least once (~/.bowire/typed-urls.json).
            // Strictly additive — combines with the environments seed,
            // never narrows it.
            o.LoadAllowlistFromTypedUrls = allowInvoke;
            // --no-confirm drops the pending-confirmation gate on
            // mutator tools. Default-on so an interactive user gets
            // the safety net by default; agents with their own approval
            // pipeline opt out.
            o.RequireConfirmationForMutations = !noConfirm;
        };

        // Stdio-mode caveat: the JSON-RPC framing the SDK does owns
        // process Console.Out. The CommandIo here is the *diagnostic*
        // sink (the WARNING blob that lands on stderr), not the
        // protocol stream — so it's safe to redirect even in --bind stdio.
        var io = CommandIo.Resolve(stdout, stderr);

        Uri? attachUri = null;
        if (!string.IsNullOrWhiteSpace(attach)
            && !BowireForwardingMcpTransport.TryParseAttachEndpoint(attach, out attachUri, out var parseError))
        {
            return Fail(parseError, io);
        }

        var cfg = new McpServeConfig(
            configureOpts, port ?? DefaultHttpPort, allowArbitraryUrls, noEnvAllowlist,
            allowInvoke, noConfirm, io,
            AttachEndpoint: attachUri,
            AttachToken: string.IsNullOrEmpty(attachToken) ? null : attachToken,
            ServerToken: string.IsNullOrEmpty(token) ? null : token,
            PortExplicit: port.HasValue,
            // #1105 — the loaded plugins' mock contributions, so
            // bowire.mock.start can start a schema mock as `bowire mock --schema` does.
            MockSources: plugins is null ? null : new BowireMcpMockSources(
                plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockSchemaSource>(),
                plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockLiveSchemaHandler>(),
                plugins.EnumerateServices<Kuestenlogik.Bowire.Mocking.IBowireMockHostingExtension>(),
                // #1103 — the same store `bowire mock --mock-config` resolves auth recordings from.
                new WorkbenchAuthRecordingResolver()));

        return bind switch
        {
            "stdio" => StdioRunner(cfg, ct),
            "http" => HttpRunner(cfg, ct),
            _ => Fail($"Unknown --bind value: {bind} (expected 'stdio' or 'http').", io)
        };
    }

    private static async Task<int> DefaultServeStdio(McpServeConfig cfg, CancellationToken ct)
    {
        var builder = Host.CreateApplicationBuilder(Kuestenlogik.Bowire.Hosting.BowireHostArgs.With());

        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        if (cfg.AttachEndpoint is not null)
        {
            // Forwarder mode — no local tools / resources / prompts.
            // Every incoming JSON-RPC request goes upstream.
            builder.Services
                .AddBowireMcpForwarder(cfg.AttachEndpoint, cfg.AttachToken)
                .WithProtocolOnStdio();

            await cfg.Io.Err.WriteLineAsync(
                $"[bowire-mcp] --attach {cfg.AttachEndpoint} — forwarder mode (stdio). "
                + (cfg.AttachToken is null ? "(no token)" : "(bearer token set)")).ConfigureAwait(false);
            if (cfg.AllowArbitraryUrls || cfg.AllowInvoke || cfg.NoConfirm)
            {
                await cfg.Io.Err.WriteLineAsync(
                    "[bowire-mcp] --attach overrides local tool flags (--allow-arbitrary-urls, --allow-invoke, --no-confirm); the parent's configuration is in effect.").ConfigureAwait(false);
            }
        }
        else
        {
            // #563 — flow-capture seam so bowire.auth-recording.capture-flow can
            // run a login chain (outbound, confirm-gated) and store the token.
            builder.Services.AddSingleton<Kuestenlogik.Bowire.Mocking.IAuthFlowCapturer, Kuestenlogik.Bowire.App.Cli.AuthFlowCapturer>();
            // #802 — bowire.test.run runs what `bowire test` runs; the runner lives here.
            builder.Services.AddSingleton<Kuestenlogik.Bowire.Mcp.Tasks.IBowireTestRunner, Kuestenlogik.Bowire.App.Cli.McpTestRunner>();
            if (cfg.MockSources is { } mockSources) builder.Services.AddSingleton(mockSources);
            // #1059 - the limits of the scripts bowire.invoke runs.
            builder.Services.PostConfigure<BowireMcpOptions>(o =>
                o.ScriptLimits ??= Kuestenlogik.Bowire.Scripting.BowireScriptLimits.FromConfiguration(builder.Configuration));
            builder.Services
                .AddBowireMcp(cfg.ConfigureOptions)
                .WithProtocolOnStdio()
                .WithTools<BowireMcpTools>()
                .WithTools<Kuestenlogik.Bowire.Mcp.Tasks.BowireMcpTestTools>()
                // #1226: bowire.control.*, held to the allowlist bowire.invoke is.
                .WithBowireControlTools(sp => BowireMcpAllowlist.RefuseUrl(sp.GetRequiredService<IOptions<BowireMcpOptions>>().Value))
                .WithResources<BowireMcpResources>()
                .WithPrompts<BowireMcpPrompts>()
                // #811 - after the tools: their [McpAppUi] become _meta.ui here.
                .WithBowireMcpApps();

            if (cfg.AllowArbitraryUrls)
                await cfg.Io.Err.WriteLineAsync("[bowire-mcp] WARNING: --allow-arbitrary-urls set; bowire.invoke / bowire.subscribe accept any URL the agent supplies.").ConfigureAwait(false);
            if (cfg.AllowInvoke)
                await cfg.Io.Err.WriteLineAsync("[bowire-mcp] --allow-invoke set: seeding allowlist from ~/.bowire/typed-urls.json (in addition to environments.json).").ConfigureAwait(false);
            if (cfg.NoConfirm)
                await cfg.Io.Err.WriteLineAsync("[bowire-mcp] --no-confirm set: mutator tools (bowire.mock.start, bowire.record.start) execute without the two-step confirmation gate.").ConfigureAwait(false);
        }

        try
        {
            await builder.Build().RunAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* graceful shutdown */ }
        return 0;
    }

    /// <summary>
    /// #1231 — the stdio transport on the handle <see cref="StdioProtocolChannel"/>
    /// kept for the protocol, so nothing the process prints on its standard
    /// output reaches the client. Program.cs claims it before the plugins load;
    /// this only reads it, so a test that runs the stdio host in-process keeps
    /// its own standard output. Without a claim (or where the platform refused
    /// the move) it is the plain stdio transport.
    /// </summary>
#pragma warning disable CA2000 // the transport owns standard input for the life of the process, as WithStdioServerTransport does
    private static IMcpServerBuilder WithProtocolOnStdio(this IMcpServerBuilder builder)
        => StdioProtocolChannel.Output is { } output
            ? builder.WithStreamServerTransport(Console.OpenStandardInput(), output)
            : builder.WithStdioServerTransport();
#pragma warning restore CA2000

    private static async Task<int> DefaultServeHttp(McpServeConfig cfg, CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder(Kuestenlogik.Bowire.Hosting.BowireHostArgs.With());
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        // #635 — the address, decided once and shared with the workbench host.
        // Passing a URL to RunAsync (as this did) outranks every configuration
        // source ASP.NET reads, so an operator's ASPNETCORE_URLS or
        // Kestrel:Endpoints was discarded in silence — and there was no way to
        // serve this over TLS at all. That matters more here than on the
        // workbench: `mcp serve` exists to be reached across a network
        // boundary, and --token puts a bearer token on the wire.
        var (listenUrls, addressNote) = ListenAddress.Resolve(
            cfg.PortExplicit, cfg.Port, ListenAddress.PlatformConfigured(builder.Configuration));
        if (listenUrls is not null)
        {
            builder.WebHost.UseUrls(listenUrls);
        }

        if (cfg.AttachEndpoint is not null)
        {
            builder.Services
                .AddBowireMcpForwarder(cfg.AttachEndpoint, cfg.AttachToken)
                .WithHttpTransport(o => o.Stateless = true);
        }
        else
        {
            // #563 — flow-capture seam (see the stdio path).
            builder.Services.AddSingleton<Kuestenlogik.Bowire.Mocking.IAuthFlowCapturer, Kuestenlogik.Bowire.App.Cli.AuthFlowCapturer>();
            builder.Services.AddSingleton<Kuestenlogik.Bowire.Mcp.Tasks.IBowireTestRunner, Kuestenlogik.Bowire.App.Cli.McpTestRunner>();
            if (cfg.MockSources is { } mockSources) builder.Services.AddSingleton(mockSources);
            // #1059 - the limits of the scripts bowire.invoke runs.
            builder.Services.PostConfigure<BowireMcpOptions>(o =>
                o.ScriptLimits ??= Kuestenlogik.Bowire.Scripting.BowireScriptLimits.FromConfiguration(builder.Configuration));
            builder.Services
                .AddBowireMcp(cfg.ConfigureOptions)
                .WithHttpTransport(o => o.Stateless = true)
                .WithTools<BowireMcpTools>()
                .WithTools<Kuestenlogik.Bowire.Mcp.Tasks.BowireMcpTestTools>()
                // #1226: bowire.control.*, held to the allowlist bowire.invoke is.
                .WithBowireControlTools(sp => BowireMcpAllowlist.RefuseUrl(sp.GetRequiredService<IOptions<BowireMcpOptions>>().Value))
                .WithResources<BowireMcpResources>()
                .WithPrompts<BowireMcpPrompts>()
                // #811 - after the tools: their [McpAppUi] become _meta.ui here.
                .WithBowireMcpApps();
        }

        var app = builder.Build();

        // Standalone CLI mounts the workbench at "/" (see
        // BrowserUiHost.MapBowire("/", ...)), so the MCP endpoint
        // sits at "/mcp" — no /bowire/ prefix. Embedded hosts that
        // mount Bowire under /bowire/ use the /bowire/mcp pair via
        // their own MapBowireMcp call. Same convention as the
        // standalone workbench: prefix matches the host's idea of
        // where Bowire lives, not a hard-coded /bowire/.
        const string McpPathPrefix = "/mcp";

        // Bearer-auth gate (#286) — when --token is set, every request
        // under the MCP prefix must carry Authorization: Bearer <secret>.
        // The child (--attach-token) supplies it transparently via the
        // forwarder transport's AdditionalHeaders.
        if (!string.IsNullOrEmpty(cfg.ServerToken))
        {
            var expected = "Bearer " + cfg.ServerToken;
            app.Use(async (HttpContext ctx, RequestDelegate next) =>
            {
                if (ctx.Request.Path.StartsWithSegments(McpPathPrefix))
                {
                    var supplied = (string?)ctx.Request.Headers.Authorization;
                    if (!string.Equals(supplied, expected, StringComparison.Ordinal))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        ctx.Response.Headers["WWW-Authenticate"] = "Bearer realm=\"bowire-mcp\"";
                        await ctx.Response.WriteAsync("Unauthorized — invalid or missing bearer token.", ctx.RequestAborted).ConfigureAwait(false);
                        return;
                    }
                }
                await next(ctx).ConfigureAwait(false);
            });
        }

        // MapBowireMcp routes through BowireMcpEndpointRegistry (#287)
        // so a dev who runs `bowire mcp serve --bind http` and embeds
        // the adapter in the same process gets coexistence + the
        // manifest endpoint for free.
        try
        {
            app.MapBowireMcp(McpPathPrefix);
        }
        catch (InvalidOperationException ex)
        {
            // A wiring fault — a service the mount needs that the chosen
            // branch above did not register (#731 was exactly that), or a
            // prefix that collides with an adapter already mounted here.
            // The operator gets the reason on one line; the stack trace of
            // an ASP.NET mount says nothing they can act on.
            return await Fail(
                $"[bowire-mcp] cannot mount the MCP endpoint at {McpPathPrefix}: {ex.Message}",
                cfg.Io).ConfigureAwait(false);
        }

        if (addressNote is not null)
        {
            cfg.Io.OutLine($"  {addressNote}");
        }

        // Report the address that was actually chosen, rather than rebuilding
        // it from parts. Where Bowire chose it, `listenUrls` is exactly what
        // Kestrel was handed; where it did not, naming a URL here would be a
        // guess at configuration this process has not resolved yet.
        cfg.Io.OutLine(listenUrls is not null
            ? $"  Bowire MCP - listening on {listenUrls}{McpPathPrefix}"
            : $"  Bowire MCP - listening on the configured endpoint (ASPNETCORE_URLS / Kestrel:Endpoints), path {McpPathPrefix}");
        if (cfg.AttachEndpoint is not null)
        {
            cfg.Io.OutLine($"  --attach {cfg.AttachEndpoint} — forwarder mode "
                + (cfg.AttachToken is null ? "(no token)." : "(bearer token set)."));
            if (cfg.AllowArbitraryUrls || cfg.AllowInvoke || cfg.NoConfirm)
                cfg.Io.OutLine("  --attach overrides local tool flags; the parent's configuration applies.");
        }
        else
        {
            if (cfg.AllowArbitraryUrls)
                cfg.Io.OutLine("  WARNING: --allow-arbitrary-urls is set; URL allowlist is disabled.");
            if (cfg.AllowInvoke)
                cfg.Io.OutLine("  --allow-invoke set: seeding allowlist from ~/.bowire/typed-urls.json.");
            if (cfg.NoConfirm)
                cfg.Io.OutLine("  --no-confirm set: mutator tools execute without the two-step confirmation gate.");
        }
        if (!string.IsNullOrEmpty(cfg.ServerToken))
            cfg.Io.OutLine("  --token set: inbound requests must carry 'Authorization: Bearer <token>'.");
        cfg.Io.OutLine("  Connect Claude Desktop / Cursor with the URL above; or POST JSON-RPC directly.");

        try
        {
            // No URL argument: UseUrls above has already had its say, and only
            // when the address was Bowire's to choose.
            await app.RunAsync().WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await app.StopAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            // Kestrel could not bind — almost always the port, and the
            // operator picked it. Naming it beats a bind stack trace.
            return await Fail(
                $"[bowire-mcp] cannot listen: {ex.Message}", cfg.Io).ConfigureAwait(false);
        }
        return 0;
    }

    private static async Task<int> Fail(string message, CommandIo io)
    {
        await io.Err.WriteLineAsync(message).ConfigureAwait(false);
        return 2;
    }
}
