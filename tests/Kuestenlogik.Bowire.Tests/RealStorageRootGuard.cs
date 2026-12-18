// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Projects;

[assembly: AssemblyFixture(typeof(Kuestenlogik.Bowire.Tests.RealStorageRootGuard))]

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// #1181 — the unit suite as a whole leaves the real storage root and its
/// plugin directory as it found them.
/// </summary>
/// <remarks>
/// <para>
/// The integration suite checks the whole of <c>~/.bowire</c> around each
/// class that opens a temp root (<c>TempUserRoot</c>, #734). That check looks
/// at the filesystem, so it also sees what <em>other</em> test processes do
/// there: in a <c>dotnet test --solution</c> run this suite runs beside it,
/// and on CI it was this suite that created <c>~/.bowire</c>
/// (<c>BowireCatalogueOverrideStore.ResolvePath</c> made the directory as a
/// side effect) and an entry under <c>~/.bowire/plugins</c>, failing whichever
/// integration test happened to be looking.
/// </para>
/// <para>
/// So the culprit's own suite has to catch it. An assembly fixture is built
/// before the first test and disposed after the last, and a failure in its
/// disposal fails the run. It looks only at the two things that went wrong —
/// whether the root exists, and the plugin directory and its entries — rather
/// than every file: a whole-tree snapshot held for the length of a run would
/// fail whenever a Bowire host the developer has open writes its own state.
/// </para>
/// </remarks>
internal sealed class RealStorageRootGuard : IDisposable
{
    private readonly State _before = State.Take();

    public void Dispose() => AssertUnchanged(_before, State.Take());

    internal static void AssertUnchanged(State before, State after)
    {
        if (after == before) return;

        throw new InvalidOperationException(
            "A test in this suite changed the real storage root or its plugin directory instead of a temp one. "
            + $"Before: {before}. After: {after}. "
            + "Point it at a temp root (BowireUserContext.Enter, an explicit plugin directory) and keep path "
            + "resolution free of side effects.");
    }

    internal sealed record State(string Root, bool RootExists, DateTime? PluginsWrittenUtc, string Plugins)
    {
        public static State Take() => Take(RealRoot());

        public static State Take(string root)
        {
            var plugins = Path.Combine(root, "plugins");
            try
            {
                if (!Directory.Exists(plugins)) return new(root, Directory.Exists(root), null, "");
                var entries = Directory.EnumerateFileSystemEntries(plugins)
                    .Select(Path.GetFileName)
                    .Order(StringComparer.Ordinal);
                return new(root, true, Directory.GetLastWriteTimeUtc(plugins), string.Join(", ", entries));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An unreadable profile cannot be compared; refusing to run
                // the suite over it would be worse.
                return new(root, true, null, "<unreadable>");
            }
        }

        public override string ToString()
            => !RootExists ? $"{Root} absent"
                : PluginsWrittenUtc is null ? $"{Root} present, no plugins directory"
                : $"{Root}/plugins written {PluginsWrittenUtc:O}, entries [{Plugins}]";
    }

    /// <summary>
    /// The real root: <c>BOWIRE_DATA_DIR</c> when a run redirected itself,
    /// else <c>~/.bowire</c>, the same resolution the integration guard uses.
    /// </summary>
    internal static string RealRoot()
        => BowirePathResolver.DataDirOverride()
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".bowire");
}
