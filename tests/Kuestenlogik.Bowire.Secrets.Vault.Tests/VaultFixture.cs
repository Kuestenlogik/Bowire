// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Secrets.Vault.Tests;
using Kuestenlogik.Bowire.Testing;
using Testcontainers.Vault;
using VaultSharp;
using VaultSharp.V1.AuthMethods.Token;
using VaultSharp.V1.SecretsEngines;

[assembly: AssemblyFixture(typeof(VaultFixture))]

namespace Kuestenlogik.Bowire.Secrets.Vault.Tests;

/// <summary>
/// One Vault dev server for the assembly, with the secrets the tests read:
/// key/value version 2 at <c>secret/</c> (the dev server's own mount) and
/// version 1 at <c>kv1/</c>. Sets <c>VAULT_ADDR</c> and <c>VAULT_TOKEN</c> for the
/// process, as CI would, so the source and the service find it unaided.
/// Tests reach it as <see cref="Current"/>: xunit starts it before any test.
/// </summary>
internal sealed class VaultFixture : IAsyncLifetime
{
    public const string RootToken = "bowire-dev-root";

    private VaultContainer? _vault;

    private static VaultFixture? s_current;

    /// <summary>The running server; set before the first test of the assembly.</summary>
    public static VaultFixture Current => s_current ?? throw new InvalidOperationException("The Vault fixture has not started.");

    public string Address { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        // #1163 — Testcontainers checks for Docker once per process; it asks a woken engine.
        await DockerEngine.AwakeAsync(TestContext.Current.CancellationToken);
        _vault = new VaultBuilder("hashicorp/vault:2.2").WithRootToken(RootToken).Build();
        await _vault.StartAsync(TestContext.Current.CancellationToken);
        Address = _vault.GetBaseAddress().TrimEnd('/');

        var client = new VaultClient(new VaultClientSettings(Address, new TokenAuthMethodInfo(RootToken)));
        await client.V1.Secrets.KeyValue.V2.WriteSecretAsync("harbor/api",
            new Dictionary<string, object> { ["token"] = "tok-123", ["user"] = "pilot" }, mountPoint: "secret");
        await client.V1.Secrets.KeyValue.V2.WriteSecretAsync("harbor/single",
            new Dictionary<string, object> { ["password"] = "only-one" }, mountPoint: "secret");
        await client.V1.System.MountSecretBackendAsync(new SecretsEngine
        {
            Type = SecretsEngineType.KeyValueV1,
            Path = "kv1",
        });
        await client.V1.Secrets.KeyValue.V1.WriteSecretAsync("harbor/legacy",
            new Dictionary<string, object> { ["key"] = "v1-value" }, mountPoint: "kv1");

        Environment.SetEnvironmentVariable("VAULT_ADDR", Address);
        Environment.SetEnvironmentVariable("VAULT_TOKEN", RootToken);
        s_current = this;
    }

    public async ValueTask DisposeAsync()
    {
        if (_vault is not null) await _vault.DisposeAsync();
    }

    /// <summary>An environment for one test, without touching the process's.</summary>
    public Func<string, string?> Environment_(params (string Name, string Value)[] overrides)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VAULT_ADDR"] = Address,
            ["VAULT_TOKEN"] = RootToken,
        };
        foreach (var (name, value) in overrides) values[name] = value;
        return name => values.TryGetValue(name, out var v) && v.Length > 0 ? v : null;
    }
}
