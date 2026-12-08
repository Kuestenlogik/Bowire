// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Plugins;

namespace Kuestenlogik.Bowire.Protocol.SocketIo.Tests;

/// <summary>
/// #1151: learned events are kept with the workspace, listed after a restart,
/// and can be forgotten.
/// </summary>
public sealed class SocketIoLearnedEventsTests
{
    private const string Harbor = "http://localhost:3000/harbor";

    [Fact]
    public void A_Learned_Event_Is_Known_To_A_Catalog_Started_Later_On_The_Same_Store()
    {
        var state = new MemoryState();
        using (BowirePluginSettingsScope.Enter("dev"))
        {
            var first = new SocketIoEventCatalog { State = state };
            first.Learn(Harbor + "/", "tick", SocketIoDirection.Listen);
            first.Learn(Harbor, "join-dock", SocketIoDirection.Emit);

            // The restart: a new catalog, the same workspace file.
            var restarted = new SocketIoEventCatalog { State = state };
            Assert.Equal(
                [("join-dock", SocketIoDirection.Emit), ("tick", SocketIoDirection.Listen)],
                restarted.Known(Harbor));
        }
        Assert.Equal(
            """[{"event":"join-dock","direction":"emit"},{"event":"tick","direction":"listen"}]""",
            state.GetValue("socketio", "learnedEvents:" + Harbor));
    }

    [Fact]
    public void Each_Workspace_Keeps_Its_Own_Events()
    {
        var state = new MemoryState();
        var catalog = new SocketIoEventCatalog { State = state };
        using (BowirePluginSettingsScope.Enter("dev")) catalog.Learn(Harbor, "tick", SocketIoDirection.Listen);
        using (BowirePluginSettingsScope.Enter("prod"))
        {
            catalog.Learn(Harbor, "radio", SocketIoDirection.Listen);
            Assert.Equal([("radio", SocketIoDirection.Listen)], catalog.Known(Harbor));
        }
        using (BowirePluginSettingsScope.Enter("dev"))
            Assert.Equal([("tick", SocketIoDirection.Listen)], catalog.Known(Harbor));
    }

    [Fact]
    public void Forget_Removes_It_From_Memory_And_The_Store()
    {
        var state = new MemoryState();
        using var _ = BowirePluginSettingsScope.Enter("dev");
        var catalog = new SocketIoEventCatalog { State = state };
        catalog.Learn(Harbor, "tick", SocketIoDirection.Listen);
        catalog.Learn(Harbor, "radio", SocketIoDirection.Listen);

        Assert.True(catalog.Forget(Harbor, "tick", SocketIoDirection.Listen));
        Assert.False(catalog.Forget(Harbor, "tick", SocketIoDirection.Listen));
        Assert.False(catalog.Forget(Harbor, "radio", SocketIoDirection.Emit));
        Assert.Equal([("radio", SocketIoDirection.Listen)], catalog.Known(Harbor));
        Assert.Equal([("radio", SocketIoDirection.Listen)], new SocketIoEventCatalog { State = state }.Known(Harbor));

        // The last one gone removes the key rather than storing an empty list.
        Assert.True(catalog.Forget(Harbor, "radio", SocketIoDirection.Listen));
        Assert.Null(state.GetValue("socketio", "learnedEvents:" + Harbor));
    }

    [Fact]
    public void An_Event_Forgotten_By_Another_Process_Is_No_Longer_Listed_And_Is_Learned_Again()
    {
        var state = new MemoryState();
        using var _ = BowirePluginSettingsScope.Enter("dev");
        var workbench = new SocketIoEventCatalog { State = state };
        workbench.Learn(Harbor, "tick", SocketIoDirection.Listen);

        // #1154: `bowire forget` runs its own catalog over the same workspace file.
        Assert.True(new SocketIoEventCatalog { State = state }.Forget(Harbor, "tick", SocketIoDirection.Listen));
        Assert.Empty(workbench.Known(Harbor));

        workbench.Learn(Harbor, "tick", SocketIoDirection.Listen);
        Assert.Equal([("tick", SocketIoDirection.Listen)], new SocketIoEventCatalog { State = state }.Known(Harbor));
    }

    [Fact]
    public void Forget_Reaches_An_Event_Learned_Before_The_Restart()
    {
        var state = new MemoryState();
        using var _ = BowirePluginSettingsScope.Enter("dev");
        new SocketIoEventCatalog { State = state }.Learn(Harbor, "tick", SocketIoDirection.Listen);

        var restarted = new SocketIoEventCatalog { State = state };
        Assert.True(restarted.Forget(Harbor, "tick", SocketIoDirection.Listen));
        Assert.Empty(restarted.Known(Harbor));
    }

