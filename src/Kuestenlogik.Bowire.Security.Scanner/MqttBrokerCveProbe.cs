// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.Security.Scanner;

/// <summary>
/// #1122 — where a broker product publishes its version, and how to read it:
/// a topic (MQTT filter syntax, <c>+</c> allowed) and a pattern whose
/// <c>version</c> group is the version. <see cref="Product"/> is the name the
/// CVE database knows the product by.
/// </summary>
internal sealed record MqttBrokerVersionSource
{
    /// <summary>The configuration section the sources live in, one child per product.</summary>
    public const string Section = "Bowire:Security:BrokerVersions";

    /// <summary>Product name matched against <see cref="CveEntry.Product"/>.</summary>
    public string Product { get; init; } = "";

    /// <summary>The topic the broker publishes its version on.</summary>
    public string Topic { get; init; } = "";

    /// <summary>A regular expression with a named group <c>version</c>, matched against the payload.</summary>
    public string Pattern { get; init; } = "";

    /// <summary>
    /// The built-in sources: Eclipse Mosquitto publishes
    /// <c>mosquitto version 2.1.2</c> on <c>$SYS/broker/version</c>, retained.
    /// </summary>
    public static IReadOnlyList<MqttBrokerVersionSource> Defaults { get; } =
    [
        new() { Product = "Mosquitto", Topic = "$SYS/broker/version", Pattern = @"^\s*mosquitto version (?<version>\d+(?:\.\d+)*)" },
    ];

    /// <summary>
    /// The built-in sources with those configured under <see cref="Section"/>
    /// (<c>Bowire:Security:BrokerVersions:&lt;name&gt;:Product|Topic|Pattern</c>)
    /// added; a configured entry replaces a built-in one for the same product.
    /// An entry missing its topic or pattern is left out.
    /// </summary>
    public static IReadOnlyList<MqttBrokerVersionSource> From(IConfiguration? configuration)
    {
        var sources = Defaults.ToDictionary(s => s.Product, StringComparer.OrdinalIgnoreCase);
        if (configuration is not null)
        {
            foreach (var child in configuration.GetSection(Section).GetChildren())
            {
                var source = new MqttBrokerVersionSource
                {
                    Product = string.IsNullOrWhiteSpace(child["Product"]) ? child.Key : child["Product"]!,
                    Topic = child["Topic"] ?? "",
                    Pattern = child["Pattern"] ?? "",
                };
                if (string.IsNullOrWhiteSpace(source.Topic) || string.IsNullOrWhiteSpace(source.Pattern)) continue;
                sources[source.Product] = source;
            }
        }
        return [.. sources.Values];
    }
}

