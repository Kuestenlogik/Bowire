// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Secrets;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// #682 - <c>{{vault.…}}</c> and the other secret-store references under
/// <c>bowire test</c>. Every reference a run's requests name is read once,
/// before the first request, and seeded into the run's variables under its
/// full key (<c>vault.secret/app#token</c>), where the resolver finds it as it
/// finds a keyring entry. Each value joins the run's redactor, so no report
/// or console line shows it.
/// </summary>
internal static class SecretSourceVars
{
    /// <summary>
    /// Resolve the references in <paramref name="texts"/> into <paramref name="env"/>.
    /// A key <paramref name="env"/> already holds (an explicit <c>--env</c>) is kept.
    /// </summary>
    /// <returns>
    /// The resolved values, for the redactor, and one line per reference that
    /// could not be read. A run with any such line does not start: sending a
    /// placeholder where a credential belongs helps no one.
    /// </returns>
    public static async Task<(IReadOnlyList<string> Values, IReadOnlyList<string> Errors)> SeedAsync(
        IEnumerable<string?> texts, IDictionary<string, string> env, BowireSecretResolver resolver, CancellationToken ct)
    {
        var references = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in texts)
        {
            foreach (var key in resolver.FindReferences(text))
            {
                if (!env.ContainsKey(key) && seen.Add(key)) references.Add(key);
            }
        }
        if (references.Count == 0) return ([], []);

        var resolution = await resolver.ResolveAsync(references, ct).ConfigureAwait(false);
        foreach (var (key, value) in resolution.Values) env[key] = value;
        var errors = resolution.Errors
            .OrderBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => $"{{{{{e.Key}}}}}: {e.Value}")
            .ToList();
        return (resolution.Values.Values.ToList(), errors);
    }
}
