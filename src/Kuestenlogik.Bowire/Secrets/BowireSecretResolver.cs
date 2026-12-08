// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;

namespace Kuestenlogik.Bowire.Secrets;

/// <summary>The values and the refusals of one batch of secret references.</summary>
/// <param name="Values">Reference (<c>vault.secret/app#token</c>) → secret, for those found.</param>
/// <param name="Errors">Reference → why not, for the others.</param>
public sealed record BowireSecretResolution(
    IReadOnlyDictionary<string, string> Values,
    IReadOnlyDictionary<string, string> Errors);

/// <summary>
/// #682 - resolves secret-source references for one run: a workbench session,
/// a <c>bowire test</c> run. Each distinct reference is read once and cached
/// for the resolver's lifetime; nothing is written back or kept on disk.
/// </summary>
public sealed class BowireSecretResolver
{
    private readonly IReadOnlyDictionary<string, IBowireSecretSource> _installed;
    private readonly ConcurrentDictionary<string, Lazy<Task<BowireSecretLookup>>> _cache = new(StringComparer.Ordinal);

    /// <summary>Resolve through <paramref name="installed"/>, keyed by prefix.</summary>
    public BowireSecretResolver(IReadOnlyDictionary<string, IBowireSecretSource> installed)
    {
        ArgumentNullException.ThrowIfNull(installed);
        _installed = installed;
        Prefixes = BowireSecretSourceCatalog.Known.Select(s => s.Prefix)
            .Concat(installed.Keys)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Resolve through the sources installed in this process.</summary>
    public static BowireSecretResolver ForInstalledSources() => new(BowireSecretSourceRegistry.Discover());

    /// <summary>
    /// Every prefix that marks a secret: the catalogue's, installed or not,
    /// and any installed source's own.
    /// </summary>
    public IReadOnlyList<string> Prefixes { get; }

    /// <summary>Whether <paramref name="prefix"/>'s source is installed.</summary>
    public bool IsInstalled(string prefix) => _installed.ContainsKey(prefix);

    /// <summary>The secret references in <paramref name="text"/>, prefix included.</summary>
    public IReadOnlyList<string> FindReferences(string? text) => BowireSecretReferences.Find(text, Prefixes);

    /// <summary>
    /// Resolve <paramref name="references"/> (each with its prefix, e.g.
    /// <c>vault.secret/app#token</c>). A reference whose package is missing is
    /// refused with the package's name; never throws for a single reference.
    /// </summary>
    public async Task<BowireSecretResolution> ResolveAsync(IEnumerable<string> references, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(references);
        var distinct = references.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.Ordinal).ToArray();
        var lookups = await Task.WhenAll(distinct.Select(r => LookupAsync(r, ct))).ConfigureAwait(false);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < distinct.Length; i++)
        {
            if (lookups[i] is { Status: BowireSecretLookupStatus.Found, Value: { } value }) values[distinct[i]] = value;
            else errors[distinct[i]] = lookups[i].Error ?? "not resolved";
        }
        return new BowireSecretResolution(values, errors);
    }

    private Task<BowireSecretLookup> LookupAsync(string key, CancellationToken ct)
    {
        if (!BowireSecretReferences.TrySplit(key, out var prefix, out var reference))
            return Task.FromResult(BowireSecretLookup.Failed($"'{key}' is not a secret reference (prefix.reference)."));

        if (!_installed.TryGetValue(prefix, out var source))
        {
            var known = BowireSecretSourceCatalog.Find(prefix);
            return Task.FromResult(BowireSecretLookup.Failed(known is null
                ? $"No secret source for '{prefix}' is installed."
                : $"{{{{{prefix}.…}}}} needs the package {known.Package} ({known.Name}), which is not installed."));
        }

        // A failed or cancelled read is not cached: the next send asks again.
        var lazy = _cache.GetOrAdd(key, _ => new Lazy<Task<BowireSecretLookup>>(() => ReadAsync(source, reference, ct)));
        return AwaitAndEvictFailures(key, lazy);
    }

    private async Task<BowireSecretLookup> AwaitAndEvictFailures(string key, Lazy<Task<BowireSecretLookup>> lazy)
    {
        BowireSecretLookup lookup;
        try
        {
            lookup = await lazy.Value.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _cache.TryRemove(new KeyValuePair<string, Lazy<Task<BowireSecretLookup>>>(key, lazy));
            throw;
        }
        if (lookup.Status == BowireSecretLookupStatus.Failed)
            _cache.TryRemove(new KeyValuePair<string, Lazy<Task<BowireSecretLookup>>>(key, lazy));
        return lookup;
    }

    private static async Task<BowireSecretLookup> ReadAsync(IBowireSecretSource source, string reference, CancellationToken ct)
    {
        try
        {
            return await source.ResolveAsync(reference, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The contract says a source never throws for a miss; one that does
            // still must not take the other references of the batch down. The
            // type alone, as a message may carry a path or a token.
            return BowireSecretLookup.Failed($"The {source.Prefix} source failed ({ex.GetType().Name}).");
        }
    }
}
