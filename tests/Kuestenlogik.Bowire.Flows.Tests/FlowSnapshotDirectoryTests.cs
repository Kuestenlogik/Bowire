// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Flows.Expectations;

namespace Kuestenlogik.Bowire.Flows.Tests;

/// <summary>
/// A flow id is read off a file, so it becomes exactly one folder inside the
/// snapshot folder, whatever it says.
/// </summary>
public sealed class FlowSnapshotDirectoryTests
{
    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("...")]
    [InlineData("../../etc")]
    [InlineData("..\\..\\windows")]
    [InlineData("a/b")]
    public void A_Flow_Id_Stays_One_Folder_Inside_The_Snapshot_Folder(string flowId)
    {
        var flowPath = Path.Combine(Path.GetTempPath(), "bowire-flow-dir", "suite.flow.json");
        var snapshots = Path.Combine(Path.GetTempPath(), "bowire-flow-dir", FlowSnapshotStore.DirectoryName);

        var dir = Path.GetFullPath(FlowSnapshotStore.DirectoryFor(flowPath, flowId));

        Assert.Equal(Path.GetFullPath(snapshots), Path.GetDirectoryName(dir));
        Assert.NotEqual(".", Path.GetFileName(dir));
        Assert.NotEqual("..", Path.GetFileName(dir));
    }

    [Fact]
    public void An_Ordinary_Flow_Id_Keeps_Its_Name()
    {
        var flowPath = Path.Combine(Path.GetTempPath(), "bowire-flow-dir", "suite.flow.json");
        Assert.Equal("checkout.v2", Path.GetFileName(FlowSnapshotStore.DirectoryFor(flowPath, "checkout.v2")));
    }
}
