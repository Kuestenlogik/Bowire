// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;

namespace Kuestenlogik.Bowire.Secrets.AzureKeyVault.Tests;

/// <summary>
/// #1158 — <c>{{akv.…}}</c> against Lowkey Vault: a secret's current version
/// and a named one, what is not there, a vault that cannot be reached or
/// trusted, a sign-in that fails, and the default credential chain.
/// </summary>
public sealed class AzureKeyVaultSecretSourceTests
{
    private static LowkeyVaultFixture Lowkey => LowkeyVaultFixture.Current;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_Secret_Is_Read()
    {
        var lookup = await Lowkey.Source().ResolveAsync("lab/api-key", Ct);

        Assert.Equal(BowireSecretLookupStatus.Found, lookup.Status);
        Assert.Equal("plain-key-1", lookup.Value);
    }

    [Fact]
    public async Task Without_A_Version_The_Current_One_Is_Read()
    {
        var lookup = await Lowkey.Source().ResolveAsync("lab/db-password", Ct);

        Assert.Equal("pw-42", lookup.Value);
    }

    [Fact]
    public async Task A_Named_Version_Is_Read()
    {
        var lookup = await Lowkey.Source().ResolveAsync($"lab/db-password/{Lowkey.OldPasswordVersion}", Ct);

        Assert.Equal(BowireSecretLookupStatus.Found, lookup.Status);
        Assert.Equal("old-pw", lookup.Value);
    }

    [Fact]
    public async Task A_Secret_The_Vault_Does_Not_Have_Is_Not_Found()
    {
        var lookup = await Lowkey.Source().ResolveAsync("lab/gone", Ct);

        Assert.Equal(BowireSecretLookupStatus.NotFound, lookup.Status);
        Assert.Equal("Azure Key Vault lab has no secret gone.", lookup.Error);
    }

    [Fact]
    public async Task A_Version_The_Secret_Does_Not_Have_Is_Not_Found()
    {
        var lookup = await Lowkey.Source().ResolveAsync("lab/db-password/00000000000000000000000000000000", Ct);

        Assert.Equal(BowireSecretLookupStatus.NotFound, lookup.Status);
        Assert.Equal("Azure Key Vault lab has no secret db-password version 00000000000000000000000000000000.", lookup.Error);
    }

    [Fact]
    public async Task A_Vault_Nothing_Listens_On_Is_Reported_Unreachable()
    {
        var source = new AzureKeyVaultSecretSource(_ => new Uri("https://localhost:1/"),
            static () => new LowkeyVaultFixture.AnyToken(), Lowkey.Options());

        var lookup = await source.ResolveAsync("lab/api-key", Ct);

        Assert.Equal(BowireSecretLookupStatus.Failed, lookup.Status);
        Assert.Equal("Azure Key Vault lab could not be reached.", lookup.Error);
    }

    [Fact]
    public async Task A_Vault_Whose_Certificate_Is_Not_Trusted_Is_Not_Read()
    {
        // The system's trust, as in production: the emulator's certificate is
        // its own. (The resource check is off so the request gets as far as TLS.)
        var options = new SecretClientOptions { DisableChallengeResourceVerification = true };
        options.Retry.MaxRetries = 0;

        var lookup = await Lowkey.Source(options: options).ResolveAsync("lab/api-key", Ct);

        Assert.Equal(BowireSecretLookupStatus.Failed, lookup.Status);
        Assert.Equal("Azure Key Vault lab could not be reached.", lookup.Error);
    }

    [Fact]
    public async Task A_Server_That_Asks_For_A_Token_For_Another_Resource_Gets_None()
    {
        // The SDK's check as the source has it: the emulator's challenge names
        // the vault itself, not a domain the vault lies below, as Azure's does.
        var options = Lowkey.Options();
        options.DisableChallengeResourceVerification = false;
        var asked = false;

        var lookup = await Lowkey.Source(() => new CountingToken(() => asked = true), options).ResolveAsync("lab/api-key", Ct);

        Assert.Equal(BowireSecretLookupStatus.Failed, lookup.Status);
        Assert.Equal("Azure Key Vault lab asked for a token for another resource; none was sent.", lookup.Error);
        Assert.False(asked);
    }

    [Fact]
    public async Task A_Sign_In_That_Fails_Says_So_Without_A_Value()
    {
        var lookup = await Lowkey.Source(static () => new NoSignIn()).ResolveAsync("lab/api-key", Ct);

        Assert.Equal(BowireSecretLookupStatus.Failed, lookup.Status);
        Assert.Equal("Azure Key Vault lab could not be asked for api-key: no Azure sign-in worked. Nobody is signed in.", lookup.Error);
    }

    [Fact]
    public async Task The_Default_Credential_Chain_Signs_In_Through_The_Managed_Identity()
    {
        // The fixture set IDENTITY_ENDPOINT and IDENTITY_HEADER, as an App
        // Service does; the emulator answers that token request.
        var lookup = await Lowkey.Source(static () => new DefaultAzureCredential()).ResolveAsync("lab/api-key", Ct);

        Assert.True(lookup.Status == BowireSecretLookupStatus.Found, lookup.Error);
        Assert.Equal("plain-key-1", lookup.Value);
    }

    [Theory]
    [InlineData("my-vault", "https://my-vault.vault.azure.net/")]
    [InlineData("my-vault.vault.azure.cn", "https://my-vault.vault.azure.cn/")]
    [InlineData("my-vault.vault.usgovcloudapi.net", "https://my-vault.vault.usgovcloudapi.net/")]
    public void A_Vault_Is_A_Name_In_The_Public_Cloud_Or_A_Host(string vault, string expected)
        => Assert.Equal(new Uri(expected), AzureKeyVaultSecretSource.VaultUri(vault));

    [Theory]
    [InlineData("my-vault/db-password", "my-vault", "db-password", null)]
    [InlineData("my-vault/db-password/1a2b", "my-vault", "db-password", "1a2b")]
    public void A_Reference_Names_Vault_Secret_And_Perhaps_Version(string reference, string vault, string name, string? version)
    {
        Assert.True(AzureKeyVaultSecretSource.TryParse(reference, out var v, out var n, out var ver));
        Assert.Equal((vault, name, version), (v, n, ver));
    }

    [Theory]
    [InlineData("")]
    [InlineData("my-vault")]
    [InlineData("my-vault/")]
    [InlineData("/db-password")]
    [InlineData("my-vault/db-password/1a2b/extra")]
    public async Task A_Malformed_Reference_Is_Refused(string reference)
    {
        var lookup = await new AzureKeyVaultSecretSource().ResolveAsync(reference, Ct);

        Assert.Equal(BowireSecretLookupStatus.Failed, lookup.Status);
        Assert.Equal($"'akv.{reference}' is not <vault>/<name> or <vault>/<name>/<version>.", lookup.Error);
    }

    private sealed class CountingToken(Action onAsked) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            onAsked();
            return new AccessToken("lowkey", DateTimeOffset.UtcNow.AddHours(1));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class NoSignIn : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => throw new CredentialUnavailableException("Nobody is signed in.\nNo credential is configured.");

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => throw new CredentialUnavailableException("Nobody is signed in.\nNo credential is configured.");
    }
}
