// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Text.Json;

namespace Kuestenlogik.Bowire.Workspace.Git;

/// <summary>
/// File-backed <see cref="IBowireEntityStore"/> implementation — one
/// <c>.json</c> per entity under <c>&lt;storageRoot&gt;/&lt;entityKind&gt;/</c>.
///
/// <para>
/// Collections get an additional per-request layout: each entry that
/// looks like an HTTP request (heuristic: <c>requests</c> array on the
/// document) writes a separate <c>&lt;request-id&gt;.req.json</c> sibling
/// under <c>collections/&lt;collection-id&gt;/</c> so OpenAPI-shaped
/// collection diffs show one request per file in PR review — instead of
/// the whole collection's request array exploding on every edit.
/// </para>
///
/// <para>
/// JSON serialisation matches the workbench's bundle store:
/// <see cref="JsonSerializerOptions.WriteIndented"/> on, camelCase
/// preserved (we don't reshape the document — we trust the caller's
/// shape — but the pretty-print pass keeps diffs reviewable).
/// </para>
///
/// <para>
/// The store is robust against missing directories: every write creates
/// the per-kind directory on demand, every read against a missing file
/// returns <c>null</c>, every delete against a missing target is a
/// no-op. That lets the workbench's "save environment" path land
/// without a separate "create the folder skeleton first" round-trip.
/// </para>
/// </summary>
public sealed class FileEntityStore : IBowireEntityStore
{
    /// <summary>
    /// The canonical per-entity buckets the workbench routes through.
    /// Locked down here so a typo in the workbench (e.g. <c>"environment"</c>
    /// singular) fails fast with an <see cref="ArgumentException"/>
    /// rather than silently writing to a fresh folder outside the
    /// committed layout.
    /// </summary>
    internal static readonly IReadOnlySet<string> CanonicalEntityKinds =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "environments",
            "collections",
            "recordings",
            "scripts",
            "flows",
        };

    /// <summary>File-name suffix of an environment's gitignored secrets overlay.</summary>
    private const string SecretsOverlaySuffix = ".secrets.json";

    private static readonly JsonSerializerOptions IndentedJsonOpts = new()
    {
        WriteIndented = true,
    };

    private readonly string _storageRoot;

    /// <summary>
    /// Construct a store rooted at <paramref name="storageRoot"/>.
    /// The path is expected to point at a workspace directory laid out
    /// by <c>bowire workspace init</c> (or migrated via
    /// <see cref="BowireGitWorkspaceMigrator"/>). The directory is created
    /// lazily on first write — passing a path that doesn't exist yet is
    /// fine.
    /// </summary>
    public FileEntityStore(string storageRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageRoot);
        _storageRoot = Path.GetFullPath(storageRoot);
    }

    /// <summary>
    /// The on-disk root this store reads + writes through. Exposed so
    /// the migrator can target the same path the workbench will read
    /// from, without re-deriving it from configuration.
    /// </summary>
    public string StorageRoot => _storageRoot;

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListAsync(string entityKind, CancellationToken ct = default)
    {
        ValidateEntityKind(entityKind);
        // SafePath blocks the cs/path-combine footgun (entityKind is
        // locked to the canonical bucket set above, but routing through
        // SafePath keeps the rule satisfied + the containment check
        // catches a future bucket-list typo that introduces an
        // absolute path).
        var dir = SafePath.Combine(_storageRoot, entityKind);
        if (!Directory.Exists(dir))
        {
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        }

        // For collections, ids are either:
        //   - a top-level <id>.json file (collection-only, no requests), OR
        //   - a <id>/ subdirectory containing <id>.json + N <reqId>.req.json
        // For every other kind, ids are <id>.json directly under the bucket.
        var ids = new List<string>();
        if (string.Equals(entityKind, "collections", StringComparison.Ordinal))
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
            {
                // .req.json siblings live inside a subdir, never at the top
                // level, so any .json here is a single-file collection.
                ids.Add(Path.GetFileNameWithoutExtension(file));
            }
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                ids.Add(Path.GetFileName(sub));
            }
        }
        else
        {
            var isEnvironments = string.Equals(entityKind, "environments", StringComparison.Ordinal);
            foreach (var file in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
            {
                // #837 — <id>.secrets.json is the gitignored overlay that
                // LoadAsync merges into <id>, not an environment of its
                // own; listing it would offer the raw secrets as one.
                if (isEnvironments && file.EndsWith(SecretsOverlaySuffix, StringComparison.Ordinal))
                {
                    continue;
                }
                ids.Add(Path.GetFileNameWithoutExtension(file));
            }
        }

        // Deduplicate (a collection-and-requests pair can show up as both
        // a <id>/<id>.json AND a folder named <id>) and stabilise order.
        return Task.FromResult<IReadOnlyList<string>>(
            ids.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList());
    }

    /// <inheritdoc />
    public Task<string?> LoadAsync(string entityKind, string id, CancellationToken ct = default)
        => LoadAsync(entityKind, id, includeSecrets: true, ct);

    /// <summary>
    /// Load an entity exactly as committed: an environment comes back
    /// without its gitignored <c>&lt;id&gt;.secrets.json</c> overlay. Use
    /// this for anything that leaves the machine, such as an export
    /// bundle, so the secret values stay where <c>.gitignore</c> keeps them.
    /// </summary>
    /// <returns>The committed document, or null when the entity doesn't exist.</returns>
    public Task<string?> LoadCommittedAsync(string entityKind, string id, CancellationToken ct = default)
        => LoadAsync(entityKind, id, includeSecrets: false, ct);

    private async Task<string?> LoadAsync(string entityKind, string id, bool includeSecrets, CancellationToken ct)
    {
        ValidateEntityKind(entityKind);
        ValidateEntityId(id);

        var path = ResolveEntityPath(entityKind, id);
        if (!File.Exists(path))
        {
            return null;
        }
        var baseJson = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);

        // #151 Phase 2.5 — secret-overlay merge for environments. A
        // sibling <id>.secrets.json (gitignored at workspace init)
        // layers on top so {{API_KEY}} resolves from either file
        // without forcing the operator to inline secrets into the
        // reviewable env file. Non-env entity kinds skip the
        // overlay — only environments carry the convention today.
        if (includeSecrets && string.Equals(entityKind, "environments", StringComparison.Ordinal))
        {
            var secretsPath = Path.Combine(Path.GetDirectoryName(path)!, id + SecretsOverlaySuffix);
            if (File.Exists(secretsPath))
            {
                var overlayJson = await File.ReadAllTextAsync(secretsPath, ct).ConfigureAwait(false);
                try
                {
                    return SecretOverlayMerger.Merge(baseJson, overlayJson);
                }
                catch (System.Text.Json.JsonException)
                {
                    // Malformed overlay — return the base verbatim so a
                    // hand-edited secrets file doesn't brick the whole
                    // workspace. The CLI's validate path surfaces the
                    // parse error separately.
                    return baseJson;
                }
            }
        }
        return baseJson;
    }

    /// <inheritdoc />
    public async Task SaveAsync(string entityKind, string id, string json, CancellationToken ct = default)
    {
        ValidateEntityKind(entityKind);
        ValidateEntityId(id);
        ArgumentNullException.ThrowIfNull(json);

        // Re-serialise through JsonDocument so the on-disk format always
        // matches the bundle store's indented camelCase shape, regardless
        // of how minified the caller's input was. Rejects garbage early
        // (JsonException) instead of silently writing it.
        using var doc = JsonDocument.Parse(json);
        var pretty = JsonSerializer.Serialize(doc.RootElement, IndentedJsonOpts);

        var path = ResolveEntityPath(entityKind, id);
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);

        // #151 Phase 2.5 — workspace lockfile. Two layers:
        //
        // 1. In-process: same-root concurrent SaveAsync calls would
        //    race on FileMode.CreateNew of the lockfile and the
        //    second-onwards would surface LockHeldException at OUR own
        //    pid. Serialise via a per-root SemaphoreSlim so a
        //    well-behaved process's workbench + background save can
        //    cooperate without bouncing off each other.
        //
        // 2. Cross-process: WorkspaceLock.AcquireAsync writes the
        //    .bowire.lock so a second process (workbench + 'bowire
        //    run' in the same workspace) sees the holder + surfaces
        //    a friendly LockHeldException up the stack.
        var mutex = s_inProcessMutexes.GetOrAdd(
            Path.GetFullPath(_storageRoot),
            _ => new SemaphoreSlim(1, 1));
        await mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var _ = await WorkspaceLock.AcquireAsync(_storageRoot, "FileEntityStore", ct).ConfigureAwait(false);
            await SaveInternalAsync(entityKind, id, json, doc, pretty, path, ct).ConfigureAwait(false);
        }
        finally
        {
            mutex.Release();
        }
    }

    // Per-process, per-root serialisation gate. Keyed by the
    // normalised storageRoot path so multiple FileEntityStore
    // instances pointing at the same disk folder share one
    // semaphore. The map is process-scoped — across processes the
    // .bowire.lock file is the source of truth.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_inProcessMutexes = new(StringComparer.OrdinalIgnoreCase);

    private async Task SaveInternalAsync(string entityKind, string id, string json, JsonDocument doc, string pretty, string path, CancellationToken ct)
    {
        _ = json;

        // Collections: write the canonical document AND fan out each
        // request into its own .req.json sibling so PR review sees one
        // request per file. The container <id>.json keeps the request
        // ids in order + carries collection-level metadata (name,
        // description, &c).
        if (string.Equals(entityKind, "collections", StringComparison.Ordinal))
        {
            await SaveCollectionAsync(id, doc, pretty, ct).ConfigureAwait(false);
            return;
        }

        await File.WriteAllTextAsync(path, pretty + Environment.NewLine, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task DeleteAsync(string entityKind, string id, CancellationToken ct = default)
    {
        ValidateEntityKind(entityKind);
        ValidateEntityId(id);

        if (string.Equals(entityKind, "collections", StringComparison.Ordinal))
        {
            // Two shapes to clean up: the per-collection subdirectory
            // (with the container + every .req.json sibling) AND, for
            // the no-requests case, a top-level <id>.json at the bucket
            // root.
            var subDir = SafePath.Combine(_storageRoot, entityKind, id);
            if (Directory.Exists(subDir))
            {
                Directory.Delete(subDir, recursive: true);
            }
            var topLevel = SafePath.Combine(_storageRoot, entityKind, id + ".json");
            if (File.Exists(topLevel))
            {
                File.Delete(topLevel);
            }
            return Task.CompletedTask;
        }

        var path = ResolveEntityPath(entityKind, id);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
        return Task.CompletedTask;
    }

    // ----------------------------------------------------------------
    // Collection layout — per-collection subdirectory with the
    // container <id>.json + one .req.json per request entry.
    // ----------------------------------------------------------------

    private async Task SaveCollectionAsync(
        string collectionId, JsonDocument doc, string canonicalPretty, CancellationToken ct)
    {
        var collectionDir = SafePath.Combine(_storageRoot, "collections", collectionId);
        Directory.CreateDirectory(collectionDir);

        // The container always lands as <id>/<id>.json so the workbench
        // can read collection metadata + the request order without
        // walking the subdir. Trailing newline matches the bundle store.
        var containerPath = SafePath.Combine(collectionDir, collectionId + ".json");

        // Wipe any stale .req.json files first — a delete-then-rewrite
        // pass keeps the on-disk view in sync when requests are removed
        // from the collection. #838: a collection id ending in ".req"
        // gives the container itself a .req.json name, so the wipe runs
        // before the container is written and leaves its path alone.
        foreach (var stale in Directory.EnumerateFiles(collectionDir, "*.req.json", SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(stale, containerPath, StringComparison.OrdinalIgnoreCase)) continue;
            File.Delete(stale);
        }

        await File.WriteAllTextAsync(containerPath, canonicalPretty + Environment.NewLine, ct)
            .ConfigureAwait(false);

        if (doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("requests", out var requests)
            && requests.ValueKind == JsonValueKind.Array)
        {
            foreach (var req in requests.EnumerateArray())
            {
                if (req.ValueKind != JsonValueKind.Object) continue;
                if (!req.TryGetProperty("id", out var reqId)) continue;
                if (reqId.ValueKind != JsonValueKind.String) continue;
                var reqIdStr = reqId.GetString();
                if (string.IsNullOrWhiteSpace(reqIdStr)) continue;
                // reqIdStr is sourced from the request body's JSON
                // payload — a hostile client can put '../' or an
                // absolute path here. ValidateEntityId is enforced at
                // the SaveAsync entry point on the collection's id,
                // but request ids inside the document don't pass
                // through that gate. SafePath catches the escape
                // before File.WriteAllText.
                try
                {
                    var reqPath = SafePath.Combine(collectionDir, reqIdStr + ".req.json");
                    // #838 — request "x" in collection "x.req" would land
                    // on the container; the container already carries the
                    // request, so the fan-out file is skipped.
                    if (string.Equals(reqPath, containerPath, StringComparison.OrdinalIgnoreCase)) continue;
                    var reqJson = JsonSerializer.Serialize(req, IndentedJsonOpts);
                    await File.WriteAllTextAsync(reqPath, reqJson + Environment.NewLine, ct)
                        .ConfigureAwait(false);
                }
                catch (ArgumentException)
                {
                    // Skip the per-request fan-out for any request whose
                    // id would escape the collection dir; the canonical
                    // <id>.json container still carries the full
                    // requests array, so no data is lost.
                    continue;
                }
            }
        }
    }

    // ----------------------------------------------------------------
    // Path resolution + validation
    // ----------------------------------------------------------------

    private string ResolveEntityPath(string entityKind, string id)
    {
        if (string.Equals(entityKind, "collections", StringComparison.Ordinal))
        {
            // Prefer the per-collection subdir layout when it exists;
            // fall back to a top-level <id>.json so legacy single-file
            // collections (no requests, just metadata) still round-trip.
            var subDir = SafePath.Combine(_storageRoot, entityKind, id);
            var containerInSubDir = SafePath.Combine(subDir, id + ".json");
            if (Directory.Exists(subDir))
            {
                return containerInSubDir;
            }
            var topLevel = SafePath.Combine(_storageRoot, entityKind, id + ".json");
            if (File.Exists(topLevel))
            {
                return topLevel;
            }
            // Default for fresh writes: the subdir shape. Save() decides
            // whether to fan out requests; the container always lives at
            // <id>/<id>.json so the workbench can treat collections as
            // first-class folders.
            return containerInSubDir;
        }

        return SafePath.Combine(_storageRoot, entityKind, id + ".json");
    }

    internal static void ValidateEntityKind(string entityKind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityKind);
        if (!CanonicalEntityKinds.Contains(entityKind))
        {
            throw new ArgumentException(
                $"Unknown entity kind '{entityKind}'. Expected one of: {string.Join(", ", CanonicalEntityKinds)}.",
                nameof(entityKind));
        }
    }

    internal static void ValidateEntityId(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        // Path-traversal guard — ids land directly in path segments, so
        // anything that could escape the bucket has to be rejected here.
        // Workbench-generated ids are always [a-zA-Z0-9_-]+ so this
        // strict check matches reality.
        foreach (var ch in id)
        {
            if (ch == '/' || ch == '\\' || ch == ':' || ch == '\0')
            {
                throw new ArgumentException(
                    $"Entity id '{id}' contains a path separator. Workbench ids are restricted to safe characters.",
                    nameof(id));
            }
        }
        if (id is "." or "..")
        {
            throw new ArgumentException(
                $"Entity id '{id}' is reserved.", nameof(id));
        }
    }
}
