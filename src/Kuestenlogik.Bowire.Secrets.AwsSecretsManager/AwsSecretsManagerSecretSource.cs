// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Kuestenlogik.Bowire.Secrets;

namespace Kuestenlogik.Bowire.Secrets.AwsSecretsManager;

/// <summary>
/// #1157 - <c>{{awssm.&lt;secret-id&gt;}}</c> and <c>{{awssm.&lt;secret-id&gt;#&lt;field&gt;}}</c>:
/// a secret in AWS Secrets Manager, or a field of a secret stored as JSON.
/// <c>{{awssm.prod/db#password}}</c> reads the field <c>password</c> of the
/// secret <c>prod/db</c>; the secret id may also be its ARN.
/// </summary>
/// <remarks>
/// The client is the AWS SDK's own, built as the AWS CLI is: credentials from
/// the default chain (environment, shared profile, SSO, web identity, the
/// container or instance role), the region from <c>AWS_REGION</c> or the
/// profile, and an endpoint override from <c>AWS_ENDPOINT_URL</c> where one
/// is set. CI therefore needs no Bowire-specific credentials. Reads only the
/// current version (<c>AWSCURRENT</c>); nothing is ever written.
/// </remarks>
public sealed class AwsSecretsManagerSecretSource : IBowireSecretSource
{
    private readonly Lazy<(IAmazonSecretsManager? Client, string? Error)> _client;

    /// <summary>Connect through the AWS default credential chain and configuration.</summary>
    public AwsSecretsManagerSecretSource() : this(static () => new AmazonSecretsManagerClient()) { }

    /// <summary>Connect through <paramref name="create"/>; for tests.</summary>
    internal AwsSecretsManagerSecretSource(Func<IAmazonSecretsManager> create)
    {
        _client = new(() =>
        {
            try { return (create(), null); }
            catch (AmazonClientException ex)
            {
                return (null, $"AWS Secrets Manager is not configured: {ex.Message}");
            }
        });
    }

    /// <inheritdoc />
    public string Prefix => "awssm";

    /// <inheritdoc />
    public async Task<BowireSecretLookup> ResolveAsync(string reference, CancellationToken ct = default)
    {
        if (!TryParse(reference, out var secretId, out var field))
            return BowireSecretLookup.Failed($"'awssm.{reference}' is not <secret-id> or <secret-id>#<field>.");

        var (client, error) = _client.Value;
        if (client is null) return BowireSecretLookup.Failed(error!);

        GetSecretValueResponse response;
        try
        {
            response = await client.GetSecretValueAsync(new GetSecretValueRequest { SecretId = secretId }, ct).ConfigureAwait(false);
        }
        catch (ResourceNotFoundException)
        {
            return BowireSecretLookup.NotFound($"AWS Secrets Manager has no secret {secretId}.");
        }
        catch (AmazonSecretsManagerException ex) when (ex.ErrorCode is "AccessDeniedException" or "UnrecognizedClientException")
        {
            return BowireSecretLookup.Failed($"AWS Secrets Manager refused to read {secretId} ({ex.ErrorCode}).");
        }
        catch (AmazonServiceException ex)
        {
            return BowireSecretLookup.Failed($"AWS Secrets Manager answered {ex.ErrorCode ?? ((int)ex.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture)} for {secretId}.");
        }
        catch (AmazonClientException ex)
        {
            // No credentials, no region, or no connection: the SDK says which.
            return BowireSecretLookup.Failed($"AWS Secrets Manager could not be asked for {secretId}: {ex.Message}");
        }
        catch (HttpRequestException)
        {
            return BowireSecretLookup.Failed($"AWS Secrets Manager could not be reached for {secretId}.");
        }

        if (response.SecretString is null)
        {
            if (field is not null)
                return BowireSecretLookup.Failed($"{secretId} is a binary secret; it has no field '{field}'.");
            return BowireSecretLookup.Found(Convert.ToBase64String(response.SecretBinary?.ToArray() ?? []));
        }
        if (field is null) return BowireSecretLookup.Found(response.SecretString);

        return Field(secretId, response.SecretString, field);
    }

    /// <summary>Split <c>prod/db#password</c> into the secret id and the field.</summary>
    internal static bool TryParse(string reference, out string secretId, out string? field)
    {
        secretId = string.Empty;
        field = null;
        if (string.IsNullOrWhiteSpace(reference)) return false;

        var hash = reference.LastIndexOf('#');
        if (hash < 0)
        {
            secretId = reference;
            return true;
        }
        secretId = reference[..hash];
        field = reference[(hash + 1)..];
        return secretId.Length > 0 && field.Length > 0;
    }

    private static BowireSecretLookup Field(string secretId, string secret, string field)
    {
        JsonDocument json;
        try { json = JsonDocument.Parse(secret); }
        catch (JsonException)
        {
            return BowireSecretLookup.Failed($"{secretId} is not JSON; it has no field '{field}'.");
        }
        using (json)
        {
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                return BowireSecretLookup.Failed($"{secretId} is not a JSON object; it has no field '{field}'.");
            if (!json.RootElement.TryGetProperty(field, out var value))
                return BowireSecretLookup.NotFound($"{secretId} has no field '{field}'.");
            return BowireSecretLookup.Found(value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.GetRawText());
        }
    }
}
