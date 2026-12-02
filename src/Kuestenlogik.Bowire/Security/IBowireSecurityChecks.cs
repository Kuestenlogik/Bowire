// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Security;

/// <summary>
/// Optional companion interface to <see cref="IBowireProtocol"/>: a protocol
/// plugin that knows its protocol's own exposures contributes checks for them
/// to the OWASP scan (#1119).
/// </summary>
/// <remarks>
/// <para>
/// <c>bowire scan</c> and the workbench's OWASP scan call
/// <see cref="RunSecurityChecksAsync"/> on every loaded plugin that implements
/// it, next to the built-in protocol probes, bounded by the same timeout. Each
/// result becomes a finding under the OWASP API Top 10 entry it names, in the
/// same coverage table, report and SARIF as the built-in ones. A plugin that
/// throws or runs out of time gives one error finding; the scan goes on.
/// </para>
/// <para>
/// In the workbench the checks run on the host's own plugin instance, so an
/// embedded plugin can look at its host (its configuration, what it allows);
/// from the CLI they run on a fresh instance against the target URL.
/// </para>
/// <para>
/// A check reports what it observed. It sends nothing into the system that
/// changes it: the scan's passive tier makes that promise for every check in it.
/// </para>
/// </remarks>
public interface IBowireSecurityChecks
{
    /// <summary>
    /// Run this plugin's checks against <see cref="BowireSecurityCheckContext.Target"/>.
    /// Answer nothing when the target is not this plugin's protocol; answer a
    /// <see cref="BowireSecurityCheckStatus.Safe"/> result for a check that ran
    /// and found nothing, so the coverage table shows the entry as assessed.
    /// </summary>
    Task<IReadOnlyList<BowireSecurityCheckResult>> RunSecurityChecksAsync(BowireSecurityCheckContext context, CancellationToken ct);
}

/// <summary>What a scan hands a plugin's security checks.</summary>
/// <param name="Target">The scan's target URL.</param>
public sealed record BowireSecurityCheckContext(string Target)
{
    /// <summary>The scan's <c>--auth-header</c> values, as <c>Key: Value</c>.</summary>
    public IReadOnlyList<string> AuthHeaders { get; init; } = [];

    /// <summary>Plugin configuration for this scan (<c>--schema</c> and the like), as the plugin's metadata bag carries it.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>What one check found.</summary>
public enum BowireSecurityCheckStatus
{
    /// <summary>The check found the exposure.</summary>
    Vulnerable,

    /// <summary>The check ran and found nothing.</summary>
    Safe,

    /// <summary>The check could not run (missing input, not applicable); counts as not assessed.</summary>
    Skipped,
}

/// <summary>One check's result.</summary>
/// <param name="Id">The check's id, unique within the plugin (<c>REMOTING-NO-TLS</c>); the finding's id is built from the plugin's id and this.</param>
/// <param name="Title">What the check looks for, as one line.</param>
/// <param name="OwaspApi">The OWASP API Security Top 10 (2023) entry it rolls up to: <c>API1:2023</c> … <c>API10:2023</c>.</param>
/// <param name="Status">What it found.</param>
/// <param name="Detail">What was observed, for this target.</param>
public sealed record BowireSecurityCheckResult(
    string Id,
    string Title,
    string OwaspApi,
    BowireSecurityCheckStatus Status,
    string Detail)
{
    /// <summary><c>info</c>, <c>low</c>, <c>medium</c>, <c>high</c> or <c>critical</c>; default <c>medium</c>.</summary>
    public string Severity { get; init; } = "medium";

    /// <summary>What to change, naming the setting.</summary>
    public string? Remediation { get; init; }

    /// <summary>The CWE it is an instance of (<c>CWE-319</c>), when one fits.</summary>
    public string? Cwe { get; init; }
}
