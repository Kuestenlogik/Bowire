// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1211: whose operate session it is. Two tabs of one user are two sessions
/// with the same owner.
/// </summary>
/// <param name="Subject">The signed-in user's subject, whose storage the session serves; empty on a single-user install.</param>
/// <param name="Name">The display name of the person acting: the administrator while impersonating.</param>
/// <param name="Actor">The administrator's subject while impersonating <paramref name="Subject"/>; otherwise null.</param>
/// <param name="IsAdministrator">Whether the person acting may administer this install.</param>
internal sealed record OperateOwner(string Subject, string Name, string? Actor, bool IsAdministrator)
{
    /// <summary>The owner of a session nobody signed in to: a single-user install, or a test.</summary>
    public static OperateOwner Local { get; } = new("", Environment.UserName, null, false);

    /// <summary>Who the audit says acted: the administrator while impersonating, otherwise the user.</summary>
    public string AuditActor => Actor ?? AuditActingAs;

    /// <summary>On whose behalf: the user, or the local account on a single-user install.</summary>
    public string AuditActingAs => Subject.Length > 0 ? Subject : Name;

    /// <summary>The caller of <paramref name="http"/>, as tenancy and impersonation see them.</summary>
    public static OperateOwner From(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var subject = BowireTenancy.CurrentSubject ?? "";
        var acting = BowireImpersonation.Current;
        var admin = BowireAdminGate.IsAdministrator(http);
        if (subject.Length == 0) return Local with { IsAdministrator = admin };
        var person = acting?.Actor ?? subject;
        var directory = http.RequestServices.GetService<IBowireUserDirectory>() ?? new ClaimsUserDirectory();
        var name = directory.Describe(http.User, person).DisplayName;
        return new OperateOwner(subject, string.IsNullOrWhiteSpace(name) ? person : name, acting?.Actor, admin);
    }
}

/// <summary>
/// #1211: one operate session's lines in the host's audit log: take, refusal,
/// takeover and the end of control, with the target, the cockpit and the reason.
/// A host without an audit log records nothing.
/// </summary>
internal sealed class OperateAudit(BowireAuditLog? log, OperateOwner owner, string serverUrl, IReadOnlyList<string> services, string cockpit)
{
    public void Record(string action, string? reason)
    {
        if (log is null) return;
        var detail = $"target {serverUrl} ({string.Join(", ", services)}); cockpit {(cockpit.Length > 0 ? cockpit : "-")}"
            + (string.IsNullOrEmpty(reason) ? "" : $"; {reason}");
        log.Record(action, owner.AuditActor, owner.AuditActingAs, detail);
    }
}
