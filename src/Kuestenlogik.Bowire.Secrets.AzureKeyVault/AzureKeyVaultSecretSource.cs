// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using Azure;
using Azure.Core;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Kuestenlogik.Bowire.Secrets;

namespace Kuestenlogik.Bowire.Secrets.AzureKeyVault;

/// <summary>
/// #1158 - <c>{{akv.&lt;vault&gt;/&lt;name&gt;}}</c> and
/// <c>{{akv.&lt;vault&gt;/&lt;name&gt;/&lt;version&gt;}}</c>: a secret in Azure Key
/// Vault, its current version or the one named. <c>{{akv.my-vault/db-password}}</c>
/// reads <c>db-password</c> from <c>https://my-vault.vault.azure.net</c>.
/// </summary>
/// <remarks>
/// <para>
/// The vault is a name in the public cloud, or a host where it contains a dot:
/// <c>{{akv.my-vault.vault.azure.cn/db-password}}</c> reads from Azure China,
/// and the same goes for the other national clouds.
/// </para>
/// <para>
/// Authentication is <see cref="DefaultAzureCredential"/>, as the Azure CLI
/// and SDKs do it: environment (service principal), workload identity,
/// managed identity, then the developer's own sign-in (Visual Studio, Azure
/// CLI, Azure PowerShell, azd). CI therefore needs no Bowire-specific
/// credentials. The client checks, as Azure's SDK does by default, that a
/// vault's challenge names that vault, so no token goes to a host that only
/// claims to be one. Nothing is ever written.
/// </para>
/// </remarks>
public sealed class AzureKeyVaultSecretSource : IBowireSecretSource
{
    private readonly Func<string, Uri> _vaultUri;
    private readonly Lazy<TokenCredential> _credential;
    private readonly SecretClientOptions _options;
    private readonly ConcurrentDictionary<Uri, SecretClient> _clients = new();

    /// <summary>Connect to Azure through <see cref="DefaultAzureCredential"/>.</summary>
    public AzureKeyVaultSecretSource()
        : this(VaultUri, static () => new DefaultAzureCredential(), new SecretClientOptions()) { }

    /// <summary>Connect through the given vault addresses, credential and client options; for tests.</summary>
    internal AzureKeyVaultSecretSource(Func<string, Uri> vaultUri, Func<TokenCredential> credential, SecretClientOptions options)
    {
        _vaultUri = vaultUri;
        _credential = new(credential);
        _options = options;
    }

    /// <inheritdoc />
    public string Prefix => "akv";

    /// <inheritdoc />
    public async Task<BowireSecretLookup> ResolveAsync(string reference, CancellationToken ct = default)
    {
        if (!TryParse(reference, out var vault, out var name, out var version))
            return BowireSecretLookup.Failed($"'akv.{reference}' is not <vault>/<name> or <vault>/<name>/<version>.");

        Uri uri;
        try { uri = _vaultUri(vault); }
        catch (UriFormatException)
        {
            return BowireSecretLookup.Failed($"'{vault}' is not a vault name or host.");
        }

        var client = _clients.GetOrAdd(uri, u => new SecretClient(u, _credential.Value, _options));
        var what = version is null ? name : $"{name} version {version}";
        try
        {
            KeyVaultSecret secret = await client.GetSecretAsync(name, version, ct).ConfigureAwait(false);
            return BowireSecretLookup.Found(secret.Value ?? string.Empty);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return BowireSecretLookup.NotFound($"Azure Key Vault {vault} has no secret {what}.");
        }
        catch (RequestFailedException ex) when (ex.Status is 401 or 403)
        {
            return BowireSecretLookup.Failed($"Azure Key Vault {vault} refused to read {what} ({ex.ErrorCode ?? ex.Status.ToString(System.Globalization.CultureInfo.InvariantCulture)}).");
        }
        catch (RequestFailedException ex) when (ex.Status == 0)
        {
            // No answer at all: the name does not resolve, or nothing listens.
            return BowireSecretLookup.Failed($"Azure Key Vault {vault} could not be reached.");
        }
        catch (RequestFailedException ex)
        {
            return BowireSecretLookup.Failed($"Azure Key Vault {vault} answered {ex.ErrorCode ?? ex.Status.ToString(System.Globalization.CultureInfo.InvariantCulture)} for {what}.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("challenge resource", StringComparison.Ordinal))
        {
            // The SDK checks that the server's challenge names the vault's own
            // domain before it sends a token; this one named another.
            return BowireSecretLookup.Failed($"Azure Key Vault {vault} asked for a token for another resource; none was sent.");
        }
        catch (AuthenticationFailedException ex)
        {
            // DefaultAzureCredential lists every credential it tried; the
            // first line says that none worked, the rest which and why.
            return BowireSecretLookup.Failed($"Azure Key Vault {vault} could not be asked for {what}: no Azure sign-in worked. {FirstLine(ex.Message)}");
        }
    }

    /// <summary>The public cloud's address for a vault name; a name with a dot is a host already.</summary>
    internal static Uri VaultUri(string vault)
        => new(vault.Contains('.', StringComparison.Ordinal) ? $"https://{vault}/" : $"https://{vault}.vault.azure.net/");

    /// <summary>Split <c>my-vault/db-password/1a2b</c> into vault, name and version.</summary>
    internal static bool TryParse(string reference, out string vault, out string name, out string? version)
    {
        vault = string.Empty;
        name = string.Empty;
        version = null;
        if (string.IsNullOrWhiteSpace(reference)) return false;

        var parts = reference.Split('/');
        if (parts.Length is < 2 or > 3 || parts.Any(p => p.Length == 0)) return false;
        vault = parts[0];
        name = parts[1];
        version = parts.Length == 3 ? parts[2] : null;
        return true;
    }

    private static string FirstLine(string text)
    {
        var end = text.IndexOfAny(['\r', '\n']);
        return end < 0 ? text : text[..end];
    }
}
