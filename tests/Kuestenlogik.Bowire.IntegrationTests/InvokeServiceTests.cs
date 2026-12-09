// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Kuestenlogik.Bowire.IntegrationTests;

/// <summary>
/// <c>bowire.invoke.v1.Invoke</c> as an HTTP client reaches it: the JSON
/// transcoding of Invoke, PrepareInvoke and InvokeStream under Bowire's base
/// path. Each host gets its own registry (<see cref="BowireHostRegistry"/>), so
/// the tests share no static state and run in parallel.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Hosts are disposed by the test.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5399:HttpClient created without enabling CheckCertificateRevocationList", Justification = "Loopback-only test traffic.")]
public sealed class InvokeServiceTests
{
    internal sealed class Fake(string id = "grpc") : IBowireProtocol, IBowireRequestPreview
    {
        public string Id => id;
        public string Name => id;
        public string IconSvg => "<svg/>";
        public IReadOnlyList<string> Frames { get; init; } = ["{\"n\":0}", "{\"n\":1}", "{\"n\":2}"];
        public int ThrowAfterFrames { get; init; } = -1;
        public string? SeenWorkspace { get; private set; }

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            SeenWorkspace = BowirePluginSettingsScope.Current?.WorkspaceId;
            return Task.FromResult(new InvokeResult("""{"ok":true}""", 7, "OK", new Dictionary<string, string> { ["x"] = "y" }));
        }

#pragma warning disable CS1998 // Frames come from memory.
        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < Frames.Count; i++)
            {
                if (i == ThrowAfterFrames) throw new InvalidOperationException("stream boom");
                yield return Frames[i];
            }
            if (ThrowAfterFrames == Frames.Count) throw new InvalidOperationException("stream boom");
        }
