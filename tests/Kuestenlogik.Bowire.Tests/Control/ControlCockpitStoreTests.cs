// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Grpc.Core;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Control.V1;

namespace Kuestenlogik.Bowire.Tests.Control;

/// <summary>
/// #1191: the cockpit store's names, a corrupt file in its folder, and its
/// lock across processes. Each test has its own storage root.
/// </summary>
public sealed class ControlCockpitStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bowire-cockpits-").FullName;

    public void Dispose()
    {
        ControlCockpitStore.LockWait = TimeSpan.FromSeconds(10);
        Directory.Delete(_root, recursive: true);
    }

    private Cockpit Save(string name, long expected = 0)
        => ControlCockpitStore.Save(null, _root, new Cockpit { Name = name }, expected);

    private string CockpitFolder => Path.Combine(_root, "control", "cockpits");

    [Theory]
    [InlineData("Ma\u017Fter")]      // long s, folds to 's'
    [InlineData("\uFF24rone")]       // full-width D
    [InlineData("\uFB01re")]         // the ligature fi
    public void AName_WithACompatibilityCharacter_IsRefused(string name)
    {
        var ex = Assert.Throws<RpcException>(() => Save(name));

        Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
    }

    [Fact]
    public void TheKelvinSign_IsTheLetterK_SoItMeetsTheCockpitOfThatName()
    {
        Save("kamera");

        var ex = Assert.Throws<RpcException>(() => Save("\u212Aamera"));   // Kelvin sign: NFC makes it 'K'

        Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);       // "exists already", not a second file
        Assert.Single(Directory.EnumerateFiles(CockpitFolder));
    }

    [Fact]
    public void ANameWithLettersBeyondAscii_IsKept_InComposedForm()
    {
        var decomposed = "Bru\u0308cke";                   // u + combining diaeresis

        var saved = Save(decomposed);

        Assert.Equal("Br\u00FCcke", saved.Name);
        Assert.Equal(1, ControlCockpitStore.Get(null, _root, "Br\u00FCcke").Revision);
        Assert.Equal(1, ControlCockpitStore.Get(null, _root, decomposed).Revision);
    }

    [Fact]
    public void List_LeavesOutAFileThatIsNotACockpit_AndListsTheRest()
    {
        Save("Drone");
        Save("Gimbal");
        File.WriteAllText(Path.Combine(CockpitFolder, "cockpit-Broken.json"), "{ not json");

        var names = ControlCockpitStore.List(null, _root).Select(c => c.Name);

        Assert.Equal(["Drone", "Gimbal"], names);
    }

    [Fact]
    public async Task Save_WaitsWhileAnotherProcessHoldsTheLock()
    {
        Save("Drone");
        var lockPath = Path.Combine(_root, "control", ".lock");
        Task<Cockpit> pending;
        using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            pending = Task.Run(() => Save("Drone", expected: 1), TestContext.Current.CancellationToken);
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.False(pending.IsCompleted);
        }

        var saved = await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(2, saved.Revision);
    }

    [Fact]
    public void Save_WhileTheLockStaysTaken_IsRefusedAsUnavailable_AndWritesNothing()
    {
        ControlCockpitStore.LockWait = TimeSpan.FromMilliseconds(200);
        Directory.CreateDirectory(Path.Combine(_root, "control"));
        using var held = new FileStream(Path.Combine(_root, "control", ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var ex = Assert.Throws<RpcException>(() => Save("Drone"));

        Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
        Assert.False(Directory.Exists(CockpitFolder) && Directory.EnumerateFiles(CockpitFolder).Any());
    }
}
