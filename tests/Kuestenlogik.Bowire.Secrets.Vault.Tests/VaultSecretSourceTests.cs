// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Secrets.Vault.Tests;

/// <summary>#682: <c>{{vault.mount/path#field}}</c> against a Vault dev server.</summary>
public sealed class VaultSecretSourceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static VaultFixture Vault => VaultFixture.Current;

    private static VaultSecretSource Source(params (string, string)[] overrides) => new(Vault.Environment_(overrides), () => null);

    [Fact]
    public async Task A_Field_Of_A_Version_2_Secret_Is_Read()
    {
        var lookup = await Source().ResolveAsync("secret/harbor/api#token", Ct);
        Assert.Equal(BowireSecretLookup.Found("tok-123"), lookup);
    }

    [Fact]
    public async Task Without_A_Field_A_Single_Field_Secret_Gives_That_Field()
    {
        Assert.Equal("only-one", (await Source().ResolveAsync("secret/harbor/single", Ct)).Value);

        var several = await Source().ResolveAsync("secret/harbor/api", Ct);
        Assert.Equal(BowireSecretLookupStatus.Failed, several.Status);
        Assert.Contains("name one", several.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Version_1_Mount_Is_Read_When_The_Environment_Says_So()
    {
        var lookup = await Source(("VAULT_KV_VERSION", "1")).ResolveAsync("kv1/harbor/legacy#key", Ct);
        Assert.Equal("v1-value", lookup.Value);
    }

    [Theory]
    [InlineData("secret/harbor/missing#token", "no secret secret/harbor/missing")]
    [InlineData("secret/harbor/api#nope", "no field 'nope'")]
    public async Task What_Vault_Does_Not_Have_Is_Not_Found(string reference, string error)
    {
        var lookup = await Source().ResolveAsync(reference, Ct);
        Assert.Equal(BowireSecretLookupStatus.NotFound, lookup.Status);
        Assert.Contains(error, lookup.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Token_Vault_Refuses_Fails_Without_Echoing_It()
    {
        var lookup = await Source(("VAULT_TOKEN", "not-a-token")).ResolveAsync("secret/harbor/api#token", Ct);
        Assert.Equal(BowireSecretLookupStatus.Failed, lookup.Status);
        Assert.Contains("permission denied", lookup.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("not-a-token", lookup.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_Unreachable_Vault_Fails()
    {
        var lookup = await Source(("VAULT_ADDR", "http://127.0.0.1:1")).ResolveAsync("secret/harbor/api#token", Ct);
        Assert.Equal(BowireSecretLookupStatus.Failed, lookup.Status);
        Assert.Contains("could not be reached", lookup.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_An_Address_Or_Credentials_It_Says_What_To_Set()
    {
        var noAddress = await new VaultSecretSource(_ => null, () => null).ResolveAsync("secret/a#b", Ct);
        Assert.Contains("VAULT_ADDR", noAddress.Error, StringComparison.Ordinal);

        var noToken = await new VaultSecretSource(n => n == "VAULT_ADDR" ? Vault.Address : null, () => null)
            .ResolveAsync("secret/a#b", Ct);
        Assert.Contains("VAULT_TOKEN", noToken.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_Token_File_Of_The_Vault_Cli_Is_A_Credential()
    {
        var source = new VaultSecretSource(n => n == "VAULT_ADDR" ? Vault.Address : null, () => VaultFixture.RootToken + "\n");
        Assert.Equal("tok-123", (await source.ResolveAsync("secret/harbor/api#token", Ct)).Value);
    }

    [Theory]
    [InlineData("secret/harbor/api#token", "secret", "harbor/api", "token")]
    [InlineData("secret/harbor/api", "secret", "harbor/api", null)]
    [InlineData("kv/a/b/c/#f", "kv", "a/b/c", "f")]
    public void A_Reference_Splits_Into_Mount_Path_And_Field(string reference, string mount, string path, string? field)
    {
        Assert.True(VaultSecretSource.TryParse(reference, out var m, out var p, out var f));
        Assert.Equal((mount, path, field), (m, p, f));
    }

    [Theory]
    [InlineData("")]
    [InlineData("secret")]
    [InlineData("secret/")]
    [InlineData("/harbor")]
    [InlineData("secret/harbor#")]
    public async Task A_Malformed_Reference_Is_Refused(string reference)
    {
        Assert.False(VaultSecretSource.TryParse(reference, out _, out _, out _));
        Assert.Equal(BowireSecretLookupStatus.Failed, (await Source().ResolveAsync(reference, Ct)).Status);
    }
}
