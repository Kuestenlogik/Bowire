// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Headers;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Kuestenlogik.Bowire.Testing;

namespace Kuestenlogik.Bowire.Tests.Plugins;

/// <summary>
/// A real NuGet v3 feed over HTTP (#214): a BaGet container the plugin
/// install, update and uninstall paths can resolve against, so the
/// NuGet client runs its service-index, registration and flat-container
/// requests on the wire instead of reading a local folder.
/// </summary>
/// <remarks>
/// Tests using this fixture carry <c>[Trait("Category", "Docker")]</c>, so
/// CI and hosts without a Docker engine skip them with
/// <c>--filter-not-trait "Category=Docker"</c>.
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1515:Consider making public types internal", Justification = "xUnit injects this fixture into a public test class constructor, so it must be as accessible as that constructor (CS0051 otherwise).")]
public sealed class NuGetFeedFixture : IAsyncLifetime
{
    // BaGet's last image; pinned by digest so a re-push can't change the feed under the tests.
    private const string Image = "loicsharma/baget@sha256:7ed7bdc3d29bb5145d69d1ca73b7c5fd4a34f72dd8b2810c907a6703b172b8ba";
    private const ushort Port = 80;
    private const string ApiKey = "bowire-test";

    private IContainer? _container;
    private readonly HttpClient _http = new();

    /// <summary>The feed's service index, the URL a <c>--source</c> names.</summary>
    public string Source { get; private set; } = string.Empty;

    private string BaseUrl { get; set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        // #1163 — Testcontainers checks for Docker once per process; it asks a woken engine.
        await DockerEngine.AwakeAsync(ct);
        _container = new ContainerBuilder(Image)
            .WithPortBinding(Port, assignRandomHostPort: true)
            .WithEnvironment("ApiKey", ApiKey)
            .WithEnvironment("Storage__Type", "FileSystem")
            .WithEnvironment("Storage__Path", "/tmp/packages")
            .WithEnvironment("Database__Type", "Sqlite")
            .WithEnvironment("Database__ConnectionString", "Data Source=/tmp/baget.db")
            .WithEnvironment("Search__Type", "Database")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(Port).ForPath("/v3/index.json")))
            .Build();
        await _container.StartAsync(ct);
        BaseUrl = $"http://{_container.Hostname}:{_container.GetMappedPublicPort(Port)}";
        Source = BaseUrl + "/v3/index.json";
    }

    /// <summary>Publish a package to the feed, as <c>dotnet nuget push</c> does.</summary>
    public async Task PushAsync(byte[] nupkg, CancellationToken ct)
    {
        using var package = new ByteArrayContent(nupkg);
        package.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var content = new MultipartFormDataContent();
        content.Add(package, "package", "package.nupkg");

        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri(BaseUrl + "/api/v2/package")) { Content = content };
        request.Headers.Add("X-NuGet-ApiKey", ApiKey);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        if (_container is not null) await _container.DisposeAsync();
    }
}
