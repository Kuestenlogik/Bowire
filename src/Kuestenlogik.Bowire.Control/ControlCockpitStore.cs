// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Google.Protobuf;
using Google.Rpc;
using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Endpoints;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// The workspace's cockpits (#1186), one file each under <c>control/cockpits/</c>,
/// and what the panel opens with in <c>control/default.json</c>. Every save
/// increases a cockpit's revision, so two panels editing the same cockpit
/// cannot overwrite each other unseen. Names are unique with case ignored,
/// as the file systems that keep them are.
/// <para>
/// #1191: a name is kept in Unicode normalisation form C and may not hold a
/// compatibility character (the Kelvin sign, a long s, a full-width letter)
/// that a file system's case folding could turn into another name's letter.
/// A file that cannot be read is left out of the list instead of breaking it.
/// Writes take a lock file in the workspace's <c>control/</c> folder, so two
/// Bowire processes on one workspace do not interleave either.
/// </para>
/// </summary>
internal static class ControlCockpitStore
{
    private const string CockpitFolder = "control/cockpits";
    private const string DefaultFile = "control/default.json";
    private const string FilePrefix = "cockpit-";
    private const int MaxNameLength = 64;
    private const string LockFile = "control/.lock";
    private static readonly Lock s_lock = new();
    private static readonly JsonFormatter s_formatter = new(JsonFormatter.Settings.Default.WithIndentation());

