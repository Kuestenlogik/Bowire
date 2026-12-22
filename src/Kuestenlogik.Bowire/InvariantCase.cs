// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// #355: lower-casing where a format demands it: NuGet's flat-container ids,
/// OpenAPI verbs and type tags, AWS Sig v4 header names, AsyncAPI binding
/// keys, lowercase file slugs. CA1308 rightly flags
/// <see cref="string.ToLowerInvariant()"/> where it normalises text for a
/// comparison (compare with <see cref="StringComparison.OrdinalIgnoreCase"/>
/// instead); this helper says the lower case is the output itself. Same
/// result as <see cref="string.ToLowerInvariant()"/>.
/// </summary>
internal static class InvariantCase
{
    /// <summary>The invariant culture's lower case of <paramref name="value"/>.</summary>
    public static string Lower(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return string.Create(value.Length, value, static (span, v) => v.AsSpan().ToLowerInvariant(span));
    }
}
