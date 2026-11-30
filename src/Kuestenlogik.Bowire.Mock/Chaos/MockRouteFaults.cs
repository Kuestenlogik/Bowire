// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Mocking;

namespace Kuestenlogik.Bowire.Mock.Chaos;

/// <summary>
/// #1101: the latency and faults a mock configuration gives single routes,
/// compiled into fault rules. A step is named by service and method, as
/// field overrides name it; a CRUD route by its path. The first entry that
/// covers a request applies; it wins over the mock-wide fault rules.
/// </summary>
public sealed class MockRouteFaults
{
    private sealed record Entry(string? Service, string? Method, string? CrudRoute, string? HttpMethod, FaultRule Rule);

    private readonly IReadOnlyList<Entry> _entries;

    private MockRouteFaults(IReadOnlyList<Entry> entries) => _entries = entries;

    /// <summary>No route carries a fault.</summary>
    public static MockRouteFaults None { get; } = new([]);

    /// <summary>Whether any route carries a fault.</summary>
    public bool Any => _entries.Count > 0;

    /// <summary>
    /// Compile a configuration's <see cref="MockConfiguration.RouteFaults"/>.
    /// <paramref name="crudRoutes"/> are the paths of its CRUD routes, which a
    /// <c>crudRoute</c> entry must name. Throws <see cref="ArgumentException"/>
    /// naming the entry that does not add up.
    /// </summary>
    public static MockRouteFaults Compile(IList<MockRouteFault> faults, IReadOnlyCollection<string> crudRoutes)
    {
        ArgumentNullException.ThrowIfNull(faults);
        ArgumentNullException.ThrowIfNull(crudRoutes);
        if (faults.Count == 0) return None;
        var entries = new List<Entry>(faults.Count);
        for (var i = 0; i < faults.Count; i++)
        {
            var where = $"routeFaults[{i}]";
            var f = faults[i] ?? throw new ArgumentException($"{where} is null.");
            string? crud = null;
            if (!string.IsNullOrWhiteSpace(f.CrudRoute))
            {
                if (!string.IsNullOrEmpty(f.Service) || !string.IsNullOrEmpty(f.Method))
                    throw new ArgumentException($"{where} names a CRUD route and a step; keep one.");
                crud = NormalisePath(f.CrudRoute);
                if (!crudRoutes.Contains(crud, StringComparer.Ordinal))
                    throw new ArgumentException($"{where} names no CRUD route '{f.CrudRoute}'.");
            }
            else if (string.IsNullOrEmpty(f.Service) && string.IsNullOrEmpty(f.Method))
            {
                throw new ArgumentException($"{where} names no route; give service and method, or crudRoute.");
            }
            entries.Add(new Entry(f.Service, f.Method, crud, string.IsNullOrWhiteSpace(f.HttpMethod) ? null : f.HttpMethod.Trim(), ToRule(f, where)));
        }
        return new MockRouteFaults(entries);
    }

    /// <summary>The fault of the step with this service and method, for a request with <paramref name="httpMethod"/>; null when none covers it.</summary>
    public FaultRule? ForStep(string? service, string? method, string httpMethod) =>
        _entries.FirstOrDefault(e => e.CrudRoute is null
            && WildcardEquals(e.Service, service) && WildcardEquals(e.Method, method)
            && VerbMatches(e.HttpMethod, httpMethod))?.Rule;

    /// <summary>The fault of the CRUD route with this path, for a request with <paramref name="httpMethod"/>; null when none covers it.</summary>
    public FaultRule? ForCrudRoute(string route, string httpMethod) =>
        _entries.FirstOrDefault(e => string.Equals(e.CrudRoute, route, StringComparison.Ordinal)
            && VerbMatches(e.HttpMethod, httpMethod))?.Rule;

    private static FaultRule ToRule(MockRouteFault f, string where)
    {
        var kind = FaultKind.LatencyOnly;
        if (!string.IsNullOrWhiteSpace(f.Kind))
        {
            kind = f.Kind.Trim().ToUpperInvariant() switch
            {
                "LATENCY-ONLY" => FaultKind.LatencyOnly,
                "ERROR" => FaultKind.Error,
                "PARTIAL-RESPONSE" => FaultKind.PartialResponse,
                "CONNECTION-DROP" => FaultKind.ConnectionDrop,
                "MALFORMED-RESPONSE" => FaultKind.MalformedResponse,
                _ => throw new ArgumentException(
                    $"{where}.kind '{f.Kind}' unknown (latency-only | error | partial-response | connection-drop | malformed-response)."),
            };
        }
        var rule = new FaultRule
        {
            Kind = kind,
            Rate = f.Rate ?? 1.0,
            ErrorStatusCode = f.ErrorStatusCode ?? 503,
            PartialBytes = f.PartialBytes ?? 1024,
            PartialFrames = f.PartialFrames ?? 0,
            Latency = f.Latency is { } l
                ? new FaultLatency
                {
                    Distribution = Distribution(l.Distribution),
                    ValueMs = l.ValueMs ?? 0,
                    MinMs = l.MinMs ?? 0,
                    MaxMs = l.MaxMs ?? 0,
                    MeanMs = l.MeanMs ?? 0,
                    StdDevMs = l.StdDevMs ?? 0,
                }
                : null,
        };
        try
        {
            rule.Validate(where);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException(ex.Message.Replace("mock-faults: ", "", StringComparison.Ordinal), ex);
        }
        return rule;
    }

    private static readonly string[] Distributions = ["fixed", "uniform", "normal", "exponential"];

    // The distribution names a fault rule knows, in any case; an unknown one
    // is passed on for the rule's check to name.
    private static string Distribution(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "fixed";
        var trimmed = name.Trim();
        return Distributions.FirstOrDefault(d => string.Equals(d, trimmed, StringComparison.OrdinalIgnoreCase)) ?? trimmed;
    }

    internal static string NormalisePath(string? path)
    {
        var p = (path ?? "").Trim();
        if (!p.StartsWith('/')) p = "/" + p;
        return p.Length > 1 ? p.TrimEnd('/') : p;
    }

    private static bool VerbMatches(string? wanted, string actual) =>
        wanted is null || string.Equals(wanted, actual, StringComparison.OrdinalIgnoreCase);

    // Null / empty / "*" is a wildcard; otherwise a case-insensitive equal, as field overrides match.
    private static bool WildcardEquals(string? wanted, string? actual) =>
        string.IsNullOrEmpty(wanted) || wanted == "*"
        || string.Equals(wanted, actual, StringComparison.OrdinalIgnoreCase);
}
