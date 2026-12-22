// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Microsoft.AspNetCore.Http;

namespace Kuestenlogik.Bowire.Endpoints;

/// <summary>A validated workspace scope, or the reason it was refused.</summary>
/// <param name="WorkspaceId">Null when the caller named none.</param>
/// <param name="StorageRoot">Null when the caller named none.</param>
/// <param name="Error">Null when the scope is usable.</param>
public readonly record struct BowireWorkspaceScope(string? WorkspaceId, string? StorageRoot, string? Error)
{
    /// <summary>True when the request named something this server will not act on.</summary>
    public bool IsInvalid => Error is not null;
}

/// <summary>
/// The <c>?workspaceId=</c> / <c>?storageRoot=</c> pair every per-workspace
/// endpoint reads, validated once.
/// </summary>
/// <remarks>
/// <para>
/// Both values end up in a file path, and both arrive from a query string —
/// which CodeQL flagged as <c>cs/path-injection</c> and which is simply true:
/// nothing between the browser and <c>Path.Combine</c> was checking them.
/// Six endpoint files read this pair, so the check belongs here rather than
/// six times over, where the seventh would be the one that forgot.
/// </para>
/// <para>
/// The threat is not hypothetical even for a tool bound to loopback. A page
/// in any tab can POST to <c>localhost</c>, and Bowire's own workbench runs
/// scripts from the target APIs it renders. "It only listens locally" bounds
/// who can reach it, not what a request can ask for once it does.
/// </para>
/// <para>
/// Public because the endpoints that read this pair are no longer all in
/// core: a rail package contributing a workspace-scoped route needs the same
/// check, and the alternative — a second copy of it out there — is how a
/// security rule comes to differ from itself.
/// </para>
/// </remarks>
public static class WorkspaceScopeQuery
{

    /// <summary>
    /// Read and validate the pair from a request.
    /// </summary>
    public static BowireWorkspaceScope From(HttpContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var workspaceId = ctx.Request.Query["workspaceId"].ToString();
        var storageRoot = ctx.Request.Query["storageRoot"].ToString();
        return Validate(workspaceId, storageRoot);
    }

    /// <summary>
    /// The rules, separated from <see cref="HttpContext"/> so they can be
    /// exercised directly.
    /// </summary>
    public static BowireWorkspaceScope Validate(string? workspaceId, string? storageRoot)
    {
        var id = string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim();
        var root = string.IsNullOrWhiteSpace(storageRoot) ? null : storageRoot.Trim();

        if (id is not null && !IsSafeSegment(id))
        {
            return new BowireWorkspaceScope(null, null,
                "workspaceId must be a single path segment: letters, digits, dot, dash or underscore.");
        }

        if (root is not null)
        {
            // On a host with tenancy every signed-in user has a slot of their
            // own, and the slot is the whole of the isolation. A storage root
            // is a path on the server that replaces the slot, so a caller who
            // may name one names anyone's: another user's slot is an absolute
            // path without '..' that exists, which is all the checks below ask
            // for. The root is a single-operator feature - a checkout on the
            // operator's own machine - and has no safe meaning here.
            if (Auth.BowireTenancy.CurrentSubject is not null)
            {
                return new BowireWorkspaceScope(null, null,
                    "storageRoot is not available on a host with per-user storage (Bowire:MultiTenant). "
                    + "The workspace is stored in your own slot; clear its storage root.");
            }

            // Absolute, because a relative root resolves against the server's
            // working directory — which is not something the caller can see
            // and not something they meant to write into.
            if (!Path.IsPathRooted(root))
                return new BowireWorkspaceScope(null, null, "storageRoot must be an absolute path.");

            // '..' is refused before normalisation rather than after: a root
            // is a location the operator chose, and one that has to climb out
            // of itself to mean something is not that.
            if (root.Split(['/', '\\']).Any(s => s == ".."))
                return new BowireWorkspaceScope(null, null, "storageRoot must not contain '..'.");

            // A workspace root is a directory the operator already pointed
            // Bowire at. Requiring it to exist is what stops a request from
            // naming somewhere arbitrary and having the server create it —
            // the difference between writing into a folder someone chose and
            // writing into one the request invented.
            if (!Directory.Exists(root))
                return new BowireWorkspaceScope(null, null, "storageRoot does not exist, or is not a directory.");
        }

        return new BowireWorkspaceScope(id, root, null);
    }

    /// <summary>
    /// Whether <paramref name="value"/> is usable as one path segment.
    /// </summary>
    /// <remarks>
    /// An allow-list, not a deny-list. Workspace ids are generated by the
    /// workbench and look like <c>ws-3f2a9c</c>; anything outside that shape
    /// is a request doing something other than naming a workspace, and
    /// enumerating what to forbid would mean keeping up with separators,
    /// alternate encodings and reserved device names on three platforms.
    /// </remarks>
    private static bool IsSafeSegment(string value)
    {
        if (value.Length == 0 || value.Length > 128) return false;
        if (value == "." || value == "..") return false;

        foreach (var c in value)
        {
            var ok = char.IsAsciiLetterOrDigit(c) || c == '.' || c == '-' || c == '_';
            if (!ok) return false;
        }

        return true;
    }
}
