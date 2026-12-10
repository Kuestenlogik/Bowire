// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Tests.Endpoints;

/// <summary>
/// #1169 — <c>deadline</c> on <c>POST /api/v1/invoke</c> and
/// <c>/api/v1/invoke:stream</c>: the transcoded form of a call whose deadline
/// expires is a 504 with the reason <c>DEADLINE_EXCEEDED</c>. The plugin
/// answers only when cancelled, so the deadline is what ends every call here.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Test scope — app + client disposed by the caller.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5399:HttpClient created without enabling CheckCertificateRevocationList", Justification = "Loopback-only test traffic.")]
public sealed class BowireInvokeDeadlineTests
{
    [Fact]
    public async Task Invoke_DeadlineExpires_Is504_WithTheReason()
    {
        await using var host = await StartAsync(new SilentProtocol());

        var (status, body) = await PostAsync(host, "/api/v1/invoke", """{"service":"S","method":"M","protocol":"stub","deadline":"0.020s"}""");

        Assert.Equal(HttpStatusCode.GatewayTimeout, status);
        Assert.Equal(4, body.GetProperty("code").GetInt32());
        var info = body.GetProperty("details")[0];
        Assert.Equal("DEADLINE_EXCEEDED", info.GetProperty("reason").GetString());
        Assert.Equal("0.02s", info.GetProperty("metadata").GetProperty("deadline").GetString());
    }

    [Fact]
    public async Task Invoke_DeadlineNotPositive_Is400()
    {
        var plugin = new SilentProtocol();
        await using var host = await StartAsync(plugin);

        var (status, body) = await PostAsync(host, "/api/v1/invoke", """{"service":"S","method":"M","protocol":"stub","deadline":"0s"}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("INVALID_INPUT", body.GetProperty("details")[0].GetProperty("reason").GetString());
        Assert.False(plugin.Called);
    }

    [Fact]
    public async Task Invoke_NoDeadline_ReachesThePluginWithoutOne()
    {
        var plugin = new SilentProtocol { AnswerAtOnce = true };
        await using var host = await StartAsync(plugin);

        var (status, _) = await PostAsync(host, "/api/v1/invoke", """{"service":"S","method":"M","protocol":"stub"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null(BowireMetadataKeys.ReadDeadline(plugin.SeenMetadata));
    }

    [Fact]
    public async Task Stream_DeadlineExpires_EndsWithTheStatusLine()
    {
        await using var host = await StartAsync(new SilentProtocol());

        using var response = await host.Http.PostAsync(
            new Uri("/api/v1/invoke:stream", UriKind.Relative),
            new StringContent("""{"service":"S","method":"M","protocol":"stub","deadline":"0.020s"}""", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        var raw = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var last = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1];
        using var status = JsonDocument.Parse(last);

        Assert.Equal(4, status.RootElement.GetProperty("code").GetInt32());
        Assert.Equal("DEADLINE_EXCEEDED", status.RootElement.GetProperty("details")[0].GetProperty("reason").GetString());
    }

    // ---- harness ----

    /// <summary>A plugin that answers only when its token fires (one frame first, for a stream).</summary>
    private sealed class SilentProtocol : IBowireProtocol
    {
        public string Id => "stub";
        public string Name => "Stub";
        public string IconSvg => "<svg/>";
        public bool AnswerAtOnce { get; init; }
        public bool Called { get; private set; }
        public Dictionary<string, string>? SeenMetadata { get; private set; }

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public async Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            Called = true;
            SeenMetadata = metadata;
            if (!AnswerAtOnce) await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return new InvokeResult("{}", 0, "OK", new Dictionary<string, string>());
        }

        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Called = true;
            yield return """{"n":1}""";
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }

    private sealed record Host(WebApplication App, HttpClient Http) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await App.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<Host> StartAsync(IBowireProtocol protocol)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(
            o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1));
        builder.Services.AddBowireInvokeRpc();
        var app = builder.Build();
        var host = app.Services.GetRequiredService<BowireHostRegistry>();
        host.Set(registry);
        host.SetOptions(new BowireOptions());
        app.MapGrpcService<InvokeGrpcService>();
        await app.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(Host host, string path, string json)
    {
        using var response = await host.Http.PostAsync(
            new Uri(path, UriKind.Relative),
            new StringContent(json, Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        var raw = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(raw);
        return (response.StatusCode, doc.RootElement.Clone());
    }
}
