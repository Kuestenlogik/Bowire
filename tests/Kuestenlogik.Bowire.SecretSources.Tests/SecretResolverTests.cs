// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Secrets;

namespace Kuestenlogik.Bowire.SecretSources.Tests;

/// <summary>#682: the catalogue, the reference scanner and the run-scoped resolver in core.</summary>
public sealed class SecretResolverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void The_Catalogue_Knows_The_Four_Stores_And_Their_Packages()
    {
        Assert.Equal(["vault", "awssm", "akv", "onepassword"], BowireSecretSourceCatalog.Known.Select(s => s.Prefix));
        Assert.Equal("Kuestenlogik.Bowire.Secrets.Vault", BowireSecretSourceCatalog.Find("vault")?.Package);
        Assert.Null(BowireSecretSourceCatalog.Find("keyring"));
    }

    [Fact]
    public void References_Are_Found_In_Both_Forms_Once_Each_And_Only_For_Secret_Prefixes()
    {
        var text = "Bearer {{ vault.secret/app#token }} ${vault.secret/app#token} {{env.host}} ${awssm.prod/db#pw} {{keyring.a/b}}";
        Assert.Equal(["vault.secret/app#token", "awssm.prod/db#pw"], BowireSecretReferences.Find(text, ["vault", "awssm"]));
        Assert.Empty(BowireSecretReferences.Find(null, ["vault"]));
        Assert.Empty(BowireSecretReferences.Find("{{vault.x}}", []));
    }

    [Fact]
    public async Task A_Reference_Whose_Package_Is_Missing_Names_The_Package()
    {
        var resolver = new BowireSecretResolver(new Dictionary<string, IBowireSecretSource>());

        var result = await resolver.ResolveAsync(["vault.secret/app#token"], Ct);

        Assert.Empty(result.Values);
        Assert.Equal(
            "{{vault.…}} needs the package Kuestenlogik.Bowire.Secrets.Vault (HashiCorp Vault), which is not installed.",
            result.Errors["vault.secret/app#token"]);
        Assert.False(resolver.IsInstalled("vault"));
        Assert.Contains("vault", resolver.Prefixes);
    }

    [Fact]
    public async Task Each_Reference_Is_Read_Once_For_The_Run()
    {
        var source = new CountingSource();
        var resolver = new BowireSecretResolver(new Dictionary<string, IBowireSecretSource> { ["vault"] = source });

        var first = await resolver.ResolveAsync(["vault.a#x", "vault.a#x", "vault.b#y"], Ct);
        var second = await resolver.ResolveAsync(["vault.a#x"], Ct);

        Assert.Equal("value-of-a#x", first.Values["vault.a#x"]);
        Assert.Equal("value-of-a#x", second.Values["vault.a#x"]);
        Assert.Equal(1, source.Reads["a#x"]);
        Assert.Equal(1, source.Reads["b#y"]);
    }

    [Fact]
    public async Task A_Failed_Read_Is_Asked_Again_And_A_Throwing_Source_Does_Not_Take_The_Batch_Down()
    {
        var source = new CountingSource();
        var resolver = new BowireSecretResolver(new Dictionary<string, IBowireSecretSource> { ["vault"] = source });

        var result = await resolver.ResolveAsync(["vault.fail", "vault.throw", "vault.ok"], Ct);
        await resolver.ResolveAsync(["vault.fail"], Ct);

        Assert.Equal("value-of-ok", result.Values["vault.ok"]);
        Assert.Equal("down", result.Errors["vault.fail"]);
        Assert.Equal("The vault source failed (InvalidOperationException).", result.Errors["vault.throw"]);
        Assert.DoesNotContain("token=", result.Errors["vault.throw"], StringComparison.Ordinal);
        Assert.Equal(2, source.Reads["fail"]);
    }

    [Fact]
    public void An_Installed_Source_Outside_The_Catalogue_Adds_Its_Prefix()
    {
        var resolver = new BowireSecretResolver(new Dictionary<string, IBowireSecretSource> { ["corpvault"] = new CountingSource() });
        Assert.Contains("corpvault", resolver.Prefixes);
        Assert.Equal(["corpvault.x"], resolver.FindReferences("{{corpvault.x}} {{vault.y}}").Take(1));
    }

    /// <summary>No public constructor, so the registry's assembly scan never installs it.</summary>
    internal sealed class CountingSource : IBowireSecretSource
    {
        internal CountingSource() { }

        public System.Collections.Concurrent.ConcurrentDictionary<string, int> Reads { get; } = new();

        public string Prefix => "vault";

        public Task<BowireSecretLookup> ResolveAsync(string reference, CancellationToken ct = default)
        {
            Reads.AddOrUpdate(reference, 1, (_, n) => n + 1);
            return reference switch
            {
                "fail" => Task.FromResult(BowireSecretLookup.Failed("down")),
                "throw" => throw new InvalidOperationException("token=hunter2"),
                _ => Task.FromResult(BowireSecretLookup.Found("value-of-" + reference)),
            };
        }
    }
}
