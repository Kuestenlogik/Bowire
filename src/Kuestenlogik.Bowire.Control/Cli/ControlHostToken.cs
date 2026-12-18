// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.RegularExpressions;
using Kuestenlogik.Bowire.Secrets;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.Control.Cli;

/// <summary>
/// #1229: the bearer token the control commands and tools present to a host
/// that signs users in, so its sessions, claims and audit lines name the user.
/// It comes from <see cref="ConfigKey"/> (appsettings, or the
/// <c>BOWIRE_Control__Token</c> environment variable), or from <c>--token</c>,
/// which takes only a secret reference such as <c>{{vault.secret/bowire#token}}</c>:
/// the secret itself never goes on a command line, where the shell history and
/// the process list would keep it. A reference in either place is read through
/// the installed secret sources.
/// </summary>
internal static class ControlHostToken
{
    /// <summary>The configuration key holding the token, or a secret reference to it.</summary>
    public const string ConfigKey = "Bowire:Control:Token";

    /// <summary>Whether <paramref name="text"/> is one secret reference and nothing else.</summary>
    public static bool IsReference(string? text, BowireSecretResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        return resolver.FindReferences(text) is [var reference]
            && Placeholder(reference).Replace(text!, "").Trim().Length == 0;
    }

    /// <summary>Both placeholder forms of <paramref name="reference"/>, spaces inside the braces allowed.</summary>
    private static Regex Placeholder(string reference)
    {
        var name = Regex.Escape(reference);
        return new Regex($@"\{{\{{\s*{name}\s*\}}\}}|\$\{{\s*{name}\s*\}}", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    }

    /// <summary>
    /// The token to send: <paramref name="reference"/> (from <c>--token</c>) or
    /// else the configured value, a reference resolved through the secret
    /// sources. Null when neither is set.
    /// </summary>
    /// <exception cref="ControlCliException"><c>--token</c> is not a reference, or a reference cannot be read.</exception>
    public static async Task<string?> ResolveAsync(string? reference, IConfiguration? configuration, BowireSecretResolver resolver, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        if (!string.IsNullOrWhiteSpace(reference) && !IsReference(reference, resolver))
            throw new ControlCliException(
                "--token takes a secret reference such as {{vault.secret/bowire#token}}, never the token itself. "
                + $"Put a token in the configuration key {ConfigKey} (or the BOWIRE_Control__Token environment variable) instead.");
        var source = string.IsNullOrWhiteSpace(reference) ? configuration?[ConfigKey] : reference;
        if (string.IsNullOrWhiteSpace(source)) return null;
        var references = resolver.FindReferences(source);
        if (references.Count == 0) return source.Trim();
        var resolved = await resolver.ResolveAsync(references, ct).ConfigureAwait(false);
        if (resolved.Errors.Count > 0)
            throw new ControlCliException($"Cannot read the host token: {string.Join("; ", resolved.Errors.Select(e => $"{e.Key}: {e.Value}"))}");
        var token = source;
        foreach (var (key, value) in resolved.Values) token = Placeholder(key).Replace(token, _ => value);
        return token.Trim();
    }
}