    /// <summary>Every cockpit of the workspace, ordered by name with case ignored.</summary>
    public static IReadOnlyList<Cockpit> List(string? workspaceId, string? storageRoot)
    {
        var folder = Folder(workspaceId, storageRoot);
        lock (s_lock)
        {
            return [.. Files(folder).Select(TryRead).OfType<Cockpit>().OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <exception cref="Grpc.Core.RpcException">NOT_FOUND when there is no cockpit of that name.</exception>
    public static Cockpit Get(string? workspaceId, string? storageRoot, string name)
    {
        var folder = Folder(workspaceId, storageRoot);
        lock (s_lock)
        {
            return Find(folder, ValidName(name)) is { } path ? Read(path) : throw NotFound(name);
        }
    }

    /// <exception cref="Grpc.Core.RpcException">INVALID_ARGUMENT for a name that is not one; FAILED_PRECONDITION, reason REVISION_CONFLICT, when <paramref name="expectedRevision"/> is not the stored revision.</exception>
    public static Cockpit Save(string? workspaceId, string? storageRoot, Cockpit cockpit, long expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(cockpit);
        var name = ValidName(cockpit.Name);
        var folder = Folder(workspaceId, storageRoot);
        lock (s_lock)
        {
            using var _ = AcrossProcesses(workspaceId, storageRoot);
            var existing = Find(folder, name);
            var stored = existing is null ? 0 : Read(existing).Revision;
            if (stored != expectedRevision) throw Conflict(name, stored, expectedRevision);

            var next = cockpit.Clone();
            next.Name = name;
            next.Revision = stored + 1;
            Write(existing ?? Path.Combine(folder, FileName(name)), s_formatter.Format(next));
            return next;
        }
    }

    /// <exception cref="Grpc.Core.RpcException">NOT_FOUND, or REVISION_CONFLICT as for <see cref="Save"/>.</exception>
    public static void Delete(string? workspaceId, string? storageRoot, string name, long expectedRevision)
    {
        var valid = ValidName(name);
        var folder = Folder(workspaceId, storageRoot);
        var defaultPath = DefaultPath(workspaceId, storageRoot);
        lock (s_lock)
        {
            using var _ = AcrossProcesses(workspaceId, storageRoot);
            var path = Find(folder, valid) ?? throw NotFound(valid);
            var stored = Read(path);
            if (stored.Revision != expectedRevision) throw Conflict(stored.Name, stored.Revision, expectedRevision);
            File.Delete(path);
            if (string.Equals(ReadDefault(defaultPath).Cockpit, stored.Name, StringComparison.OrdinalIgnoreCase))
                File.Delete(defaultPath);
        }
    }

    public static ControlDefault GetDefault(string? workspaceId, string? storageRoot)
    {
        var path = DefaultPath(workspaceId, storageRoot);
        lock (s_lock)
        {
            return ReadDefault(path);
        }
    }

    /// <exception cref="Grpc.Core.RpcException">INVALID_ARGUMENT when both or a malformed one are named; NOT_FOUND for a cockpit that does not exist.</exception>
    public static ControlDefault SetDefault(string? workspaceId, string? storageRoot, ControlDefault value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Cockpit.Length > 0 && value.Preset.Length > 0)
            throw ControlStatus.InvalidInput("The default is a cockpit or a preset, not both.");
        if (value.Preset.Length > 0 && value.Preset.Split('/') is not [{ Length: > 0 }, { Length: > 0 }])
            throw ControlStatus.InvalidInput($"The preset '{value.Preset}' is not '<plugin>/<preset>'.", ("preset", value.Preset));

        var folder = Folder(workspaceId, storageRoot);
        var path = DefaultPath(workspaceId, storageRoot);
        lock (s_lock)
        {
            using var _ = AcrossProcesses(workspaceId, storageRoot);
            var next = value.Clone();
            if (value.Cockpit.Length > 0)
            {
                var cockpit = Find(folder, ValidName(value.Cockpit)) ?? throw NotFound(value.Cockpit);
                next.Cockpit = Read(cockpit).Name;
            }
            if (next.Cockpit.Length == 0 && next.Preset.Length == 0)
            {
                if (File.Exists(path)) File.Delete(path);
            }
            else
            {
                Write(path, s_formatter.Format(next));
            }
            return next;
        }
    }

    /// <summary>The name trimmed, or INVALID_ARGUMENT when it is not one.</summary>
    internal static string ValidName(string? name)
    {
        var trimmed = (name ?? "").Trim().Normalize(System.Text.NormalizationForm.FormC);
        if (trimmed.Length is 0 or > MaxNameLength
            || !trimmed.All(c => char.IsLetterOrDigit(c) || c is ' ' or '_' or '-')
            || !trimmed.IsNormalized(System.Text.NormalizationForm.FormKC))
        {
            throw ControlStatus.InvalidInput(
                $"'{name}' is not a cockpit name: use 1 to {MaxNameLength} letters, digits, spaces, '_' and '-', without compatibility characters such as the Kelvin sign.",
                ("name", name ?? ""));
        }
        return trimmed;
    }

    // The prefix keeps a name such as "CON" or "NUL" from becoming a device on Windows.
    private static string FileName(string name) => FilePrefix + name + ".json";

    private static IEnumerable<string> Files(string folder)
        => Directory.Exists(folder) ? Directory.EnumerateFiles(folder, FilePrefix + "*.json") : [];

    private static string? Find(string folder, string name)
        => Files(folder).FirstOrDefault(f => string.Equals(Path.GetFileName(f), FileName(name), StringComparison.OrdinalIgnoreCase));

    private static Cockpit Read(string path) => Cockpit.Parser.ParseJson(File.ReadAllText(path));

    /// <summary>#1191: the cockpit in <paramref name="path"/>, or null when the file is not one.</summary>
    private static Cockpit? TryRead(string path)
    {
        try
        {
            return Read(path);
        }
        catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidJsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>How long a write waits for another process's lock before it gives up.</summary>
    internal static TimeSpan LockWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// #1191: the workspace's lock file, held open without sharing for one
    /// write. Another process holding it is waited for, up to <see cref="LockWait"/>.
    /// </summary>
    /// <exception cref="Grpc.Core.RpcException">UNAVAILABLE when the lock stays taken.</exception>
    private static FileStream AcrossProcesses(string? workspaceId, string? storageRoot)
    {
        var path = PathFor(workspaceId, storageRoot, LockFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var deadline = DateTime.UtcNow + LockWait;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }
            catch (IOException)
            {
                throw ControlStatus.Error(Code.Unavailable, "COCKPIT_STORE_BUSY",
                    "Another Bowire process is writing this workspace's cockpits. Try again.");
            }
        }
    }

    private static ControlDefault ReadDefault(string path)
        => File.Exists(path) ? ControlDefault.Parser.ParseJson(File.ReadAllText(path)) : new ControlDefault();

    private static void Write(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, path, overwrite: true);
    }

    private static Grpc.Core.RpcException NotFound(string name)
        => ControlStatus.Error(Code.NotFound, "COCKPIT_NOT_FOUND", $"There is no cockpit '{name}' in this workspace.", ("name", name));

    private static Grpc.Core.RpcException Conflict(string name, long stored, long expected)
        => ControlStatus.Error(Code.FailedPrecondition, "REVISION_CONFLICT",
            stored == 0
                ? $"There is no cockpit '{name}' at revision {expected}; it was deleted meanwhile."
                : expected == 0
                    ? $"A cockpit named '{name}' exists already (revision {stored}). Load it, or pick another name."
                    : $"The cockpit '{name}' was saved meanwhile (revision {stored}, expected {expected}). Load it again.",
            ("name", name), ("revision", stored.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private static string Folder(string? workspaceId, string? storageRoot) => PathFor(workspaceId, storageRoot, CockpitFolder);

    private static string DefaultPath(string? workspaceId, string? storageRoot) => PathFor(workspaceId, storageRoot, DefaultFile);

    private static string PathFor(string? workspaceId, string? storageRoot, string relative)
    {
        var scope = WorkspaceScopeQuery.Validate(workspaceId, storageRoot);
        if (scope.Error is { } error) throw ControlStatus.InvalidInput(error);
        return BowireUserContext.GetWorkspacePath(scope.WorkspaceId ?? "", scope.StorageRoot, relative);
    }
}