/// <summary>
/// #1122 — passive CVE lookup for an MQTT broker. The broker's
/// <c>Server</c>-banner equivalent is its <c>$SYS</c> version topic: the probe
/// subscribes to it (no publish), reads the first message within the wait, and
/// matches product and version against the same <see cref="CveDatabase"/> the
/// HTTP banner lookup (<see cref="ServerCveProbe"/>) uses.
/// <para>
/// A version in an affected range says the build is affected, not that the
/// affected feature (a listener type, a plugin) is switched on, and the
/// finding says so. No version within the wait (<c>$SYS</c> disabled, or
/// closed by ACL) is inconclusive, never clean.
/// </para>
/// </summary>
internal static class MqttBrokerCveProbe
{
    private static readonly string[] s_brokerSchemes = ["mqtt", "mqtts", "tcp", "ssl"];
    private static readonly TimeSpan s_patternTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>Whether <paramref name="target"/> addresses an MQTT broker.</summary>
    public static bool IsBroker(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        var i = target.IndexOf("://", StringComparison.Ordinal);
        return i > 0 && s_brokerSchemes.Contains(target[..i], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Read the broker's version from each of <paramref name="sources"/> in
    /// turn, waiting up to <paramref name="wait"/> on each, and report the CVEs
    /// <paramref name="db"/> holds for the first version found.
    /// </summary>
    public static async Task<IReadOnlyList<ScanFinding>> RunAsync(
        string target, IBowireProtocol mqtt, IReadOnlyList<MqttBrokerVersionSource> sources, CveDatabase db,
        TimeSpan wait, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mqtt);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(db);
        if (!IsBroker(target)) return [];

        var tried = new List<string>();
        foreach (var source in sources)
        {
            Regex pattern;
            try
            {
                pattern = new Regex(source.Pattern, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, s_patternTimeout);
            }
            catch (ArgumentException ex)
            {
                return [Marker(ScanFindingStatus.Error, "BWR-CVE-MQTT-ERROR", "Broker CVE lookup could not run",
                    $"The version pattern for {source.Product} is not a regular expression: {ex.Message}")];
            }

            tried.Add(source.Topic);
            string? version;
            try
            {
                version = await ReadVersionAsync(target, mqtt, source.Topic, pattern, wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return [Marker(ScanFindingStatus.Skipped, "BWR-CVE-MQTT-INCONCLUSIVE", "Broker CVE lookup inconclusive",
                    $"Subscribing to {source.Topic} failed ({ex.GetType().Name}) — the broker refused the connection or the subscription; its version was not read.")];
            }
            if (version is null) continue;

            var matches = db.Match(source.Product, version);
            if (matches.Count == 0)
            {
                return [Marker(ScanFindingStatus.Safe, "BWR-CVE-MQTT-CLEAN", "No known CVEs for the broker version",
                    $"{source.Product} {version} (from {source.Topic}) matched no CVE in the database ({db.Count} record(s)).")];
            }
            return [.. matches.Select(cve => Vulnerable(source, version, cve))];
        }

        return [Marker(ScanFindingStatus.Skipped, "BWR-CVE-MQTT-INCONCLUSIVE", "Broker CVE lookup inconclusive",
            $"No version arrived on {string.Join(", ", tried)} within {wait.TotalSeconds:0.#}s — $SYS is disabled or closed by ACL, or the broker is not one of the configured products ({MqttBrokerVersionSource.Section}). Not a clean result.")];
    }

    private static async Task<string?> ReadVersionAsync(
        string target, IBowireProtocol mqtt, string topic, Regex pattern, TimeSpan wait, CancellationToken ct)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(wait);
        try
        {
            await foreach (var frame in mqtt.InvokeStreamAsync(
                target, service: "", method: topic, [], showInternalServices: false, metadata: null, window.Token)
                .ConfigureAwait(false))
            {
                if (Payload(frame) is not { } payload) continue;
                try
                {
                    var match = pattern.Match(payload);
                    if (match.Success && match.Groups["version"] is { Success: true } group && group.Value.Length > 0)
                        return group.Value;
                }
                catch (RegexMatchTimeoutException)
                {
                    // A pattern that cannot decide within its budget reads nothing here.
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The wait ended without a version.
        }
        return null;
    }

    /// <summary>The payload of a stream frame (<c>{"topic":…,"payload":…}</c>), or the frame itself when it is not one.</summary>
    internal static string? Payload(string frame)
    {
        try
        {
            using var doc = JsonDocument.Parse(frame);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString()
                : frame;
        }
        catch (JsonException)
        {
            return frame;
        }
    }

    private static ScanFinding Vulnerable(MqttBrokerVersionSource source, string version, CveEntry cve) => new()
    {
        Template = SyntheticTemplate.Build(
            id: "BWR-CVE-" + cve.Cve,
            name: $"{source.Product} {version} — {cve.Cve}",
            cwe: "CWE-1395", // Dependency on a vulnerable third-party component
            owaspApi: "API8-2023-SECMISCONF",
            severity: cve.Severity,
            cvss: cve.Cvss,
            remediation: (cve.Fixed is null
                    ? $"Upgrade {source.Product} to a patched release."
                    : $"Upgrade {source.Product} to {cve.Fixed} or later.")
                + (cve.Reference is null ? "" : " See " + cve.Reference)),
        Status = ScanFindingStatus.Vulnerable,
        Detail = $"{source.Product} {version} (read from {source.Topic}) is in the range affected by {cve.Cve}"
            + (cve.Title is null ? "" : $" — {cve.Title}")
            + (cve.Fixed is null ? "." : $"; fixed in {cve.Fixed}.")
            + " The version shows the build is affected; it does not show that the affected feature (a listener type, a plugin) is enabled on this broker. Check its configuration.",
    };

    private static ScanFinding Marker(ScanFindingStatus status, string id, string name, string detail) => new()
    {
        Template = SyntheticTemplate.Build(id, name, cwe: null, owaspApi: "API8-2023-SECMISCONF", severity: "info", cvss: null,
            remediation: "Diagnostic marker for the MQTT broker CVE lookup."),
        Status = status,
        Detail = detail,
    };
}
