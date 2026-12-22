// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Tests.Security;

/// <summary>
/// Coverage for the server-side <c>/api/security/fuzz</c> endpoint that
/// the workbench's right-click "Fuzz this field" menu calls into. Spins
/// up Kestrel on a dynamic port with the endpoint mounted, drives both
/// the happy path (vulnerability-like response → marked vulnerable) and
/// every input-validation branch (missing fields, malformed JSON,
/// invalid base, etc.).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Test scope")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5399:HttpClient created without enabling CheckCertificateRevocationList", Justification = "Loopback-only test traffic")]
public sealed class BowireSecurityEndpointsTests
{
    private static async Task VulnerableUpstream(HttpContext ctx)
    {
        ctx.Response.StatusCode = 500;
        ctx.Response.ContentType = "text/plain";
        await ctx.Response.WriteAsync("Microsoft SQL Server: incorrect syntax near OR", ctx.RequestAborted);
    }

    private static async Task<(WebApplication app, HttpClient http, string upstreamUrl)> StartAsync(
        CancellationToken ct,
        RequestDelegate? upstreamHandler = null,
        Action<BowireOptions>? options = null)
    {
        // Upstream — the target the fuzz endpoint forwards payloads to.
        var upstreamBuilder = WebApplication.CreateSlimBuilder();
        upstreamBuilder.Logging.ClearProviders();
        upstreamBuilder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1));
        var upstream = upstreamBuilder.Build();
        upstream.Run(upstreamHandler ?? (async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("{\"ok\":true}", ctx.RequestAborted);
        }));
        await upstream.StartAsync(ct);
        var upstreamUrl = upstream.Urls.First();

        // Workbench server — mounts the fuzz endpoint.
        var apiBuilder = WebApplication.CreateSlimBuilder();
        apiBuilder.Logging.ClearProviders();
        apiBuilder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1));
        if (options is not null) apiBuilder.Services.Configure(options);
        var app = apiBuilder.Build();
        app.MapBowireSecurityEndpoints("");
        new Kuestenlogik.Bowire.Security.Scanner.OwaspScanEndpoints().MapEndpoints(app, "");
        await app.StartAsync(ct);
        var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        // Cleanup of upstream piggybacks on the workbench `app` IAsyncDisposable
        // via the test's `await using var _ = app` — we leak the upstream's
        // lifetime here, but the test process exits between runs so it's
        // bounded. (Keeps the StartAsync helper's return shape simple.)
        return (app, http, upstreamUrl);
    }

    [Fact]
    public async Task GetOwaspCatalog_ReturnsTenEntries()
    {
        var ct = TestContext.Current.CancellationToken;
        var (app, http, _) = await StartAsync(ct);
        await using var _1 = app;
        using var _2 = http;

        using var resp = await http.GetAsync(new Uri("/api/security/owasp-catalog", UriKind.Relative), ct);
        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(10, doc.GetArrayLength());
        Assert.Equal("API1:2023", doc[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task PostOwaspScan_ReturnsEntriesAndComplianceAggregate()
    {
        var ct = TestContext.Current.CancellationToken;
        var (app, http, upstreamUrl) = await StartAsync(ct);
        await using var _1 = app;
        using var _2 = http;

        using var resp = await http.PostAsJsonAsync(
            new Uri("/api/security/owasp-scan", UriKind.Relative),
            new { target = upstreamUrl, runBuiltins = false }, ct);

        resp.EnsureSuccessStatusCode();
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(10, doc.GetProperty("total").GetInt32());
        Assert.True(doc.TryGetProperty("entries", out var entries) && entries.GetArrayLength() == 10);
        Assert.True(doc.TryGetProperty("compliance", out var compliance));
        Assert.True(compliance.TryGetProperty("severity", out _));
        Assert.True(compliance.TryGetProperty("cwe", out _));
    }

    [Fact]
    public async Task PostOwaspScan_ATargetALockedHostMayNotDial_IsRefusedBeforeAnyProbe_1168()
    {
        var ct = TestContext.Current.CancellationToken;
        var hits = 0;
        var (app, http, upstreamUrl) = await StartAsync(ct, ctx => { Interlocked.Increment(ref hits); return Task.CompletedTask; },
            o => { o.LockServerUrl = true; o.ServerUrl = "http://allowed.example"; });
        await using var _1 = app;
        using var _2 = http;

        using var resp = await http.PostAsJsonAsync(
            new Uri("/api/security/owasp-scan", UriKind.Relative), new { target = upstreamUrl, runBuiltins = true }, ct);

        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        Assert.Contains("target-not-allowed", await resp.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.Equal(0, hits);
    }

    [Fact]
    public async Task PostSpider_AUrlALockedHostMayNotDial_IsRefusedBeforeAnyRequest()
    {
        // The crawl dials the URL it is given. owasp-scan next door has
        // refused such a target since #1168; the spider did not ask.
        var ct = TestContext.Current.CancellationToken;
        var hits = 0;
        var (app, http, upstreamUrl) = await StartAsync(ct, ctx => { Interlocked.Increment(ref hits); return Task.CompletedTask; },
            o => { o.LockServerUrl = true; o.ServerUrl = "http://allowed.example"; });
        await using var _1 = app;
        using var _2 = http;

        using var resp = await http.PostAsJsonAsync(
            new Uri("/api/security/spider", UriKind.Relative), new { url = upstreamUrl }, ct);

        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        Assert.Contains("target-not-allowed", await resp.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.Equal(0, hits);
    }

    [Fact]
    public async Task PostSpider_OnAnUnlockedHost_StillCrawls()
    {
        var ct = TestContext.Current.CancellationToken;
        var hits = 0;
        var (app, http, upstreamUrl) = await StartAsync(ct, ctx => { Interlocked.Increment(ref hits); return Task.CompletedTask; });
        await using var _1 = app;
        using var _2 = http;

        using var resp = await http.PostAsJsonAsync(
            new Uri("/api/security/spider", UriKind.Relative), new { url = upstreamUrl }, ct);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.True(hits > 0);
    }

    [Fact]
    public async Task PostOwaspScan_MissingTarget_Returns400()
    {
        var ct = TestContext.Current.CancellationToken;
        var (app, http, _) = await StartAsync(ct);
        await using var _1 = app;
        using var _2 = http;

        using var resp = await http.PostAsJsonAsync(
            new Uri("/api/security/owasp-scan", UriKind.Relative), new { target = "" }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task PostFuzz_HappyPath_ReturnsRowsForEveryPayload()
    {
        var ct = TestContext.Current.CancellationToken;
        var (app, http, upstreamUrl) = await StartAsync(ct);
        await using var _ = app;
        using var __ = http;

        var payload = new
        {
            target = upstreamUrl,
            httpVerb = "POST",
            httpPath = "/echo",
            body = "{\"username\":\"alice\"}",
            field = "$.username",
            category = "sqli",
            timeoutSeconds = 10,
        };
        using var resp = await http.PostAsJsonAsync(new Uri("/api/security/fuzz", UriKind.Relative), payload, ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(5, body.GetProperty("rows").GetArrayLength());
    }

    [Fact]
    public async Task PostFuzz_VulnerableResponse_MarksRowsAsVulnerable()
    {
        var ct = TestContext.Current.CancellationToken;
        var (app, http, upstreamUrl) = await StartAsync(ct, upstreamHandler: VulnerableUpstream);
        await using var _ = app;
        using var __ = http;

        var payload = new
        {
            target = upstreamUrl,
            httpVerb = "POST",
            httpPath = "/",
            body = "{\"username\":\"alice\"}",
            field = "$.username",
            category = "sqli",
        };
        using var resp = await http.PostAsJsonAsync(new Uri("/api/security/fuzz", UriKind.Relative), payload, ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        foreach (var row in body.GetProperty("rows").EnumerateArray())
            Assert.Equal("Vulnerable", row.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task PostFuzz_MalformedJsonBody_Returns400()
    {
        var ct = TestContext.Current.CancellationToken;
        var (app, http, _) = await StartAsync(ct);
        await using var _app = app;
        using var __ = http;

        using var content = new StringContent("{this is not json", Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync(new Uri("/api/security/fuzz", UriKind.Relative), content, ct);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task PostFuzz_EmptyBody_Returns400()
    {
        var ct = TestContext.Current.CancellationToken;
        var (app, http, _) = await StartAsync(ct);
        await using var _app = app;
        using var __ = http;

        using var content = new StringContent("", Encoding.UTF8, "application/json");
        using var resp = await http.PostAsync(new Uri("/api/security/fuzz", UriKind.Relative), content, ct);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task PostFuzz_MissingTarget_Returns400()
    {
        var ct = TestContext.Current.CancellationToken;
        var (app, http, _) = await StartAsync(ct);
        await using var _app = app;
        using var __ = http;

        var payload = new { field = "$.u", category = "sqli", body = "{\"u\":\"x\"}" };
        using var resp = await http.PostAsJsonAsync(new Uri("/api/security/fuzz", UriKind.Relative), payload, ct);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task PostFuzz_MissingField_Returns400()
    {
        var ct = TestContext.Current.CancellationToken;
        var (app, http, _) = await StartAsync(ct);
        await using var _app = app;
        using var __ = http;

        var payload = new { target = "http://example.invalid", category = "sqli", body = "{\"u\":\"x\"}" };
        using var resp = await http.PostAsJsonAsync(new Uri("/api/security/fuzz", UriKind.Relative), payload, ct);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task PostFuzz_MissingCategory_Returns400()
    {
        var ct = TestContext.Current.CancellationToken;
        var (app, http, _) = await StartAsync(ct);
        await using var _app = app;
        using var __ = http;

        var payload = new { target = "http://example.invalid", field = "$.u", body = "{\"u\":\"x\"}" };
        using var resp = await http.PostAsJsonAsync(new Uri("/api/security/fuzz", UriKind.Relative), payload, ct);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task PostFuzz_UnknownCategory_Returns400WithErrorPayload()
    {
        var ct = TestContext.Current.CancellationToken;
        var (app, http, upstreamUrl) = await StartAsync(ct);
        await using var _app = app;
        using var __ = http;

        var payload = new { target = upstreamUrl, field = "$.u", category = "totally-bogus", body = "{\"u\":\"x\"}", httpVerb = "POST", httpPath = "/" };
        using var resp = await http.PostAsJsonAsync(new Uri("/api/security/fuzz", UriKind.Relative), payload, ct);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task PostFuzz_AllowSelfSignedCertsFlag_TogglesValidationCallback()
    {
        // We can't easily mount HTTPS in-process here; just exercise the
        // code path that flips the handler when the flag is set. The
        // request to an http:// upstream still works (handler doesn't
        // touch certs on plain HTTP), so the assertion is "endpoint
        // still returns 200" — the goal is the conditional branch
        // gets covered.
        var ct = TestContext.Current.CancellationToken;
        var (app, http, upstreamUrl) = await StartAsync(ct);
        await using var _app = app;
        using var __ = http;

        var payload = new
        {
            target = upstreamUrl,
            httpVerb = "POST",
            httpPath = "/",
            body = "{\"u\":\"alice\"}",
            field = "$.u",
            category = "xss",
            allowSelfSignedCerts = true,
        };
        using var resp = await http.PostAsJsonAsync(new Uri("/api/security/fuzz", UriKind.Relative), payload, ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }
}
