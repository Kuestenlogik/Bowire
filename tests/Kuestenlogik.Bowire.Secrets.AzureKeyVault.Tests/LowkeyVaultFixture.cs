// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography.X509Certificates;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Security.KeyVault.Secrets;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Kuestenlogik.Bowire.Secrets.AzureKeyVault;
using Kuestenlogik.Bowire.Secrets.AzureKeyVault.Tests;
using Kuestenlogik.Bowire.Testing;

[assembly: AssemblyFixture(typeof(LowkeyVaultFixture))]

namespace Kuestenlogik.Bowire.Secrets.AzureKeyVault.Tests;

/// <summary>
/// One Lowkey Vault for the assembly, an emulator of Azure Key Vault's API,
/// with the secrets the tests read. Its vault is <c>lab</c> in the
/// references. Sets the managed-identity environment of an App Service, so
/// <c>DefaultAzureCredential</c> gets its token from the emulator unaided.
/// </summary>
/// <remarks>
/// Azure's SDK speaks only HTTPS to a vault, and the emulator's certificate
/// is its own. The tests trust exactly that certificate, which the emulator
/// hands out, and nothing else; the source itself never turns validation off.
/// </remarks>
internal sealed class LowkeyVaultFixture : IAsyncLifetime
{
    private const int ApiPort = 8443;
    private const int MetadataPort = 8080;

    private static LowkeyVaultFixture? s_current;
    private IContainer? _lowkey;
    private X509Certificate2? _certificate;
    private SocketsHttpHandler? _vaultHandler;
    private HttpClient? _vaultHttp;

    /// <summary>The running emulator; set before the first test of the assembly.</summary>
    public static LowkeyVaultFixture Current => s_current ?? throw new InvalidOperationException("The Lowkey Vault fixture has not started.");

    /// <summary>The address of the <c>lab</c> vault.</summary>
    public Uri VaultEndpoint { get; private set; } = null!;

    /// <summary>The version of <c>db-password</c> before the current one.</summary>
    public string OldPasswordVersion { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        // #1163 — Testcontainers checks for Docker once per process; it asks a woken engine.
        await DockerEngine.AwakeAsync(ct);
        _lowkey = new ContainerBuilder("nagyesta/lowkey-vault:7.4.30")
            .WithPortBinding(ApiPort, assignRandomHostPort: true)
            .WithPortBinding(MetadataPort, assignRandomHostPort: true)
            // Vaults are found by host name; the mapped port differs from 8443.
            .WithEnvironment("LOWKEY_ARGS", "--LOWKEY_VAULT_RELAXED_PORTS=true")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(MetadataPort).ForPath("/ping")))
            .Build();
        await _lowkey.StartAsync(ct);

        // The emulator's vault is named after the host it is asked by.
        VaultEndpoint = new Uri($"https://localhost:{_lowkey.GetMappedPublicPort(ApiPort)}/");
        var metadata = new Uri($"http://localhost:{_lowkey.GetMappedPublicPort(MetadataPort)}/metadata/");
        using (var http = new HttpClient())
        {
            var p12 = await http.GetByteArrayAsync(new Uri(metadata, "default-cert/lowkey-vault.p12"), ct);
            var password = await http.GetStringAsync(new Uri(metadata, "default-cert/password"), ct);
            _certificate = X509CertificateLoader.LoadPkcs12(p12, password);
        }
        var thumbprint = _certificate.Thumbprint;
        _vaultHandler = new SocketsHttpHandler
        {
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && string.Equals(certificate.GetCertHashString(), thumbprint, StringComparison.OrdinalIgnoreCase),
            },
        };
        _vaultHttp = new HttpClient(_vaultHandler, disposeHandler: false);

        var client = new SecretClient(VaultEndpoint, new AnyToken(), Options());
        await client.SetSecretAsync("api-key", "plain-key-1", ct);
        OldPasswordVersion = (await client.SetSecretAsync("db-password", "old-pw", ct)).Value.Properties.Version;
        await client.SetSecretAsync("db-password", "pw-42", ct);

        // What an App Service with a managed identity has: DefaultAzureCredential reads these.
        Environment.SetEnvironmentVariable("IDENTITY_ENDPOINT", new Uri(metadata, "identity/oauth2/token").ToString());
        Environment.SetEnvironmentVariable("IDENTITY_HEADER", "lowkey");
        s_current = this;
    }

    public async ValueTask DisposeAsync()
    {
        _vaultHttp?.Dispose();
        _vaultHandler?.Dispose();
        _certificate?.Dispose();
        if (_lowkey is not null) await _lowkey.DisposeAsync();
    }

    /// <summary>Client options for the emulator: its certificate trusted, and only it; no retries.</summary>
    public SecretClientOptions Options()
    {
        var options = new SecretClientOptions
        {
            Transport = new HttpClientTransport(_vaultHttp!),
            // Azure's challenge names the vaults' parent domain (vault.azure.net)
            // and the SDK checks the vault lies below it; the emulator's names
            // the vault itself, which no host lies below. Off for the emulator
            // only: the source keeps the check (it builds default options).
            DisableChallengeResourceVerification = true,
        };
        options.Retry.MaxRetries = 0;
        return options;
    }

    /// <summary>The source with <c>lab</c> pointing at the emulator; other vaults as in production.</summary>
    public AzureKeyVaultSecretSource Source(Func<TokenCredential>? credential = null, SecretClientOptions? options = null)
        => new(vault => vault == "lab" ? VaultEndpoint : AzureKeyVaultSecretSource.VaultUri(vault),
            credential ?? (static () => new AnyToken()), options ?? Options());

    /// <summary>The emulator takes any bearer token.</summary>
    internal sealed class AnyToken : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => new("lowkey", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