#pragma warning restore CS1998

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);

        public Task<BowirePreparedRequest?> PrepareRequestAsync(string serverUrl, string service, string method,
            IReadOnlyList<string> jsonMessages, IReadOnlyDictionary<string, string>? metadata, CancellationToken ct = default)
            => Task.FromResult<BowirePreparedRequest?>(new BowirePreparedRequest(
                "POST", serverUrl + "/" + method, new Dictionary<string, string> { ["SOAPAction"] = "a" }, "<x/>"));
    }

    internal sealed class Host(WebApplication app) : IAsyncDisposable
    {
        public HttpClient Http { get; } = new() { BaseAddress = new Uri(app.Urls.First()) };

        public Task<HttpResponseMessage> Post(string path, string json)
            => Http.PostAsync(new Uri("/bowire" + path, UriKind.Relative),
                new StringContent(json, Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await app.DisposeAsync();
        }
    }

    internal static async Task<Host> StartAsync(IBowireProtocol protocol, Action<BowireOptions>? configure = null, bool gated = false, bool h2c = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        // h2c: the native gRPC form over cleartext HTTP/2 (the HTTP/1.1 forms then do not answer).
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0,
            l => l.Protocols = h2c ? Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2 : Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2));
        builder.Services.AddBowire();
        if (gated)
        {
            builder.Services.AddSingleton<IBowireAuthProvider>(new DenyingAuthProvider());
            new DenyingAuthProvider().AddAuthentication(builder.Services, new ConfigurationBuilder().Build());
            builder.Services.AddAuthorization(o => o.AddPolicy(BowireAuthPolicies.Default, p => p.RequireAuthenticatedUser()));
        }
        var app = builder.Build();
        if (gated)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }
        app.MapBowire("/bowire", configure ?? (_ => { }));
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);
        app.Services.GetRequiredService<BowireHostRegistry>().Set(registry);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new Host(app);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement.Clone();

    private const string Call = """{ "serverUrl": "http://allowed.example", "service": "pkg.Svc", "method": "Do", "messages": ["{}"] }""";

    [Fact]
    public async Task PostInvoke_ReturnsCamelCaseResponse()
    {
        await using var host = await StartAsync(new Fake());

        using var response = await host.Post("/api/v1/invoke", Call);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("""{"ok":true}""", body.GetProperty("response").GetString());
        Assert.Equal(7, body.GetProperty("durationMs").GetInt64());
        Assert.Equal("OK", body.GetProperty("status").GetString());
        Assert.Equal("y", body.GetProperty("metadata").GetProperty("x").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("traceId").GetString()));
    }

    [Fact]
    public async Task PostInvoke_UnknownProtocol_Returns_FailedPrecondition_WithReasonNoPlugin()
    {
        await using var host = await StartAsync(new Fake());

        using var response = await host.Post("/api/v1/invoke",
            """{ "serverUrl": "http://allowed.example", "protocol": "mqtt", "service": "S", "method": "M" }""");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await Json(response);
        Assert.Equal(9, body.GetProperty("code").GetInt32()); // FailedPrecondition
        Assert.Equal("NO_PLUGIN", body.GetProperty("details")[0].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task PostInvoke_MalformedJson_Returns400()
    {
        await using var host = await StartAsync(new Fake());

        using var response = await host.Post("/api/v1/invoke", "{ not json");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostInvoke_TranscodedWithoutRestPlugin_Returns501_RestPluginRequired()
    {
        // The fake is no IInlineHttpInvoker, so nothing can make the HTTP call.
        await using var host = await StartAsync(new Fake());

        using var response = await host.Post("/api/v1/invoke", """
            { "serverUrl": "http://allowed.example", "protocol": "grpc", "service": "S", "method": "M",
              "transcodedMethod": { "httpMethod": "GET", "httpPath": "/x" } }
            """);

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("REST_PLUGIN_REQUIRED", body.GetProperty("details")[0].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task PostInvoke_RefusedTarget_Returns403_TargetNotAllowed()
    {
        await using var host = await StartAsync(new Fake(), o => o.AllowedServerUrls.Add("http://allowed.example"));

        using var response = await host.Post("/api/v1/invoke",
            """{ "serverUrl": "http://blocked.example", "service": "S", "method": "M" }""");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("TARGET_NOT_ALLOWED", body.GetProperty("details")[0].GetProperty("reason").GetString());
        Assert.Contains("--allowed-server-url", body.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostInvokeStream_WritesTraceIdLineThenFrameLines()
    {
        await using var host = await StartAsync(new Fake());

        using var response = await host.Post("/api/v1/invoke:stream", Call);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var lines = (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.True(JsonDocument.Parse(lines[0]).RootElement.TryGetProperty("traceId", out _));
        for (var i = 0; i < 3; i++)
        {
            var frame = JsonDocument.Parse(lines[i + 1]).RootElement.GetProperty("frame");
            Assert.Equal(i, frame.TryGetProperty("index", out var index) ? index.GetInt32() : 0);
            Assert.Equal($"{{\"n\":{i}}}", frame.GetProperty("data").GetString());
        }
    }

    [Fact]
    public async Task PostInvokeStream_PluginThrowsAfterTwoFrames_EndsWithErrorLine()
    {
        await using var host = await StartAsync(new Fake { ThrowAfterFrames = 2 });

        using var response = await host.Post("/api/v1/invoke:stream", Call);

        var lines = (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length); // trace, two frames, the error
        var error = JsonDocument.Parse(lines[3]).RootElement;
        Assert.Equal(14, error.GetProperty("code").GetInt32()); // Unavailable
        Assert.Contains("stream boom", error.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostPrepare_ReturnsPreparedRequest()
    {
        await using var host = await StartAsync(new Fake("soap"));

        using var response = await host.Post("/api/v1/invoke:prepare",
            """{ "serverUrl": "http://allowed.example", "protocol": "soap", "service": "S", "method": "Add" }""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("POST", body.GetProperty("httpMethod").GetString());
        Assert.Equal("http://allowed.example/Add", body.GetProperty("url").GetString());
        Assert.Equal("a", body.GetProperty("headers").GetProperty("SOAPAction").GetString());
        Assert.Equal("<x/>", body.GetProperty("body").GetString());
    }

    [Fact]
    public async Task Invoke_OnAuthGatedHost_WithoutCredentials_Returns401()
    {
        await using var host = await StartAsync(new Fake(), gated: true);

        using var response = await host.Post("/api/v1/invoke", Call);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Invoke_WithWorkspaceId_PluginSeesWorkspace()
    {
        var fake = new Fake();
        await using var host = await StartAsync(fake);

        using var response = await host.Post("/api/v1/invoke?workspaceId=ws-42", Call);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ws-42", fake.SeenWorkspace);
    }

    [Fact]
    public async Task Invoke_ResponseCarriesBaselineSecurityHeaders()
    {
        await using var host = await StartAsync(new Fake());

        using var response = await host.Post("/api/v1/invoke", Call);

        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
    }

    /// <summary>An auth provider whose scheme authenticates nobody: every call is challenged.</summary>
    private sealed class DenyingAuthProvider : IBowireAuthProvider
    {
        public string Id => "deny";
        public string Name => "Deny";

        public void AddAuthentication(IServiceCollection services, IConfiguration configuration)
            => services.AddAuthentication("deny").AddScheme<AuthenticationSchemeOptions, NobodyHandler>("deny", _ => { });

        public void BuildDefaultPolicy(AuthorizationPolicyBuilder policy) => policy.RequireAuthenticatedUser();
    }

    private sealed class NobodyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
    }
}
