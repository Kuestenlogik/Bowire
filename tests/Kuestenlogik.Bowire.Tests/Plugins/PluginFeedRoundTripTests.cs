// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.App;

namespace Kuestenlogik.Bowire.Tests.Plugins;

/// <summary>
/// #214 — <c>bowire plugin install / update / uninstall</c> against a real
/// NuGet v3 feed over HTTP (<see cref="NuGetFeedFixture"/>). Each test
/// publishes its own package ids, so the tests share one feed.
/// </summary>
[Trait("Category", "Docker")]
public sealed class PluginFeedRoundTripTests(NuGetFeedFixture feed) : IClassFixture<NuGetFeedFixture>, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bowire-feed-").FullName;
    private string PluginDir => Path.Combine(_root, "plugins");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Install_Resolves_The_Latest_Version_From_The_Feed()
    {
        await feed.PushAsync(NuGetPackageInstallerTests_NupkgFactory.NoDeps("Feed.Install", "1.0.0"), Ct);
        await feed.PushAsync(NuGetPackageInstallerTests_NupkgFactory.NoDeps("Feed.Install", "1.2.0"), Ct);
        using var output = new StringWriter();

        var exit = await PluginManager.InstallAsync("Feed.Install", version: null, PluginDir, [feed.Source],
            stdout: output, stderr: output, ct: Ct);

        Assert.True(exit == 0, output.ToString());
        Assert.True(File.Exists(Path.Combine(PluginDir, "Feed.Install", "Stub.dll")));
        var manifest = ReadManifest("Feed.Install");
        Assert.Equal("1.2.0", manifest.GetProperty("resolvedVersion").GetString());
        Assert.Equal(feed.Source, manifest.GetProperty("sources")[0].GetString());
    }

    [Fact]
    public async Task Install_Brings_A_Dependency_From_The_Feed()
    {
        await feed.PushAsync(NuGetPackageInstallerTests_NupkgFactory.NoDeps("Feed.Dependency", "1.0.0"), Ct);
        await feed.PushAsync(NuGetPackageInstallerTests_NupkgFactory.WithDep("Feed.Rooted", "1.0.0", "Feed.Dependency", "1.0.0"), Ct);
        using var output = new StringWriter();

        var exit = await PluginManager.InstallAsync("Feed.Rooted", "1.0.0", PluginDir, [feed.Source],
            stdout: output, stderr: output, ct: Ct);

        Assert.True(exit == 0, output.ToString());
        Assert.Contains("2 package(s)", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_Moves_To_A_Version_Published_After_The_Install()
    {
        await feed.PushAsync(NuGetPackageInstallerTests_NupkgFactory.NoDeps("Feed.Update", "1.0.0"), Ct);
        using var output = new StringWriter();
        Assert.Equal(0, await PluginManager.InstallAsync("Feed.Update", version: null, PluginDir, [feed.Source],
            stdout: output, stderr: output, ct: Ct));

        await feed.PushAsync(NuGetPackageInstallerTests_NupkgFactory.NoDeps("Feed.Update", "2.0.0"), Ct);
        var exit = await PluginManager.UpdateAsync("Feed.Update", targetVersion: null, PluginDir, [feed.Source],
            stdout: output, stderr: output, ct: Ct);

        Assert.True(exit == 0, output.ToString());
        Assert.Equal("2.0.0", ReadManifest("Feed.Update").GetProperty("resolvedVersion").GetString());
    }

    [Fact]
    public async Task Uninstall_Removes_A_Plugin_Installed_From_The_Feed()
    {
        await feed.PushAsync(NuGetPackageInstallerTests_NupkgFactory.NoDeps("Feed.Uninstall", "1.0.0"), Ct);
        using var output = new StringWriter();
        Assert.Equal(0, await PluginManager.InstallAsync("Feed.Uninstall", version: null, PluginDir, [feed.Source],
            stdout: output, stderr: output, ct: Ct));

        var exit = PluginManager.Uninstall("Feed.Uninstall", PluginDir, output, output);

        Assert.True(exit == 0, output.ToString());
        Assert.False(Directory.Exists(Path.Combine(PluginDir, "Feed.Uninstall")));
    }

    [Fact]
    public async Task Install_Of_A_Package_The_Feed_Lacks_Fails_And_Leaves_Nothing()
    {
        using var output = new StringWriter();

        var exit = await PluginManager.InstallAsync("Feed.Missing", version: null, PluginDir, [feed.Source],
            stdout: output, stderr: output, ct: Ct);

        Assert.Equal(1, exit);
        Assert.False(Directory.Exists(Path.Combine(PluginDir, "Feed.Missing")));
    }

    private JsonElement ReadManifest(string packageId)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(PluginDir, packageId, "plugin.json")));
        return doc.RootElement.Clone();
    }
}
