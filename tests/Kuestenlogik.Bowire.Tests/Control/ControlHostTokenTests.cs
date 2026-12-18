// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control.Cli;
using Kuestenlogik.Bowire.Secrets;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.Tests.Control;

/// <summary>
/// #1229: where the control commands' host token comes from. <c>--token</c>
/// takes a secret reference only; the configuration key may hold the token or
/// a reference; a reference is read through the secret sources.
/// </summary>
public sealed class ControlHostTokenTests
{
    private sealed class Vault(Dictionary<string, string> secrets) : IBowireSecretSource
    {
        public string Prefix => "vault";

        public Task<BowireSecretLookup> ResolveAsync(string reference, CancellationToken ct = default)
            => Task.FromResult(secrets.TryGetValue(reference, out var v) ? BowireSecretLookup.Found(v) : BowireSecretLookup.NotFound($"no secret {reference}"));
    }

    private static readonly BowireSecretResolver s_secrets = new(new Dictionary<string, IBowireSecretSource>
    {
        ["vault"] = new Vault(new() { ["secret/bowire#token"] = "from-vault" }),
    });

    private static IConfiguration Config(string? token) => new ConfigurationBuilder()
        .AddInMemoryCollection(token is null ? [] : [new(ControlHostToken.ConfigKey, token)]).Build();

    [Theory]
    [InlineData("{{vault.secret/bowire#token}}")]
    [InlineData("${vault.secret/bowire#token}")]
    [InlineData("  {{ vault.secret/bowire#token }}  ")]
    public async Task ATokenReference_OnTheCommandLine_IsReadFromItsSource(string reference)
    {
        var token = await ControlHostToken.ResolveAsync(reference, Config("ignored"), s_secrets, TestContext.Current.CancellationToken);

        Assert.Equal("from-vault", token);
    }

    [Theory]
    [InlineData("eyJhbGciOi.secret.token")]
    [InlineData("Bearer {{vault.secret/bowire#token}}")]
    [InlineData("{{vault.a}}{{vault.b}}")]
    public async Task ATokenOnTheCommandLine_ThatIsNotJustAReference_IsRefused_NamingTheConfigurationKey(string value)
    {
        var ex = await Assert.ThrowsAsync<ControlCliException>(()
            => ControlHostToken.ResolveAsync(value, null, s_secrets, TestContext.Current.CancellationToken));

        Assert.Contains(ControlHostToken.ConfigKey, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(value, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutTheOption_TheConfiguredToken_IsSentAsItIs()
    {
        var token = await ControlHostToken.ResolveAsync(null, Config(" plain-token "), s_secrets, TestContext.Current.CancellationToken);

        Assert.Equal("plain-token", token);
    }

    [Fact]
    public async Task AConfiguredReference_IsReadFromItsSource()
    {
        var token = await ControlHostToken.ResolveAsync(null, Config("{{vault.secret/bowire#token}}"), s_secrets, TestContext.Current.CancellationToken);

        Assert.Equal("from-vault", token);
    }

    [Fact]
    public async Task AReferenceThatCannotBeRead_SaysWhy()
    {
        var ex = await Assert.ThrowsAsync<ControlCliException>(()
            => ControlHostToken.ResolveAsync("{{vault.secret/other#token}}", null, s_secrets, TestContext.Current.CancellationToken));

        Assert.Contains("no secret secret/other#token", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NeitherSet_MeansNoToken()
        => Assert.Null(await ControlHostToken.ResolveAsync(null, Config(null), s_secrets, TestContext.Current.CancellationToken));

    [Theory]
    [InlineData("http://bowire.example:5080")]
    [InlineData("http://10.0.0.5:5080/bowire")]
    public async Task ATokenOverPlainHttp_ToAnotherMachine_IsRefused(string host)
    {
        var hosts = new ControlHosts(Config("plain-token"), secrets: () => s_secrets);

        var ex = await Assert.ThrowsAsync<ControlCliException>(() => hosts.ConnectAsync(host, null, TestContext.Current.CancellationToken));

        Assert.Contains("https", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://bowire.example:5443")]
    [InlineData("http://127.0.0.1:5080")]
    [InlineData("http://localhost:5080")]
    public async Task ATokenOverHttps_OrToThisMachine_IsSent(string host)
    {
        var hosts = new ControlHosts(Config("plain-token"), secrets: () => s_secrets);

        await using var connection = await hosts.ConnectAsync(host, null, TestContext.Current.CancellationToken);

        Assert.True(connection.Held);
    }
}
