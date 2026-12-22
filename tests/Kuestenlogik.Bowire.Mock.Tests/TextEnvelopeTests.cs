// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Mock.Replay;

namespace Kuestenlogik.Bowire.Mock.Tests;

/// <summary>
/// #709 - the channel envelope <c>{type:"text", text:…}</c> was unwrapped in five
/// replay paths with the same condition. The rule now has one home; what each path
/// does with a frame whose text is not JSON stays with the path.
/// </summary>
public sealed class TextEnvelopeTests
{
    private static JsonElement Json(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Theory]
    [InlineData("""{"type":"text","text":"hello"}""")]
    [InlineData("""{"type":"TEXT","text":{"a":1}}""")]
    public void A_text_envelope_is_unwrapped_whatever_the_case_of_its_type(string frame)
    {
        Assert.True(TextEnvelope.TryUnwrap(Json(frame), out var text));
        Assert.NotEqual(JsonValueKind.Undefined, text.ValueKind);
    }

    [Theory]
    [InlineData("""{"type":"binary","base64":"AA=="}""")]
    [InlineData("""{"type":"text"}""")]
    [InlineData("""{"type":1,"text":"x"}""")]
    [InlineData("""{"invocationId":"1","target":"Send"}""")]
    [InlineData("""["text","x"]""")]
    [InlineData("\"text\"")]
    public void Anything_else_is_not_an_envelope(string frame)
        => Assert.False(TextEnvelope.TryUnwrap(Json(frame), out _));

    [Fact]
    public void On_the_wire_a_string_goes_as_itself_and_an_object_as_its_compact_JSON()
    {
        TextEnvelope.TryUnwrap(Json("""{"type":"text","text":"{\"a\": 1}"}"""), out var stringText);
        TextEnvelope.TryUnwrap(Json("""{"type":"text","text":{ "a" : 1 }}"""), out var objectText);

        Assert.Equal("""{"a": 1}""", TextEnvelope.Wire(stringText));
        Assert.Equal("""{ "a" : 1 }""", TextEnvelope.Wire(objectText));
    }

    [Fact]
    public void Parsed_a_JSON_string_becomes_its_value_an_object_stays_and_other_text_is_refused()
    {
        TextEnvelope.TryUnwrap(Json("""{"type":"text","text":"{\"invocationId\":\"7\"}"}"""), out var jsonString);
        TextEnvelope.TryUnwrap(Json("""{"type":"text","text":{"invocationId":"8"}}"""), out var obj);
        TextEnvelope.TryUnwrap(Json("""{"type":"text","text":"not json"}"""), out var plain);

        Assert.True(TextEnvelope.TryParse(jsonString, out var a));
        Assert.Equal("7", a.GetProperty("invocationId").GetString());
        Assert.True(TextEnvelope.TryParse(obj, out var b));
        Assert.Equal("8", b.GetProperty("invocationId").GetString());
        Assert.False(TextEnvelope.TryParse(plain, out _));
    }
}
