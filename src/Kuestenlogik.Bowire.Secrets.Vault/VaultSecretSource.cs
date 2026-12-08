// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http;
using System.Text.Json;
using Kuestenlogik.Bowire.Secrets;
using VaultSharp;
using VaultSharp.Core;
using VaultSharp.V1.AuthMethods;
using VaultSharp.V1.AuthMethods.AppRole;
using VaultSharp.V1.AuthMethods.Token;

namespace Kuestenlogik.Bowire.Secrets.Vault;

/// <summary>
/// #682 - <c>{{vault.&lt;mount&gt;/&lt;path&gt;#&lt;field&gt;}}</c>: a field of a key/value
/// secret in HashiCorp Vault, e.g. <c>{{vault.secret/harbor/api#token}}</c>
/// reads the field <c>token</c> of <c>harbor/api</c> in the mount <c>secret</c>.
/// </summary>
/// <remarks>
/// <para>
/// The first segment is the mount. Without a field, a secret with a single
/// field gives that field. Key/value version 2 unless <c>VAULT_KV_VERSION</c>
/// says 1.
/// </para>
/// <para>
/// It connects as the Vault CLI does: <c>VAULT_ADDR</c>, <c>VAULT_NAMESPACE</c>,
/// and a token from <c>VAULT_TOKEN</c> or <c>~/.vault-token</c>; or AppRole with
/// <c>VAULT_ROLE_ID</c> and <c>VAULT_SECRET_ID</c>. CI therefore needs no
/// Bowire-specific credentials.
/// </para>
/// </remarks>
public sealed class VaultSecretSource : IBowireSecretSource
{
    private readonly Func<string, string?> _environment;
    private readonly Func<string?> _tokenFile;
    private readonly Lazy<(IVaultClient? Client, string? Error)> _client;

    /// <summary>Connect through the process environment, as the Vault CLI does.</summary>
    public VaultSecretSource() : this(Environment.GetEnvironmentVariable, ReadTokenFile) { }

    /// <summary>Connect through <paramref name="environment"/>; for tests.</summary>
    internal VaultSecretSource(Func<string, string?> environment, Func<string?> tokenFile)
    {
        _environment = environment;
        _tokenFile = tokenFile;
        _client = new(Connect);
    }

    /// <inheritdoc />
    public string Prefix => "vault";

    /// <inheritdoc />
    public async Task<BowireSecretLookup> ResolveAsync(string reference, CancellationToken ct = default)
    {
        if (!TryParse(reference, out var mount, out var path, out var field))
            return BowireSecretLookup.Failed($"'vault.{reference}' is not <mount>/<path>#<field>.");

        var (client, error) = _client.Value;
        if (client is null) return BowireSecretLookup.Failed(error!);

        IDictionary<string, object> data;
        try
        {
            data = KvVersion() == 1
                ? (await client.V1.Secrets.KeyValue.V1.ReadSecretAsync(path, mount).WaitAsync(ct).ConfigureAwait(false)).Data
                : (await client.V1.Secrets.KeyValue.V2.ReadSecretAsync(path, mountPoint: mount).WaitAsync(ct).ConfigureAwait(false)).Data.Data;
        }
        catch (VaultApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return BowireSecretLookup.NotFound($"Vault has no secret {mount}/{path}.");
        }
        catch (VaultApiException ex) when (ex.HttpStatusCode == HttpStatusCode.Forbidden)
        {
            return BowireSecretLookup.Failed($"Vault refused to read {mount}/{path} (permission denied).");
        }
        catch (VaultApiException ex)
        {
            return BowireSecretLookup.Failed($"Vault answered {(int)ex.HttpStatusCode} for {mount}/{path}.");
        }
        catch (HttpRequestException)
        {
            return BowireSecretLookup.Failed($"Vault at {_environment("VAULT_ADDR")} could not be reached.");
        }

        if (field is null)
        {
            return data.Count == 1
                ? BowireSecretLookup.Found(Text(data.Single().Value))
                : BowireSecretLookup.Failed($"{mount}/{path} has {data.Count} fields; name one: vault.{mount}/{path}#<field>.");
        }
        return data.TryGetValue(field, out var value)
            ? BowireSecretLookup.Found(Text(value))
            : BowireSecretLookup.NotFound($"{mount}/{path} has no field '{field}'.");
    }

    /// <summary>Split <c>secret/harbor/api#token</c> into mount, path and field.</summary>
    internal static bool TryParse(string reference, out string mount, out string path, out string? field)
    {
        mount = path = string.Empty;
        field = null;
        if (string.IsNullOrWhiteSpace(reference)) return false;

        var hash = reference.IndexOf('#', StringComparison.Ordinal);
        var location = hash < 0 ? reference : reference[..hash];
        if (hash >= 0)
        {
            field = reference[(hash + 1)..];
            if (field.Length == 0) return false;
        }

        var slash = location.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == location.Length - 1) return false;
        mount = location[..slash];
        path = location[(slash + 1)..].Trim('/');
        return path.Length > 0;
    }

    private (IVaultClient? Client, string? Error) Connect()
    {
        var address = _environment("VAULT_ADDR");
        if (string.IsNullOrWhiteSpace(address))
            return (null, "VAULT_ADDR is not set: Bowire reads Vault's address as the Vault CLI does.");

        IAuthMethodInfo auth;
        var roleId = _environment("VAULT_ROLE_ID");
        var secretId = _environment("VAULT_SECRET_ID");
        if (!string.IsNullOrWhiteSpace(roleId) && !string.IsNullOrWhiteSpace(secretId))
        {
            auth = new AppRoleAuthMethodInfo(roleId, secretId);
        }
        else
        {
            var token = _environment("VAULT_TOKEN");
            if (string.IsNullOrWhiteSpace(token)) token = _tokenFile();
            if (string.IsNullOrWhiteSpace(token))
                return (null, "No Vault credentials: set VAULT_TOKEN (or log in with the Vault CLI), or VAULT_ROLE_ID and VAULT_SECRET_ID.");
            auth = new TokenAuthMethodInfo(token.Trim());
        }

        var settings = new VaultClientSettings(address, auth);
        var ns = _environment("VAULT_NAMESPACE");
        if (!string.IsNullOrWhiteSpace(ns)) settings.Namespace = ns;
        return (new VaultClient(settings), null);
    }

    private int KvVersion() => _environment("VAULT_KV_VERSION")?.Trim() == "1" ? 1 : 2;

    private static string Text(object? value) => value switch
    {
        null => string.Empty,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() ?? string.Empty,
        JsonElement e => e.GetRawText(),
        _ => JsonSerializer.Serialize(value),
    };

    private static string? ReadTokenFile()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var file = Path.Combine(home, ".vault-token");
        return File.Exists(file) ? File.ReadAllText(file) : null;
    }
}
