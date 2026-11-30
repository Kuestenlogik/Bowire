// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.App;
using Kuestenlogik.Bowire.App.Configuration;
using Kuestenlogik.Bowire.Tests.Plugins;

namespace Kuestenlogik.Bowire.Tests.Cli;

/// <summary>
/// <c>bowire mock --mock-config</c> with data buckets and CRUD routes (#1096):
/// a configuration that does not add up is a usage error, named as such,
/// before anything starts.
/// </summary>
public sealed class MockCrudConfigCliTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bowire-mock-crud-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private async Task<(int Exit, string Error)> RunAsync(string config)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(path, config, TestContext.Current.CancellationToken);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = await MockCommand.RunAsync(new MockCliOptions { MockConfigPath = path }, TestPluginLoaders.None(),
            stdout, stderr, TestContext.Current.CancellationToken);
        return (exit, stderr.ToString());
    }

    [Fact]
    public async Task A_Route_Over_A_Bucket_That_Does_Not_Exist_Is_A_Usage_Error()
    {
        var (exit, error) = await RunAsync("""{ "crudRoutes": [ { "path": "/users", "bucket": "people" } ] }""");

        Assert.Equal(2, exit);
        Assert.Contains("--mock-config", error, StringComparison.Ordinal);
        Assert.Contains("people", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_Auth_Requirement_Named_Twice_Is_A_Usage_Error()
    {
        // #1103 — --require-auth and the auth block are two forms of one thing.
        var path = Path.Combine(_dir, "auth.json");
        await File.WriteAllTextAsync(path, """
            { "auth": { "required": true, "credential": "a" },
              "buckets": [ { "name": "u", "data": [] } ], "crudRoutes": [ { "path": "/u", "bucket": "u" } ] }
            """, TestContext.Current.CancellationToken);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exit = await MockCommand.RunAsync(new MockCliOptions { MockConfigPath = path, RequireAuth = "b" },
            TestPluginLoaders.None(), stdout, stderr, TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Contains("keep one", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_Auth_Recording_That_Does_Not_Resolve_Is_A_Usage_Error()
    {
        var (exit, error) = await RunAsync("""
            { "auth": { "required": true, "authRecordingId": "no-such-recording-1103" },
              "buckets": [ { "name": "u", "data": [] } ], "crudRoutes": [ { "path": "/u", "bucket": "u" } ] }
            """);

        Assert.Equal(2, exit);
        Assert.Contains("no-such-recording-1103", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Deriving_Buckets_Needs_An_OpenApi_Schema()
    {
        // #1098 — only an OpenAPI schema carries the resource shapes.
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var path = Path.Combine(_dir, "rec.json");
        await File.WriteAllTextAsync(path, """{ "id": "r", "name": "r", "steps": [] }""", TestContext.Current.CancellationToken);

        var exit = await MockCommand.RunAsync(new MockCliOptions { RecordingPath = path, DeriveBuckets = true },
            TestPluginLoaders.None(), stdout, stderr, TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Contains("--derive-buckets", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Configuration_Without_Crud_Routes_Is_No_Source_Of_Its_Own()
    {
        var (exit, error) = await RunAsync("""{ "fieldOverrides": [] }""");

        Assert.Equal(2, exit);
        Assert.Contains("CRUD routes", error, StringComparison.Ordinal);
    }
}
