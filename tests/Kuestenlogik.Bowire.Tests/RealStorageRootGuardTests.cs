// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// The unit suite's guard on the real storage root (#1181), made to fire
/// against a temp directory standing in for it.
/// </summary>
/// <remarks>
/// A guard nobody has seen fire is one nobody should trust, and the failures
/// it watches for are silent. The root is passed in rather than redirected
/// through <c>BOWIRE_DATA_DIR</c>, which is process-global and would move
/// every other test's storage while these run.
/// </remarks>
public sealed class RealStorageRootGuardTests : IDisposable
{
    private readonly string _parent = Path.Combine(
        Path.GetTempPath(), "bowire-rootguard-" + Guid.NewGuid().ToString("N"));

    private string Root => Path.Combine(_parent, ".bowire");

    private string Plugins => Path.Combine(Root, "plugins");

    public RealStorageRootGuardTests() => Directory.CreateDirectory(_parent);

    public void Dispose()
    {
        try { Directory.Delete(_parent, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void AssertFires(RealStorageRootGuard.State before, string expected)
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => RealStorageRootGuard.AssertUnchanged(before, RealStorageRootGuard.State.Take(Root)));
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_Untouched_Root_Passes()
    {
        Directory.CreateDirectory(Path.Combine(Plugins, "Some.Plugin"));
        var before = RealStorageRootGuard.State.Take(Root);

        // Files elsewhere in the root are a running host's business, not this guard's.
        File.WriteAllText(Path.Combine(Root, "environments.json"), "{}");

        RealStorageRootGuard.AssertUnchanged(before, RealStorageRootGuard.State.Take(Root));
    }

    [Fact]
    public void A_Root_That_Appeared_Is_Reported()
    {
        // What the CI runner showed: no ~/.bowire before the run, one after.
        var before = RealStorageRootGuard.State.Take(Root);
        Directory.CreateDirectory(Root);

        AssertFires(before, "absent");
    }

    [Fact]
    public void A_Plugin_Directory_That_Appeared_Is_Reported()
    {
        Directory.CreateDirectory(Root);
        var before = RealStorageRootGuard.State.Take(Root);
        Directory.CreateDirectory(Plugins);

        AssertFires(before, "no plugins directory");
    }

    [Fact]
    public void An_Entry_Created_And_Removed_Under_Plugins_Is_Reported()
    {
        // What the 2.14 gate showed: nothing left behind, only the plugin
        // directory's write time moved.
        Directory.CreateDirectory(Plugins);
        Directory.SetLastWriteTimeUtc(Plugins, DateTime.UtcNow.AddMinutes(-5));
        var before = RealStorageRootGuard.State.Take(Root);

        var entry = Path.Combine(Plugins, "Stray.Plugin");
        Directory.CreateDirectory(entry);
        Directory.Delete(entry);

        AssertFires(before, "plugins written");
    }
}
