// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Semantics;
using Kuestenlogik.Bowire.Semantics.Extensions;

namespace Kuestenlogik.Bowire.Sequence.Tests;

/// <summary>
/// The sequence view's descriptor (#1048): its id and kind are what the
/// workbench routes by, and its bundle and styles must be in the assembly
/// the asset endpoint reads from.
/// </summary>
public sealed class SequenceExtensionTests
{
    [Fact]
    public void It_Is_A_Viewer_For_The_Message_Exchange_Kind()
    {
        var ext = new SequenceExtension();

        Assert.Equal("kuestenlogik.sequence", ext.Id);
        Assert.Equal("1.x", ext.BowireApiRange);
        Assert.Equal(["message.exchange"], ext.Kinds);
        Assert.Equal(ExtensionCapabilities.Viewer, ext.Capabilities);
    }

    [Fact]
    public void Its_Fields_Are_The_Built_In_Message_Kinds()
    {
        // The bundle pairs on these strings; the core names them.
        Assert.Equal("message.sender", BuiltInSemanticTags.MessageSender.Kind);
        Assert.Equal("message.recipient", BuiltInSemanticTags.MessageRecipient.Kind);
        Assert.Equal("message.correlation", BuiltInSemanticTags.MessageCorrelation.Kind);
        Assert.Equal("message.role", BuiltInSemanticTags.MessageRole.Kind);
    }

    [Theory]
    [InlineData("wwwroot/js/sequence.js", "kuestenlogik.sequence")]
    [InlineData("wwwroot/css/sequence.css", ".bowire-seq")]
    public void The_Bundle_And_Styles_Ship_In_The_Assembly(string resource, string expected)
    {
        var ext = new SequenceExtension();

        using var stream = EmbeddedExtensionAsset.OpenRead(typeof(SequenceExtension).Assembly, ext, resource);

        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        Assert.Contains(expected, reader.ReadToEnd(), StringComparison.Ordinal);
    }
}
