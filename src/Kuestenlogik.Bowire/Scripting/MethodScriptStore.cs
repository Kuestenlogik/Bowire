// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Auth;

namespace Kuestenlogik.Bowire.Scripting;

/// <summary>
/// #1059 — the pre-request and post-response scripts of a workspace's methods,
/// on disk: <c>scripts.json</c> in the workspace's folder (or a git-native
/// workspace's own directory), keyed <c>service::method</c>. The workbench
/// reads and writes it through <c>/api/scripts</c>; <c>bowire call</c> and the
/// MCP tool <c>bowire.invoke</c> read it, so a method runs with its scripts
/// wherever it is called from.
/// </summary>
/// <remarks>
/// They lived in the browser's storage before, which kept them from every
/// call not made in that browser. The shape follows <c>FlowStore</c>: the
/// browser copy is the in-flight cache, the file is the source of truth.
/// </remarks>
public static class MethodScriptStore
{
    private static readonly Lock FileLock = new();
    private const string EmptyEnvelope = """{"scripts":{}}""";

    /// <summary>The key a method's scripts are stored under, as the workbench writes it.</summary>
    public static string KeyOf(string service, string method) => service + "::" + method;

    private static string ResolvePath(string? workspaceId, string? storageRoot) =>
        string.IsNullOrWhiteSpace(workspaceId) && string.IsNullOrWhiteSpace(storageRoot)
            ? BowireUserContext.GetUserPath("scripts.json")
            : BowireUserContext.GetWorkspacePath(workspaceId: workspaceId ?? string.Empty, storageRoot: storageRoot, relativePath: "scripts.json");

    /// <summary>The workspace's document, <c>{"scripts":{…}}</c>; the empty envelope when none was saved or the file is unreadable.</summary>
    public static string Load(string? workspaceId, string? storageRoot = null)
    {
        var path = ResolvePath(workspaceId, storageRoot);
        lock (FileLock)
        {
            try
            {
                if (!File.Exists(path)) return EmptyEnvelope;
                var json = File.ReadAllText(path);
                using var _ = JsonDocument.Parse(json);
                return json;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                return EmptyEnvelope;
            }
        }
    }

    /// <summary>
    /// Persist the workspace's document verbatim. Throws <see cref="JsonException"/>
    /// for JSON that does not parse and <see cref="ArgumentException"/> for one
    /// without a <c>scripts</c> object, writing nothing.
    /// </summary>
    public static void Save(string json, string? workspaceId, string? storageRoot = null)
    {
        if (string.IsNullOrWhiteSpace(json)) throw new ArgumentException("JSON payload required", nameof(json));
        var node = JsonNode.Parse(json);
        if (node?["scripts"] is not JsonObject)
            throw new ArgumentException("The document needs a 'scripts' object, keyed service::method.", nameof(json));

        var path = ResolvePath(workspaceId, storageRoot);
        lock (FileLock)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, json);
        }
    }

    /// <summary>
    /// The scripts of <paramref name="service"/> / <paramref name="method"/> in
    /// the workspace; empty strings for none.
    /// </summary>
    public static (string PreScript, string PostScript) Find(string? workspaceId, string? storageRoot, string service, string method)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(method);
        return FindIn(Load(workspaceId, storageRoot), service, method);
    }

    /// <summary>
    /// The scripts of <paramref name="service"/> / <paramref name="method"/> in
    /// the <c>scripts.json</c> at <paramref name="path"/>; empty strings for
    /// none, a missing file or one that does not parse.
    /// </summary>
    public static (string PreScript, string PostScript) FindInFile(string? path, string service, string method)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(method);
        if (string.IsNullOrEmpty(path)) return ("", "");
        string json;
        lock (FileLock)
        {
            try
            {
                if (!File.Exists(path)) return ("", "");
                json = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ("", "");
            }
        }
        return FindIn(json, service, method);
    }

    private static (string PreScript, string PostScript) FindIn(string json, string service, string method)
    {
        try
        {
            var entry = JsonNode.Parse(json)?["scripts"]?[KeyOf(service, method)];
            return (Text(entry?["preScript"]), Text(entry?["postScript"]));
        }
        catch (JsonException)
        {
            return ("", "");
        }

        static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    }
}
