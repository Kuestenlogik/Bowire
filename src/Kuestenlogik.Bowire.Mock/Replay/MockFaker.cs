// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;

namespace Kuestenlogik.Bowire.Mock.Replay;

/// <summary>
/// Dependency-free fake-data generators behind the <c>${faker.*}</c> response
/// tokens (#406). Small built-in word lists — enough for realistic-looking
/// mock payloads without pulling in a faker library. Values come from
/// <see cref="MockRandom.Current"/>: the crypto RNG, or (#1099) the request's
/// seeded sequence, which makes every value reproducible.
/// </summary>
internal static class MockFaker
{
    private static readonly string[] s_first =
        ["Alex", "Sam", "Jordan", "Taylor", "Morgan", "Casey", "Riley", "Jamie", "Robin", "Drew", "Avery", "Quinn"];
    private static readonly string[] s_last =
        ["Smith", "Jones", "Lee", "Brown", "Garcia", "Miller", "Davis", "Nguyen", "Khan", "Rossi", "Kim", "Novak"];
    private static readonly string[] s_cities =
        ["Berlin", "Hamburg", "Munich", "London", "Paris", "Madrid", "Rome", "Vienna", "Zurich", "Oslo"];
    private static readonly string[] s_countries =
        ["Germany", "France", "Spain", "Italy", "Austria", "Norway", "Sweden", "Poland", "Portugal", "Ireland"];
    private static readonly string[] s_streets =
        ["Harbour Street", "Mill Lane", "Station Road", "Church Street", "Park Avenue", "Dyke Road", "Elm Street", "Quay Side", "Market Square", "Lighthouse Way"];
    private static readonly string[] s_companies =
        ["Northwind", "Contoso", "Fabrikam", "Tailspin", "Wingtip", "Litware", "Adventure Works", "Proseware"];
    private static readonly string[] s_companySuffixes = ["Ltd", "GmbH", "Inc", "AG", "Group", "Systems"];

    // A seeded date is counted from here, not from today, so it does not move
    // from one day's CI run to the next.
    private static readonly DateTimeOffset s_seededToday = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] s_words =
        ["lorem", "ipsum", "dolor", "sit", "amet", "consectetur", "adipiscing", "elit", "sed", "tempor", "labore", "magna"];

    /// <summary>
    /// Generate a value for a <c>faker.&lt;spec&gt;</c> token (the part after
    /// <c>faker.</c>). Returns null for an unknown spec so the caller can leave
    /// the placeholder literal (in whichever delimiter it used).
    /// </summary>
    public static string? Generate(string spec)
    {
        var (name, args) = ParseSpec(spec);
        var rng = MockRandom.Current;
        return name switch
        {
            "firstName" => Pick(rng, s_first),
            "lastName" => Pick(rng, s_last),
            "name" or "fullName" => Pick(rng, s_first) + " " + Pick(rng, s_last),
            "email" => Lower(Pick(rng, s_first)) + "." + Lower(Pick(rng, s_last)) + "@example.com",
            "phone" => "+49 " + Number(rng, 30, 990) + " " + Number(rng, 1000000, 10000000),
            "company" => Pick(rng, s_companies) + " " + Pick(rng, s_companySuffixes),
            "street" => Pick(rng, s_streets),
            "streetAddress" => Pick(rng, s_streets) + " " + Number(rng, 1, 200),
            "zip" or "postcode" => Number(rng, 10000, 100000),
            "city" => Pick(rng, s_cities),
            "country" => Pick(rng, s_countries),
            "address" => Pick(rng, s_streets) + " " + Number(rng, 1, 200) + ", " + Number(rng, 10000, 100000) + " " + Pick(rng, s_cities),
            "word" => Pick(rng, s_words),
            "uuid" => rng.NextGuid().ToString(),
            "id" => FakeInt(rng, args.Length > 0 ? args : ["1", "99999"]),
            "bool" => rng.Next(2) == 0 ? "true" : "false",
            "int" => FakeInt(rng, args),
            "lorem" => Lorem(rng, args),
            "date" => Today(rng).AddDays(rng.Next(-365, 366))
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "dateTime" => Today(rng).AddDays(rng.Next(-365, 366)).AddSeconds(rng.Next(0, 86400))
                .ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    private static DateTimeOffset Today(MockRandom rng) =>
        rng.IsSeeded ? s_seededToday : new DateTimeOffset(DateTimeOffset.UtcNow.Date, TimeSpan.Zero);

    private static string Number(MockRandom rng, int minInclusive, int maxExclusive) =>
        rng.Next(minInclusive, maxExclusive).ToString(CultureInfo.InvariantCulture);

    private static string Pick(MockRandom rng, string[] pool) => pool[rng.Next(pool.Length)];

    // Char-wise lower-casing for the email local part (avoids CA1308's flag on
    // string.ToLowerInvariant while keeping the same result).
    private static string Lower(string s) =>
        string.Create(s.Length, s, static (span, src) =>
        {
            for (var i = 0; i < src.Length; i++) span[i] = char.ToLowerInvariant(src[i]);
        });

    private static string FakeInt(MockRandom rng, string[] args)
    {
        var min = args.Length > 0 && int.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lo) ? lo : 0;
        var max = args.Length > 1 && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hi) ? hi : 100;
        if (max < min) (min, max) = (max, min);
        // GetInt32's upper bound is exclusive; +1 makes the range inclusive.
        return rng.Next(min, max == int.MaxValue ? max : max + 1)
            .ToString(CultureInfo.InvariantCulture);
    }

    private static string Lorem(MockRandom rng, string[] args)
    {
        var count = args.Length > 0 && int.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? Math.Clamp(n, 1, 200) : 5;
        var words = new string[count];
        for (var i = 0; i < count; i++) words[i] = Pick(rng, s_words);
        return string.Join(' ', words);
    }

    // "int(1,10)" → ("int", ["1","10"]); "firstName" → ("firstName", []).
    private static (string Name, string[] Args) ParseSpec(string spec)
    {
        var open = spec.IndexOf('(', StringComparison.Ordinal);
        if (open < 0 || !spec.EndsWith(')'))
            return (spec, []);
        var name = spec[..open];
        var inner = spec[(open + 1)..^1];
        var args = inner.Length == 0
            ? []
            : inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (name, args);
    }
}