    [Fact]
    public void Without_A_Workspace_Events_Stay_In_Memory()
    {
        var state = new MemoryState();
        var catalog = new SocketIoEventCatalog { State = state };
        catalog.Learn(Harbor, "tick", SocketIoDirection.Listen);

        Assert.Equal([("tick", SocketIoDirection.Listen)], catalog.Known(Harbor));
        Assert.Equal(0, state.Writes);
    }

    [Fact]
    public void A_Stored_List_That_Is_Not_Valid_Is_Read_As_Far_As_It_Goes()
    {
        var state = new MemoryState();
        using var _ = BowirePluginSettingsScope.Enter("dev");
        state.SetValue("socketio", "learnedEvents:" + Harbor,
            """[{"event":"tick","direction":"listen"},{"event":"x","direction":"sideways"},{"event":"disconnect","direction":"listen"},3]""");
        Assert.Equal([("tick", SocketIoDirection.Listen)], new SocketIoEventCatalog { State = state }.Known(Harbor));

        state.SetValue("socketio", "learnedEvents:" + Harbor, "not json");
        Assert.Empty(new SocketIoEventCatalog { State = state }.Known(Harbor));
    }

    [Fact]
    public void Discovery_Marks_Learned_Events_And_A_Configured_One_Is_Not_Learned()
    {
        var methods = SocketIoMethods.Build(
            [("join-dock", SocketIoDirection.Emit)],
            [("join-dock", SocketIoDirection.Emit), ("tick", SocketIoDirection.Listen)]);

        Assert.Equal(["emit", "listen", "emit:join-dock", "tick"], methods.Select(m => m.Name));
        Assert.Equal([false, false, false, true], methods.Select(m => m.Learned));
    }

    [Theory]
    [InlineData("emit:join-dock", "join-dock", true)]
    [InlineData("socketio/join-dock/emit", "join-dock", true)]
    [InlineData("socketio/tick/listen", "tick", false)]
    [InlineData("tick", "tick", false)]
    public void EventOf_Reads_A_Per_Event_Method(string method, string name, bool emit)
    {
        var direction = emit ? SocketIoDirection.Emit : SocketIoDirection.Listen;
        Assert.Equal((name, direction), SocketIoMethods.EventOf(method));
    }

    [Theory]
    [InlineData("emit")]
    [InlineData("listen")]
    [InlineData("socketio/emit")]
    [InlineData("socketio/listen")]
    [InlineData("emit:")]
    [InlineData("")]
    public void EventOf_Is_Null_For_The_Generic_Methods(string method)
    {
        Assert.Null(SocketIoMethods.EventOf(method));
    }

    [Fact]
    public async Task The_Plugin_Forgets_Only_Its_Own_Service_And_Learned_Events()
    {
        var protocol = new BowireSocketIoProtocol();
        var ct = TestContext.Current.CancellationToken;
        protocol.Catalog.Learn(Harbor, "tick", SocketIoDirection.Listen);

        Assert.False(await protocol.ForgetLearnedMethodAsync(Harbor, "Other", "tick", ct));
        Assert.False(await protocol.ForgetLearnedMethodAsync(Harbor, "Socket.IO", "listen", ct));
        Assert.False(await protocol.ForgetLearnedMethodAsync(Harbor, "Socket.IO", "emit:tick", ct));
        Assert.True(await protocol.ForgetLearnedMethodAsync(Harbor + "/", "Socket.IO", "tick", ct));
        Assert.Empty(protocol.Catalog.Known(Harbor));
    }

    /// <summary>An <see cref="IBowirePluginState"/> that is one dictionary per workspace.</summary>
    private sealed class MemoryState : IBowirePluginState
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public int Writes { get; private set; }

        public string? GetValue(string pluginId, string key) =>
            Scoped(pluginId, key) is { } k && _values.TryGetValue(k, out var v) ? v : null;

        public bool SetValue(string pluginId, string key, string? value)
        {
            if (Scoped(pluginId, key) is not { } k) return false;
            Writes++;
            if (value is null) return _values.Remove(k);
            _values[k] = value;
            return true;
        }

        // The tests read back outside a scope through the "dev" workspace.
        private static string? Scoped(string pluginId, string key) =>
            (BowirePluginSettingsScope.Current?.WorkspaceId ?? "dev") + "/" + pluginId + "/" + key;
    }
}
