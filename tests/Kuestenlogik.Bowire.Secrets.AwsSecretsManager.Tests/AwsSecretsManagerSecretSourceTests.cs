// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Amazon.Runtime;

namespace Kuestenlogik.Bowire.Secrets.AwsSecretsManager.Tests;

/// <summary>#1157: <c>{{awssm.&lt;secret-id&gt;#&lt;field&gt;}}</c> against the moto server.</summary>
public sealed class AwsSecretsManagerSecretSourceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MotoFixture Moto => MotoFixture.Current;

    private static AwsSecretsManagerSecretSource Source(string? endpoint = null) => new(() => Moto.Client(endpoint));

    [Fact]
    public async Task A_Plain_Secret_Is_Read_Whole()
        => Assert.Equal(BowireSecretLookup.Found("plain-key-1"), await Source().ResolveAsync("prod/api-key", Ct));

    [Theory]
    [InlineData("prod/db#password", "pw-42")]
    [InlineData("prod/db#port", "5432")]
    public async Task A_Field_Of_A_Json_Secret_Is_Read(string reference, string value)
        => Assert.Equal(value, (await Source().ResolveAsync(reference, Ct)).Value);

    [Fact]
    public async Task A_Secret_Is_Also_Found_By_Its_Arn()
        => Assert.Equal("pilot", (await Source().ResolveAsync(Moto.JsonSecretArn + "#username", Ct)).Value);

    [Fact]
    public async Task A_Binary_Secret_Is_Read_As_Base64()
        => Assert.Equal(Convert.ToBase64String([1, 2, 3]), (await Source().ResolveAsync("prod/binary", Ct)).Value);

    [Theory]
    [InlineData("prod/gone", BowireSecretLookupStatus.NotFound, "has no secret prod/gone")]
    [InlineData("prod/db#nope", BowireSecretLookupStatus.NotFound, "has no field 'nope'")]
    [InlineData("prod/not-json#field", BowireSecretLookupStatus.Failed, "is not JSON")]
    [InlineData("prod/binary#field", BowireSecretLookupStatus.Failed, "is a binary secret")]
    public async Task What_The_Store_Does_Not_Have_Says_So(string reference, BowireSecretLookupStatus status, string error)
    {
        var lookup = await Source().ResolveAsync(reference, Ct);
        Assert.Equal(status, lookup.Status);
        Assert.Contains(error, lookup.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_Unreachable_Endpoint_Fails()
    {
        var lookup = await Source("http://127.0.0.1:1").ResolveAsync("prod/api-key", Ct);
        Assert.Equal(BowireSecretLookupStatus.Failed, lookup.Status);
        Assert.Contains("prod/api-key", lookup.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Client_That_Cannot_Be_Built_Says_Why()
    {
        var source = new AwsSecretsManagerSecretSource(() => throw new AmazonClientException("No RegionEndpoint or ServiceURL configured"));
        var lookup = await source.ResolveAsync("prod/api-key", Ct);
        Assert.Equal("AWS Secrets Manager is not configured: No RegionEndpoint or ServiceURL configured", lookup.Error);
    }

    [Fact]
    public async Task The_Default_Credential_Chain_Finds_What_The_Environment_Sets()
    {
        _ = Moto;
        Assert.Equal("pw-42", (await new AwsSecretsManagerSecretSource().ResolveAsync("prod/db#password", Ct)).Value);
    }

    [Theory]
    [InlineData("prod/db#password", "prod/db", "password")]
    [InlineData("prod/db", "prod/db", null)]
    [InlineData("arn:aws:secretsmanager:eu-central-1:1:secret:prod/db-AbC#user", "arn:aws:secretsmanager:eu-central-1:1:secret:prod/db-AbC", "user")]
    public void A_Reference_Splits_Into_Secret_And_Field(string reference, string secretId, string? field)
    {
        Assert.True(AwsSecretsManagerSecretSource.TryParse(reference, out var id, out var f));
        Assert.Equal((secretId, field), (id, f));
    }

    [Theory]
    [InlineData("")]
    [InlineData("#password")]
    [InlineData("prod/db#")]
    public async Task A_Malformed_Reference_Is_Refused(string reference)
    {
        Assert.False(AwsSecretsManagerSecretSource.TryParse(reference, out _, out _));
        Assert.Equal(BowireSecretLookupStatus.Failed, (await Source().ResolveAsync(reference, Ct)).Status);
    }
}
