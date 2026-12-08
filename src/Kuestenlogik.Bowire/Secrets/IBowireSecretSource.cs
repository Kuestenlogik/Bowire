// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Secrets;

/// <summary>
/// #682 - an external secret store a request reads a value from, as
/// <c>{{vault.secret/app#token}}</c>. Each store is its own optional package,
/// so core grows no vendor SDK; the registry finds an installed one by
/// assembly scan, as it finds protocol plugins.
/// </summary>
/// <remarks>
/// A source only reads. It is asked on demand for one reference at a time,
/// never lists or writes, and authenticates the way its vendor's own tools
/// do (an environment, a credential chain), so CI needs no Bowire-specific
/// credential plumbing. The resolver caches what it returns for the run.
/// </remarks>
public interface IBowireSecretSource
{
    /// <summary>
    /// The variable prefix, e.g. <c>vault</c> for <c>{{vault.…}}</c>. Must be
    /// one the catalogue lists (<see cref="BowireSecretSourceCatalog"/>).
    /// </summary>
    string Prefix { get; }

    /// <summary>
    /// Read the secret <paramref name="reference"/> names: the text after the
    /// prefix and its dot. Never throws for a miss or an unreachable store:
    /// those are a <see cref="BowireSecretLookup"/> that says so.
    /// </summary>
    Task<BowireSecretLookup> ResolveAsync(string reference, CancellationToken ct = default);
}

/// <summary>How a lookup ended.</summary>
public enum BowireSecretLookupStatus
{
    /// <summary>The store has the secret; <see cref="BowireSecretLookup.Value"/> carries it.</summary>
    Found,

    /// <summary>The store answered, and has no such secret or field.</summary>
    NotFound,

    /// <summary>The reference is malformed, the store refused, or it could not be reached.</summary>
    Failed,
}

/// <summary>The outcome of one secret lookup.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Value">The secret, when found.</param>
/// <param name="Error">
/// Why not, when not found or failed: short, and free of the secret and of
/// credentials, since it reaches the workbench and reports.
/// </param>
public sealed record BowireSecretLookup(BowireSecretLookupStatus Status, string? Value, string? Error)
{
    /// <summary>A found secret.</summary>
    public static BowireSecretLookup Found(string value) => new(BowireSecretLookupStatus.Found, value, null);

    /// <summary>A secret the store does not have.</summary>
    public static BowireSecretLookup NotFound(string error) => new(BowireSecretLookupStatus.NotFound, null, error);

    /// <summary>A lookup that could not be made.</summary>
    public static BowireSecretLookup Failed(string error) => new(BowireSecretLookupStatus.Failed, null, error);
}
