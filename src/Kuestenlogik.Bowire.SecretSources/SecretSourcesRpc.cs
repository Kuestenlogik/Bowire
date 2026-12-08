// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using Grpc.Core;
using Kuestenlogik.Bowire.Secrets;
using Kuestenlogik.Bowire.SecretSources.V1;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.SecretSources;

/// <summary>The handlers behind the SecretSources service (#682).</summary>
public static partial class SecretSourcesRpc
{
    /// <summary>The most references one call resolves.</summary>
    public const int MaxReferences = 100;

    /// <summary>
    /// The known sources, installed or not, ordered by prefix and paged
    /// (AIP-158). The page token names the last prefix returned, so a source
    /// installed between two pages is neither repeated nor skipped.
    /// </summary>
    /// <exception cref="RpcException"><c>INVALID_ARGUMENT</c> for a negative page size or a page token this service did not issue.</exception>
    public static ListSecretSourcesResponse List(
        IReadOnlyDictionary<string, IBowireSecretSource> installed, ListSecretSourcesRequest request)
    {
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(request);
        if (request.PageSize < 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "page_size must not be negative."));

        var after = DecodeToken(request.PageToken);
        var all = BowireSecretSourceCatalog.Known
            .Concat(installed.Keys
                .Where(p => BowireSecretSourceCatalog.Find(p) is null)
                .Select(p => new BowireSecretSourceInfo(p, p, "", p + ".…")))
            .OrderBy(s => s.Prefix, StringComparer.Ordinal)
            .Where(s => after is null || string.CompareOrdinal(s.Prefix, after) > 0)
            .ToList();

        var page = request.PageSize == 0 ? all : all.Take(request.PageSize).ToList();
        var response = new ListSecretSourcesResponse
        {
            NextPageToken = page.Count < all.Count ? EncodeToken(page[^1].Prefix) : "",
        };
        response.Sources.AddRange(page.Select(s => new SecretSource
        {
            Prefix = s.Prefix,
            Name = s.Name,
            Package = s.Package,
            Example = s.Example,
            Installed = installed.ContainsKey(s.Prefix),
        }));
        return response;
    }

    /// <summary>
    /// Resolve the request's references through <paramref name="resolver"/>.
    /// Logs which references were asked for and how many were found, never a value.
    /// </summary>
    /// <exception cref="RpcException"><c>INVALID_ARGUMENT</c> for no reference, more than <see cref="MaxReferences"/>, or one without a known prefix.</exception>
    public static async Task<ResolveSecretsResponse> ResolveAsync(
        BowireSecretResolver resolver, ResolveSecretsRequest request, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(logger);

        if (request.References.Count == 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "references is required."));
        if (request.References.Count > MaxReferences)
            throw new RpcException(new Status(StatusCode.InvalidArgument, $"At most {MaxReferences} references per call."));
        foreach (var reference in request.References)
        {
            if (!BowireSecretReferences.TrySplit(reference, out var prefix, out _) || !resolver.Prefixes.Contains(prefix, StringComparer.Ordinal))
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument,
                    $"'{reference}' is not a secret reference; known prefixes: {string.Join(", ", resolver.Prefixes)}."));
            }
        }

        var resolution = await resolver.ResolveAsync(request.References, ct).ConfigureAwait(false);
        if (logger.IsEnabled(LogLevel.Information))
        {
            var asked = string.Join(", ", request.References.Distinct(StringComparer.Ordinal));
            LogResolved(logger, request.References.Count, resolution.Values.Count, asked);
        }

        var response = new ResolveSecretsResponse();
        foreach (var (reference, value) in resolution.Values) response.Values[reference] = value;
        foreach (var (reference, error) in resolution.Errors) response.Errors[reference] = error;
        return response;
    }

    private static string EncodeToken(string prefix)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes("after:" + prefix));

    private static string? DecodeToken(string token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(token));
            if (text.StartsWith("after:", StringComparison.Ordinal)) return text["after:".Length..];
        }
        catch (FormatException)
        {
            // Falls through to the refusal below.
        }
        throw new RpcException(new Status(StatusCode.InvalidArgument, "page_token was not issued by this service."));
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Resolved {Found} of {Count} secret references: {References}")]
    private static partial void LogResolved(ILogger logger, int count, int found, string references);
}
