// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Mcp;

/// <summary>
/// The server URLs an agent may send to through the MCP tools: the boundary
/// <c>bowire.invoke</c> holds, and every other tool that reaches a target
/// (#1226: the control tools).
/// </summary>
public static class BowireMcpAllowlist
{
    /// <summary>Whether an agent may send to <paramref name="url"/>: it is on the allowlist, or arbitrary URLs are allowed.</summary>
    public static bool Allows(BowireMcpOptions options, string? url)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.AllowArbitraryUrls) return true;
        if (string.IsNullOrWhiteSpace(url)) return false;
        foreach (var allowed in options.AllowedServerUrls)
        {
            if (string.Equals(allowed, url, StringComparison.OrdinalIgnoreCase)) return true;
            // Allow path-prefixed siblings of allowlisted base URLs so an
            // env entry "https://api.example/v1" also covers
            // ".../v1/users" without double-listing.
            if (!string.IsNullOrEmpty(allowed) &&
                url.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) &&
                EndsAtBoundary(allowed, url))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether the allowlisted <paramref name="allowed"/> prefix of
    /// <paramref name="url"/> ends where a URL component ends.
    /// </summary>
    /// <remarks>
    /// #877 — a bare text prefix let "https://api.example.com" cover
    /// "https://api.example.com.evil.io/" and "…com@evil.io/", and
    /// "http://localhost:5000" cover port 50001: other hosts and ports
    /// entirely. The prefix only covers what lies below it — a path, a
    /// query or a fragment — so the character after it must start one,
    /// unless the entry itself already ends in a slash.
    /// </remarks>
    private static bool EndsAtBoundary(string allowed, string url)
        => allowed.EndsWith('/') || url[allowed.Length] is '/' or '?' or '#';

    /// <summary>Why <paramref name="url"/> is refused, and how to allow it.</summary>
    public static string Denied(string url) =>
        $"URL \"{url}\" is not on the allowlist. Allowed URLs come from ~/.bowire/environments.json or BowireMcpOptions.AllowedServerUrls. Pass --allow-arbitrary-urls to the CLI (or set BowireMcpOptions.AllowArbitraryUrls = true) to drop this check; only do that in sandboxed contexts.";

    /// <summary>
    /// Why an agent may not send to a URL, or null when it may: the allowlist of
    /// <paramref name="options"/>, seeded as they ask.
    /// </summary>
    public static Func<string, string?> RefuseUrl(BowireMcpOptions options)
    {
        Seed(options);
        return url => Allows(options, url) ? null : Denied(url);
    }

    /// <summary>
    /// The allowlist seeded as the options ask: from the user's environments and,
    /// with <c>--allow-invoke</c>, typed URLs. Repeating it adds nothing; a file
    /// that cannot be read leaves the explicit list.
    /// </summary>
    public static void Seed(BowireMcpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.LoadAllowlistFromEnvironments)
        {
            try { BowireMcpTools.SeedAllowlistFromEnvironments(options); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { _ = ex; }
        }
        if (options.LoadAllowlistFromTypedUrls)
        {
            try { BowireMcpTools.SeedAllowlistFromTypedUrls(options); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { _ = ex; }
        }
    }
}
