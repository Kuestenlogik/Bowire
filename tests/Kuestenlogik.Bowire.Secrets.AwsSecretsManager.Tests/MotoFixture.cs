// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Kuestenlogik.Bowire.Secrets.AwsSecretsManager.Tests;
using Kuestenlogik.Bowire.Testing;

[assembly: AssemblyFixture(typeof(MotoFixture))]

namespace Kuestenlogik.Bowire.Secrets.AwsSecretsManager.Tests;

/// <summary>
/// One moto server for the assembly, which emulates AWS Secrets Manager, with
/// the secrets the tests read. Sets the AWS environment for the process, as CI
/// would, so the source's default credential chain finds it unaided.
/// </summary>
internal sealed class MotoFixture : IAsyncLifetime
{
    private const int Port = 5000;

    private static MotoFixture? s_current;

    private IContainer? _moto;

    /// <summary>The running server; set before the first test of the assembly.</summary>
    public static MotoFixture Current => s_current ?? throw new InvalidOperationException("The moto fixture has not started.");

    public string Endpoint { get; private set; } = string.Empty;

    public string JsonSecretArn { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        // #1163 — Testcontainers checks for Docker once per process; it asks a woken engine.
        await DockerEngine.AwakeAsync(ct);
        _moto = new ContainerBuilder("motoserver/moto:5.2.7")
            .WithPortBinding(Port, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(Port).ForPath("/moto-api/")))
            .Build();
        await _moto.StartAsync(ct);
        Endpoint = $"http://{_moto.Hostname}:{_moto.GetMappedPublicPort(Port)}";

        using var client = Client();
        await client.CreateSecretAsync(new CreateSecretRequest { Name = "prod/api-key", SecretString = "plain-key-1" }, ct);
        JsonSecretArn = (await client.CreateSecretAsync(new CreateSecretRequest
        {
            Name = "prod/db",
            SecretString = """{"username":"pilot","password":"pw-42","port":5432}""",
        }, ct)).ARN;
        await client.CreateSecretAsync(new CreateSecretRequest { Name = "prod/not-json", SecretString = "just text" }, ct);
        await client.CreateSecretAsync(new CreateSecretRequest
        {
            Name = "prod/binary",
            SecretBinary = new MemoryStream([1, 2, 3]),
        }, ct);

        // What a CI job would have: the default chain reads these.
        Environment.SetEnvironmentVariable("AWS_ENDPOINT_URL", Endpoint);
        Environment.SetEnvironmentVariable("AWS_REGION", "us-east-1");
        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "test");
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "test");
        s_current = this;
    }

    public async ValueTask DisposeAsync()
    {
        if (_moto is not null) await _moto.DisposeAsync();
    }

    /// <summary>A client for the server, built explicitly rather than from the environment.</summary>
    public AmazonSecretsManagerClient Client(string? endpoint = null)
        => new(new BasicAWSCredentials("test", "test"), new AmazonSecretsManagerConfig
        {
            ServiceURL = endpoint ?? Endpoint,
            AuthenticationRegion = "us-east-1",
            MaxErrorRetry = 0,
        });
}
