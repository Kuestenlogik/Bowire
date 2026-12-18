// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Projects;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Tests.Projects;

/// <summary>
/// #1181 — <see cref="BowireStorageRoot.Apply"/> (which <c>AddBowire()</c>
/// calls) leaves a user store the host set itself alone. Replacing it sent a
/// test's audit line into the developer's real <c>~/.bowire</c>.
/// </summary>
/// <remarks>The host's store is process-wide: these run one at a time and put back what they found.</remarks>
[Collection("CwdSerialised")]
public sealed class BowireStorageRootApplyTests : IDisposable
{
    private readonly string _dir;
    private readonly IBowireUserStore _previous = BowireUserContext.Current;
    private readonly bool _previousExplicit = BowireUserContext.IsExplicit;

    public BowireStorageRootApplyTests()
    {
        _dir = SafePath.Combine(Path.GetTempPath(), "bowire-apply-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_dir, BowireProjectLoader.ConventionDirName));
        File.WriteAllText(
            Path.Combine(_dir, BowireProjectLoader.ConventionDirName, BowireProjectLoader.ConventionFileName),
            """{ "version": 1, "name": "x", "storage": "project" }""");
    }

    public void Dispose()
    {
        if (_previousExplicit) BowireUserContext.Current = _previous;
        else BowireUserContext.ResetForTests(_previous);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
        GC.SuppressFinalize(this);
    }

    private string ProjectStore => Path.Combine(_dir, BowireProjectLoader.ConventionDirName);

    [Fact]
    public void Apply_Keeps_A_Store_The_Host_Set()
    {
        var mine = new DefaultBowireUserStore(Path.Combine(_dir, "mine"));
        BowireUserContext.Current = mine;

        var applied = BowireStorageRoot.Apply(_dir);

        Assert.Same(mine, BowireUserContext.Current);
        Assert.Equal(Path.Combine(_dir, "mine"), applied);
    }

    [Fact]
    public void AddBowire_Keeps_A_Store_The_Host_Set()
    {
        var mine = new DefaultBowireUserStore(Path.Combine(_dir, "mine"));
        BowireUserContext.Current = mine;

        new ServiceCollection().AddBowire();

        Assert.Same(mine, BowireUserContext.Current);
    }

    [Fact]
    public void Apply_Without_A_Host_Store_Resolves_The_Root()
    {
        BowireUserContext.ResetForTests(DefaultBowireUserStore.Instance);
        if (BowirePathResolver.DataDirOverride() is not null)
        {
            Assert.Skip("BOWIRE_DATA_DIR is set and outranks the project manifest.");
        }

        var applied = BowireStorageRoot.Apply(_dir);

        Assert.Equal(ProjectStore, applied);
        Assert.False(BowireUserContext.IsExplicit);
        Assert.Equal(ProjectStore,
            Assert.IsAssignableFrom<IBowireStorageRootProvider>(BowireUserContext.Current).StorageRoot);
    }

    [Fact]
    public void Apply_Keeps_An_Explicit_Store_Without_A_Root_Of_Its_Own()
    {
        var mine = new RootlessStore();
        BowireUserContext.Current = mine;

        var applied = BowireStorageRoot.Apply(_dir);

        Assert.Same(mine, BowireUserContext.Current);
        Assert.Equal(BowireStorageRoot.Resolve(_dir), applied);
    }

    private sealed class RootlessStore : IBowireUserStore
    {
        public string GetUserPath(string filename) => Path.Combine(Path.GetTempPath(), "rootless", filename);
    }
}
