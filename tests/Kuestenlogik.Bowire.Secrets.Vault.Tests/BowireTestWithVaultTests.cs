// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.App;
using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.Secrets.Vault.Tests;

/// <summary>
/// #682 - <c>bowire test</c> with <c>{{vault.…}}</c> in a flow, against the
/// Vault dev server, with the sources the run finds installed: the Vault
/// package is referenced here as <c>bowire plugin install</c> would add it.
/// </summary>
public sealed class BowireTestWithVaultTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bowire-vault-flow-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best-effort */ }
    }

    private async Task<(int Code, string Output)> RunAsync(string reference, string expected)
    {
        _ = VaultFixture.Current;
        var path = Path.Combine(_dir, "flow.json");
        var body = System.Text.Json.JsonSerializer.Serialize("{\"id\":\"{{" + reference + "}}\"}");
        await File.WriteAllTextAsync(path, $$"""
            { "id": "flow_vault", "name": "vault", "nodes": [ {
              "id": "n1", "type": "request", "protocol": "{{VaultEchoProtocol.ProtocolId}}", "serverUrl": "http://echo.local",
              "service": "Svc", "method": "Echo", "body": {{body}},
              "expectations": [ { "id": "e1", "kind": "body-path", "operator": "equals", "target": "$.echo", "expected": "{{expected}}" } ]
            } ] }
            """, Ct);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await FlowTestRunner.RunAsync(new FlowTestCliOptions { FlowPath = path }, stdout, stderr, Ct);
        return (code, stdout + stderr.ToString());
    }

    [Fact]
    public async Task A_Flow_Reads_Its_Token_From_Vault_And_Never_Prints_It()
    {
        var (code, output) = await RunAsync("vault.secret/harbor/api#token", "tok-123");

        Assert.True(code == 0, output);
        Assert.Contains("1/1 expectations passed", output, StringComparison.Ordinal);
        Assert.DoesNotContain("tok-123", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Secret_Vault_Does_Not_Have_Stops_The_Run_Before_Any_Request()
    {
        var (code, output) = await RunAsync("vault.secret/harbor/gone#token", "x");

        Assert.Equal(2, code);
        Assert.Contains("{{vault.secret/harbor/gone#token}}: Vault has no secret secret/harbor/gone.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("n1", output, StringComparison.Ordinal);
    }
}

/// <summary>Echoes the request's <c>id</c>; found by the protocol registry's assembly scan.</summary>
internal sealed class VaultEchoProtocol : IBowireProtocol
{
    public const string ProtocolId = "_vault_echo";

    public string Name => "Echo (Vault tests)";
    public string Id => ProtocolId;
    public string IconSvg => string.Empty;

    public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
        => Task.FromResult(new List<BowireServiceInfo>());

    public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
        bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(jsonMessages[0]);
        var echo = doc.RootElement.GetProperty("id").GetString();
        return Task.FromResult(new InvokeResult(
            Response: System.Text.Json.JsonSerializer.Serialize(new { echo }),
            DurationMs: 1, Status: "OK", Metadata: new Dictionary<string, string>()));
    }

    public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield break;
    }

    public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        => Task.FromResult<IBowireChannel?>(null);
}
