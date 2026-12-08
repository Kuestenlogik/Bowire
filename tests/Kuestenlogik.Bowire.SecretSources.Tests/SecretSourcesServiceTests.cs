// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Grpc.Core;
using Kuestenlogik.Bowire.Secrets;
using Kuestenlogik.Bowire.SecretSources.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kuestenlogik.Bowire.SecretSources.Tests;

/// <summary>
/// A source the registry's assembly scan finds in this test assembly, so the
/// service resolves through it as it would through an installed package.
/// </summary>
internal sealed class HarborTestSecretSource : IBowireSecretSource
{
    public string Prefix => "harborsecret";

    public Task<BowireSecretLookup> ResolveAsync(string reference, CancellationToken ct = default)
        => Task.FromResult(reference == "missing"
            ? BowireSecretLookup.NotFound("no such secret")
            : BowireSecretLookup.Found("s3cr3t-" + reference));
}

/// <summary>#682: the SecretSources rpcs, and the service as the workbench reaches it.</summary>
public sealed class SecretSourcesServiceTests : IAsyncLifetime
{
    private static readonly string[] s_resolvable = ["harborsecret.api#token", "harborsecret.missing", "vault.secret/app#token"];
    private static readonly string[] s_noSecret = ["env.host"];

    private WebApplication _app = null!;
    private HttpClient _http = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _ = typeof(SecretSourcesRpc).Assembly;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddBowire();
        _app = builder.Build();
        _app.MapBowire("bowire");
        await _app.StartAsync(Ct);
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task The_Sources_Are_Listed_Over_Rest_With_Whether_They_Are_Installed()
    {
        using var json = JsonDocument.Parse(await _http.GetStringAsync(new Uri("/bowire/api/v1/secret-sources", UriKind.Relative), Ct));
        var sources = json.RootElement.GetProperty("sources").EnumerateArray()
            .ToDictionary(s => s.GetProperty("prefix").GetString()!, s => s);

        Assert.Equal(["akv", "awssm", "harborsecret", "onepassword", "vault"], sources.Keys);
        Assert.True(sources["harborsecret"].GetProperty("installed").GetBoolean());
        Assert.False(sources["vault"].GetProperty("installed").GetBoolean());
        Assert.Equal("Kuestenlogik.Bowire.Secrets.Vault", sources["vault"].GetProperty("package").GetString());
    }

    [Fact]
    public async Task The_Workbench_Pages_Through_The_Sources_Over_Rest()
    {
        var seen = new List<string>();
        var token = string.Empty;
        do
        {
            var url = "/bowire/api/v1/secret-sources?pageSize=2" + (token.Length > 0 ? "&pageToken=" + Uri.EscapeDataString(token) : string.Empty);
            using var page = JsonDocument.Parse(await _http.GetStringAsync(new Uri(url, UriKind.Relative), Ct));
            var sources = page.RootElement.GetProperty("sources").EnumerateArray().ToList();
            Assert.True(sources.Count <= 2);
            seen.AddRange(sources.Select(s => s.GetProperty("prefix").GetString()!));
            token = page.RootElement.GetProperty("nextPageToken").GetString() ?? string.Empty;
        }
        while (token.Length > 0);

        Assert.Equal(["akv", "awssm", "harborsecret", "onepassword", "vault"], seen);
    }

    [Fact]
    public async Task References_Resolve_Over_Rest_And_A_Missing_Package_Is_Named()
    {
        using var response = await _http.PostAsJsonAsync(new Uri("/bowire/api/v1/secrets:resolve", UriKind.Relative),
            new { references = s_resolvable }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));

        Assert.Equal("s3cr3t-api#token", json.RootElement.GetProperty("values").GetProperty("harborsecret.api#token").GetString());
        var errors = json.RootElement.GetProperty("errors");
        Assert.Equal("no such secret", errors.GetProperty("harborsecret.missing").GetString());
        Assert.Contains("Kuestenlogik.Bowire.Secrets.Vault", errors.GetProperty("vault.secret/app#token").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Reference_That_Is_No_Secret_Is_A_Bad_Request()
    {
        using var response = await _http.PostAsJsonAsync(new Uri("/bowire/api/v1/secrets:resolve", UriKind.Relative),
            new { references = s_noSecret }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public void Paging_Walks_Every_Source_Once_Even_When_One_Is_Installed_Between_Pages()
    {
        var installed = new Dictionary<string, IBowireSecretSource>();
        var seen = new List<string>();
        var request = new ListSecretSourcesRequest { PageSize = 2 };
        var pages = 0;
        do
        {
            var page = SecretSourcesRpc.List(installed, request);
            seen.AddRange(page.Sources.Select(s => s.Prefix));
            // Installed after the first page, sorting before what is left: not repeated, not skipped past.
            if (pages++ == 0) installed["aaa"] = new HarborTestSecretSource();
            request = new ListSecretSourcesRequest { PageSize = 2, PageToken = page.NextPageToken };
        }
        while (request.PageToken.Length > 0);

        Assert.Equal(["akv", "awssm", "onepassword", "vault"], seen);
    }

    [Theory]
    [InlineData(-1, "")]
    [InlineData(0, "not-a-token!")]
    public void A_Bad_Page_Request_Is_An_Invalid_Argument(int size, string token)
    {
        var error = Assert.Throws<RpcException>(() => SecretSourcesRpc.List(
            new Dictionary<string, IBowireSecretSource>(), new ListSecretSourcesRequest { PageSize = size, PageToken = token }));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Fact]
    public async Task No_Reference_Or_Too_Many_Is_An_Invalid_Argument()
    {
        var resolver = new BowireSecretResolver(new Dictionary<string, IBowireSecretSource>());
        var empty = await Assert.ThrowsAsync<RpcException>(() =>
            SecretSourcesRpc.ResolveAsync(resolver, new ResolveSecretsRequest(), NullLogger.Instance, Ct));
        Assert.Equal(StatusCode.InvalidArgument, empty.StatusCode);

        var many = new ResolveSecretsRequest();
        many.References.Add(Enumerable.Range(0, SecretSourcesRpc.MaxReferences + 1).Select(i => $"vault.s/{i}"));
        var tooMany = await Assert.ThrowsAsync<RpcException>(() =>
            SecretSourcesRpc.ResolveAsync(resolver, many, NullLogger.Instance, Ct));
        Assert.Equal(StatusCode.InvalidArgument, tooMany.StatusCode);
    }

    [Fact]
    public async Task The_Log_Names_The_References_And_Never_A_Value()
    {
        var logger = new CapturingLogger();
        var resolver = new BowireSecretResolver(new Dictionary<string, IBowireSecretSource> { ["harborsecret"] = new HarborTestSecretSource() });
        var request = new ResolveSecretsRequest();
        request.References.Add("harborsecret.api#token");

        await SecretSourcesRpc.ResolveAsync(resolver, request, logger, Ct);

        var line = Assert.Single(logger.Lines);
        Assert.Equal("Resolved 1 of 1 secret references: harborsecret.api#token", line);
        Assert.DoesNotContain("s3cr3t", line, StringComparison.Ordinal);
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
