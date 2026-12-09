// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// #1071 — runs MCP Apps for <c>bowire test</c>: a loopback host serves the
/// harness page and bowire.invoke.v1 over the run's plugins, and a Chromium
/// opens the harness for each app, headless by default or as a visible window.
/// Started on the first app step of a run, stopped with it.
/// </summary>
internal sealed class McpAppTestHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _baseUrl;
    private readonly string _browser;
    private readonly bool _headed;

    private McpAppTestHost(WebApplication app, string baseUrl, string browser, bool headed)
    {
        _app = app;
        _baseUrl = baseUrl;
        _browser = browser;
        _headed = headed;
    }

    /// <summary>
    /// Start the host over <paramref name="registry"/>. Throws
    /// <see cref="InvalidOperationException"/> naming the setting when no
    /// Chromium-based browser is found.
    /// </summary>
    public static async Task<McpAppTestHost> StartAsync(BowireProtocolRegistry registry, string? browserPath, bool headed, CancellationToken ct)
    {
        var browser = ChromiumBrowser.Find(browserPath)
            ?? throw new InvalidOperationException(string.IsNullOrWhiteSpace(browserPath)
                ? "Running an MCP App needs a Chromium-based browser (Chrome, Edge, Chromium); none was found. Install one or set Bowire:Browser:Path (or BOWIRE_BROWSER) to its executable."
                : $"The browser '{browserPath}' (Bowire:Browser:Path) does not exist.");

        BowireEndpointHelpers.SetRegistry(registry);
        var builder = WebApplication.CreateSlimBuilder(Kuestenlogik.Bowire.Hosting.BowireHostArgs.With());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddRouting();
        // The app's tools/call and resources/read go through bowire.invoke.v1,
        // as in the workbench.
        builder.Services.AddBowireInvokeRpc();
        var app = builder.Build();
        app.Services.GetRequiredService<BowireHostRegistry>().Set(registry);
        app.UseRouting();
        app.MapGrpcService<Kuestenlogik.Bowire.Invocation.InvokeGrpcService>();
        app.MapBowireMcpAppEndpoints(string.Empty);
        app.MapBowireMcpAppHarnessEndpoints(string.Empty);
        await app.StartAsync(ct).ConfigureAwait(false);
        return new McpAppTestHost(app, app.Urls.First().TrimEnd('/'), browser, headed);
    }

    /// <summary>
    /// Run the app <paramref name="spec"/> describes (tool, serverUrl, arguments,
    /// result, optional replay) and wait for a message with
    /// <paramref name="method"/> whose params contain <paramref name="expectedParams"/>.
    /// <paramref name="timeout"/> counts from the app's first message; the browser
    /// starting and the app loading are bounded by <paramref name="startTimeout"/>.
    /// The outcome is the session's: <c>matched</c>, <c>message</c>, <c>error</c>, <c>sent</c>.
    /// </summary>
    public async Task<JsonObject> RunAsync(JsonObject spec, string method, JsonNode? expectedParams, TimeSpan startTimeout, TimeSpan timeout, CancellationToken ct)
    {
        var session = BowireMcpAppHarnessEndpoints.Create(spec);
        try
        {
            using var browser = ChromiumBrowser.Open(_browser, $"{_baseUrl}/api/ui/mcp-apps/harness?session={session.Id}", _headed);
            return await session.ExpectAsync(method, expectedParams, startTimeout, timeout, ct).ConfigureAwait(false);
        }
        finally
        {
            BowireMcpAppHarnessEndpoints.Remove(session.Id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }
}
