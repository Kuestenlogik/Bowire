// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Scripting;

namespace Kuestenlogik.Bowire.Tests.Scripting;

/// <summary>
/// #1059 — a workspace's method scripts on disk, in <c>scripts.json</c>. Each
/// test uses its own storage root, the git-native form, so no test shares a
/// file with another.
/// </summary>
public sealed class MethodScriptStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bowire-scripts-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }

    [Fact]
    public void A_Saved_Script_Is_Found_By_Its_Method()
    {
        MethodScriptStore.Save(
            """{ "scripts": { "Orders::Get": { "preScript": "ctx.log('pre')", "postScript": "ctx.log('post')" } } }""",
            "ws1", _root);

        Assert.Equal(("ctx.log('pre')", "ctx.log('post')"), MethodScriptStore.Find("ws1", _root, "Orders", "Get"));
        Assert.Equal(("", ""), MethodScriptStore.Find("ws1", _root, "Orders", "List"));
        Assert.True(File.Exists(Path.Combine(_root, "scripts.json")));
    }

    [Fact]
    public void A_Workspace_That_Never_Saved_Has_No_Scripts()
    {
        using var doc = JsonDocument.Parse(MethodScriptStore.Load("ws1", _root));

        Assert.Empty(doc.RootElement.GetProperty("scripts").EnumerateObject());
    }

    [Theory]
    [InlineData("""{ "flows": [] }""")]
    [InlineData("""{ "scripts": [] }""")]
    public void A_Document_Without_A_Scripts_Object_Is_Refused_And_Nothing_Written(string json)
    {
        Assert.Throws<ArgumentException>(() => MethodScriptStore.Save(json, "ws1", _root));
        Assert.False(File.Exists(Path.Combine(_root, "scripts.json")));
    }

    [Fact]
    public void Json_That_Does_Not_Parse_Is_Refused()
        => Assert.ThrowsAny<JsonException>(() => MethodScriptStore.Save("{ scripts", "ws1", _root));

    [Fact]
    public void A_Missing_Or_Broken_File_Reads_As_No_Scripts()
    {
        Assert.Equal(("", ""), MethodScriptStore.FindInFile(Path.Combine(_root, "none.json"), "Orders", "Get"));

        Directory.CreateDirectory(_root);
        var broken = Path.Combine(_root, "broken.json");
        File.WriteAllText(broken, "{ not json");
        Assert.Equal(("", ""), MethodScriptStore.FindInFile(broken, "Orders", "Get"));
    }
}
