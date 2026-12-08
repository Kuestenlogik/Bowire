// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kuestenlogik.Bowire.Secrets;

/// <summary>One secret source Bowire knows of, installed or not.</summary>
/// <param name="Prefix">The variable prefix, e.g. <c>vault</c>.</param>
/// <param name="Name">The store's name, e.g. <c>HashiCorp Vault</c>.</param>
/// <param name="Package">The package that adds the source.</param>
/// <param name="Example">A reference in this source's shape, after the prefix's dot included.</param>
public sealed record BowireSecretSourceInfo(
    [property: JsonPropertyName("prefix")] string Prefix,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("package")] string Package,
    [property: JsonPropertyName("example")] string Example);

/// <summary>
/// #682 - the secret sources Bowire knows of, read from the
/// <c>secret-sources.json</c> shipped in core. A prefix listed here is a
/// secret even when its package is missing, so the reference is refused with
/// the package's name instead of being sent as text.
/// </summary>
public static class BowireSecretSourceCatalog
{
    private const string ResourceName = "Kuestenlogik.Bowire.Secrets.secret-sources.json";

    private static readonly Lazy<IReadOnlyList<BowireSecretSourceInfo>> s_known = new(Load);

    /// <summary>The known sources, in the catalogue's order.</summary>
    public static IReadOnlyList<BowireSecretSourceInfo> Known => s_known.Value;

    /// <summary>The known source with <paramref name="prefix"/>, or <c>null</c>.</summary>
    public static BowireSecretSourceInfo? Find(string prefix)
        => Known.FirstOrDefault(s => string.Equals(s.Prefix, prefix, StringComparison.Ordinal));

    private static IReadOnlyList<BowireSecretSourceInfo> Load()
    {
        using var stream = typeof(BowireSecretSourceCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The embedded resource {ResourceName} is missing.");
        var file = JsonSerializer.Deserialize<CatalogueFile>(stream)
            ?? throw new InvalidOperationException($"{ResourceName} is empty.");
        return file.Sources;
    }

    private sealed record CatalogueFile(
        [property: JsonPropertyName("sources")] IReadOnlyList<BowireSecretSourceInfo> Sources);
}
