// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.App;
using Kuestenlogik.Bowire.App.Configuration;
using Kuestenlogik.Bowire.Secrets;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// #682 - <c>{{vault.…}}</c> under <c>bowire test</c>, for flows and for
/// collections, against the echo stub: the value reaches the request, never
/// the output, and a reference without its package stops the run naming it.
/// </summary>
public sealed class TestRunnerSecretSourceTests : IDisposable
{
    private const string Secret = "tok-5ecret-42";
    private readonly string _dir = Directory.CreateTempSubdirectory("bowire-secret-sources-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best-effort */ }
    }

    private static BowireSecretResolver Resolver(FakeVault vault)
        => new(new Dictionary<string, IBowireSecretSource> { ["vault"] = vault });

    private async Task<string> FlowAsync(string body)
    {
        var path = Path.Combine(_dir, "flow.json");
        await File.WriteAllTextAsync(path, $$"""
            { "id": "flow_secret", "name": "secret", "nodes": [ {
              "id": "n1", "type": "request", "protocol": "_test_runner_stub", "serverUrl": "http://stub.local",
              "service": "Svc", "method": "Echo", "body": {{System.Text.Json.JsonSerializer.Serialize(body)}},
              "expectations": [ { "id": "e1", "kind": "body-path", "operator": "equals", "target": "$.echo", "expected": "{{Secret}}" } ]
            } ] }
            """, Ct);
        return path;
    }

    private async Task<string> CollectionAsync(string message)
    {
        var path = Path.Combine(_dir, "collection.json");
        await File.WriteAllTextAsync(path, $$"""
            { "name": "secret", "protocol": "_test_runner_stub", "serverUrl": "http://stub.local", "tests": [ {
              "name": "echo", "service": "Svc", "method": "Echo",
              "messages": [ {{System.Text.Json.JsonSerializer.Serialize(message)}} ],
              "assert": [ { "path": "echo", "op": "eq", "expected": "nope" } ]
            } ] }
            """, Ct);
        return path;
    }

    [Fact]
    public async Task A_Flow_Sends_The_Secret_And_Never_Prints_It()
    {
        var vault = new FakeVault();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var code = await FlowTestRunner.RunAsync(new FlowTestCliOptions
        {
            FlowPath = await FlowAsync("{\"id\":\"{{vault.secret/app#token}}\"}"),
            SecretResolver = Resolver(vault),
        }, stdout, stderr, Ct);

        var output = stdout + stderr.ToString();
        Assert.True(code == 0, output);
        Assert.DoesNotContain(Secret, output, StringComparison.Ordinal);
        Assert.Equal(["secret/app#token"], vault.Reads);
    }

    [Fact]
    public async Task A_Collection_Sends_The_Secret_And_Masks_It_In_A_Failure()
    {
        using var stdout = new StringWriter();
        var junit = Path.Combine(_dir, "junit.xml");

        var code = await TestRunner.RunAsync(new TestCliOptions
        {
            CollectionPath = await CollectionAsync("{\"id\":\"${vault.secret/app#token}\"}"),
            JUnitPath = junit,
            SecretResolver = Resolver(new FakeVault()),
        }, stdout, TextWriter.Null, Ct);

        // The assertion fails, so the report carries the actual echo: masked.
        Assert.Equal(1, code);
        Assert.DoesNotContain(Secret, stdout.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, await File.ReadAllTextAsync(junit, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_The_Package_The_Run_Stops_And_Names_It()
    {
        using var stderr = new StringWriter();

        var code = await FlowTestRunner.RunAsync(new FlowTestCliOptions
        {
            FlowPath = await FlowAsync("{\"id\":\"{{vault.secret/app#token}}\"}"),
            SecretResolver = new BowireSecretResolver(new Dictionary<string, IBowireSecretSource>()),
        }, TextWriter.Null, stderr, Ct);

        Assert.Equal(2, code);
        Assert.Contains(
            "error: {{vault.secret/app#token}}: {{vault.…}} needs the package Kuestenlogik.Bowire.Secrets.Vault (HashiCorp Vault), which is not installed.",
            stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Secret_The_Store_Does_Not_Have_Stops_The_Run()
    {
        using var stderr = new StringWriter();

        var code = await TestRunner.RunAsync(new TestCliOptions
        {
            CollectionPath = await CollectionAsync("{\"id\":\"{{vault.secret/gone#token}}\"}"),
            SecretResolver = Resolver(new FakeVault()),
        }, TextWriter.Null, stderr, Ct);

        Assert.Equal(2, code);
        Assert.Contains("{{vault.secret/gone#token}}: no such secret", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_Explicit_Env_Value_Wins_And_The_Store_Is_Not_Asked()
    {
        var vault = new FakeVault();

        var code = await FlowTestRunner.RunAsync(new FlowTestCliOptions
        {
            FlowPath = await FlowAsync("{\"id\":\"{{vault.secret/app#token}}\"}"),
            EnvOverrides = [$"vault.secret/app#token={Secret}"],
            SecretResolver = Resolver(vault),
        }, TextWriter.Null, TextWriter.Null, Ct);

        Assert.Equal(0, code);
        Assert.Empty(vault.Reads);
    }

    /// <summary>No public constructor, so the registry's assembly scan never installs it.</summary>
    private sealed class FakeVault : IBowireSecretSource
    {
        internal FakeVault() { }

        public List<string> Reads { get; } = [];

        public string Prefix => "vault";

        public Task<BowireSecretLookup> ResolveAsync(string reference, CancellationToken ct = default)
        {
            lock (Reads) Reads.Add(reference);
            return Task.FromResult(reference == "secret/app#token"
                ? BowireSecretLookup.Found(Secret)
                : BowireSecretLookup.NotFound("no such secret"));
        }
    }
}
