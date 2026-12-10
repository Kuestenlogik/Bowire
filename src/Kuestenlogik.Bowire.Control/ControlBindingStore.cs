// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Google.Protobuf;
using Google.Rpc;
using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Endpoints;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// The workspace's control bindings, one document at
/// <c>control/bindings.json</c> with a revision that every save increases, so
/// two panels editing the same workspace cannot overwrite each other unseen.
/// </summary>
internal static class ControlBindingStore
{
    private const string RelativePath = "control/bindings.json";
    private static readonly Lock s_lock = new();
    private static readonly JsonFormatter s_formatter = new(JsonFormatter.Settings.Default.WithIndentation());

    public static BindingDocument Load(string? workspaceId, string? storageRoot)
    {
        var path = PathFor(workspaceId, storageRoot);
        lock (s_lock)
        {
            return Read(path);
        }
    }

    /// <exception cref="Grpc.Core.RpcException">FAILED_PRECONDITION, reason REVISION_CONFLICT, when <paramref name="expectedRevision"/> is not the stored revision.</exception>
    public static BindingDocument Save(string? workspaceId, string? storageRoot, BindingDocument document, long expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(document);
        var path = PathFor(workspaceId, storageRoot);
        lock (s_lock)
        {
            var stored = Read(path);
            if (stored.Revision != expectedRevision)
            {
                throw ControlStatus.Error(Code.FailedPrecondition, "REVISION_CONFLICT",
                    $"The bindings were saved meanwhile (revision {stored.Revision}, expected {expectedRevision}). Load them again.",
                    ("revision", stored.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }

            var next = document.Clone();
            next.Revision = stored.Revision + 1;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, s_formatter.Format(next));
            File.Move(temp, path, overwrite: true);
            return next;
        }
    }

    private static BindingDocument Read(string path)
    {
        if (!File.Exists(path)) return new BindingDocument();
        return BindingDocument.Parser.ParseJson(File.ReadAllText(path));
    }

    private static string PathFor(string? workspaceId, string? storageRoot)
    {
        var scope = WorkspaceScopeQuery.Validate(workspaceId, storageRoot);
        if (scope.Error is { } error) throw ControlStatus.InvalidInput(error);
        return BowireUserContext.GetWorkspacePath(scope.WorkspaceId ?? "", scope.StorageRoot, RelativePath);
    }
}
