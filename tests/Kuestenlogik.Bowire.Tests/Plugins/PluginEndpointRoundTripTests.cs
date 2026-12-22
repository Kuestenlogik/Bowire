// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Projects;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.Tests.Plugins;

/// <summary>
/// #214 — the workbench's install and uninstall endpoints end in a child
/// <c>bowire plugin …</c> process. This drives that whole path: a package
/// uploaded to <c>/api/plugins/install</c>, the real <c>bowire</c> apphost
/// beside the test assembly installing it into the plugin directory, and
/// <c>DELETE /api/plugins/{id}</c> taking it out again.
/// </summary>
[Collection("StaticEndpointState")]
public sealed class PluginEndpointRoundTripTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bowire-endpoint-plugins-").FullName;
    private readonly IBowirePathResolver _previous = BowirePaths.Current;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PluginEndpointRoundTripTests()
    {
        BowirePaths.Current = new BowirePathResolver(
            name => name == BowirePathResolver.DataDirVariable ? _root : null,
            () => _root);
    }

    public void Dispose()
    {
        BowirePaths.Current = _previous;
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task<IHost> StartHostAsync()
    {
        var host = new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(s => s.AddRouting())
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapBowirePluginEndpoints(basePath: string.Empty));
                }))
            .Build();
        await host.StartAsync(Ct);
        return host;
    }

    [Fact]
    public async Task An_Uploaded_Package_Is_Installed_By_The_Cli_And_Removed_Again()
    {
        Assert.True(
            File.Exists(BowirePluginEndpoints.ResolveBowireExecutable()),
            "the bowire apphost is expected beside the test assembly");
        using var host = await StartHostAsync();
        using var client = host.GetTestClient();
        var pluginDir = Path.Combine(BowirePluginRoot.Current, "Endpoint.RoundTrip");

        using (var upload = new MultipartFormDataContent())
        {
            using var part = new ByteArrayContent(NuGetPackageInstallerTests_NupkgFactory.NoDeps("Endpoint.RoundTrip", "1.0.0"));
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            upload.Add(part, "package", "Endpoint.RoundTrip.1.0.0.nupkg");

            using var installed = await client.PostAsync(new Uri("/api/plugins/install", UriKind.Relative), upload, Ct);
            var body = await installed.Content.ReadAsStringAsync(Ct);

            Assert.True(installed.StatusCode == HttpStatusCode.OK, body);
            using var json = JsonDocument.Parse(body);
            Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("Endpoint.RoundTrip", json.RootElement.GetProperty("output").GetString()!, StringComparison.Ordinal);
        }
        Assert.True(File.Exists(Path.Combine(pluginDir, "Stub.dll")), "the CLI put the plugin into the workbench's plugin directory");

        using var removed = await client.DeleteAsync(new Uri("/api/plugins/Endpoint.RoundTrip", UriKind.Relative), Ct);
        var removedBody = await removed.Content.ReadAsStringAsync(Ct);

        Assert.True(removed.StatusCode == HttpStatusCode.OK, removedBody);
        Assert.False(Directory.Exists(pluginDir), "uninstall removed the plugin directory");
    }
}
