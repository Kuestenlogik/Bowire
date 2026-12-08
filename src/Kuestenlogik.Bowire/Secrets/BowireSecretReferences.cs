// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.RegularExpressions;

namespace Kuestenlogik.Bowire.Secrets;

/// <summary>
/// #682 - finds secret-source references in a template: <c>{{vault.X}}</c>
/// and <c>${vault.X}</c>, the two placeholder forms every Bowire variable
/// takes. A reference is returned whole, prefix included (<c>vault.X</c>),
/// the key the request's variables are seeded under.
/// </summary>
public static class BowireSecretReferences
{
    /// <summary>
    /// The secret references in <paramref name="text"/> whose prefix is one of
    /// <paramref name="prefixes"/>, each once, in order of appearance.
    /// </summary>
    public static IReadOnlyList<string> Find(string? text, IEnumerable<string> prefixes)
    {
        ArgumentNullException.ThrowIfNull(prefixes);
        if (string.IsNullOrEmpty(text)) return [];
        var alternatives = string.Join('|', prefixes.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Regex.Escape));
        if (alternatives.Length == 0) return [];

        var pattern = new Regex(
            $@"\{{\{{\s*((?:{alternatives})\.[^}}\s]+)\s*\}}\}}|\$\{{\s*((?:{alternatives})\.[^}}\s]+)\s*\}}",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
        var found = new List<string>();
        foreach (Match match in pattern.Matches(text))
        {
            var reference = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (!found.Contains(reference, StringComparer.Ordinal)) found.Add(reference);
        }
        return found;
    }

    /// <summary>
    /// Split <c>vault.secret/app#token</c> into its prefix (<c>vault</c>) and the
    /// reference the source reads (<c>secret/app#token</c>).
    /// </summary>
    public static bool TrySplit(string key, out string prefix, out string reference)
    {
        ArgumentNullException.ThrowIfNull(key);
        var dot = key.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot == key.Length - 1)
        {
            prefix = reference = string.Empty;
            return false;
        }
        prefix = key[..dot];
        reference = key[(dot + 1)..];
        return true;
    }
}
