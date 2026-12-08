// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using System.Text.Json;
using Kuestenlogik.Bowire.Protocol.SocketIo;
using SocketIOClient;

namespace Kuestenlogik.Bowire.Protocol.SocketIo.Tests;

/// <summary>
/// Direct coverage for the private <c>ExtractPayload</c> helper. The
/// payload-shaping logic decides what users actually see in the
/// streaming pane (the raw <c>["event", arg1, arg2, …]</c> array vs.
/// just the unwrapped argument list), so its branches need test
/// coverage even though we can't reach them through a live server
/// connection without a full Engine.IO peer.
///
/// Reflection is the lightweight path here — the helper is tightly
/// coupled to <c>SocketIOClient.IEventContext</c>, so a fake context
/// implementing that interface drives every code path.
/// </summary>
public sealed class SocketIoExtractPayloadTests
{
    [Fact]
    public void Returns_Null_For_Null_Context()
    {
        Assert.Null(InvokeExtract(null));
    }

    [Fact]
    public void Returns_Null_For_Empty_RawText()
    {
        // The helper guards on string.IsNullOrEmpty so an empty
        // RawText collapses to null without parsing.
        Assert.Null(InvokeExtract(new FakeContext(string.Empty)));
    }

    [Fact]
    public void Non_Array_Json_Returns_Root_Element()
    {
        var result = InvokeExtract(new FakeContext("{\"foo\":\"bar\"}"));

        Assert.NotNull(result);
        var el = result!.Value;
        Assert.Equal(JsonValueKind.Object, el.ValueKind);
        Assert.Equal("bar", el.GetProperty("foo").GetString());
    }

    [Fact]
    public void Array_With_Only_Event_Name_Returns_Null()
    {
        // ["event"] — Skip(1) leaves zero elements, so the helper
        // collapses to null instead of an empty array.
        Assert.Null(InvokeExtract(new FakeContext("[\"event\"]")));
    }

    [Fact]
    public void Array_With_Single_Argument_Returns_Unwrapped_Value()
    {
        // ["event", "payload"] — Skip(1) leaves one element, which
        // the helper unwraps so the user sees the bare value, not
        // a one-element array.
        var result = InvokeExtract(new FakeContext("[\"event\",\"payload\"]"));

        Assert.NotNull(result);
        Assert.Equal("payload", result!.Value.GetString());
    }

    [Fact]
    public void Array_With_Object_Argument_Returns_Object()
    {
        var result = InvokeExtract(new FakeContext("[\"event\",{\"a\":1}]"));

        Assert.NotNull(result);
        var el = result!.Value;
        Assert.Equal(JsonValueKind.Object, el.ValueKind);
        Assert.Equal(1, el.GetProperty("a").GetInt32());
    }

    [Fact]
    public void Array_With_Multiple_Arguments_Returns_Argument_Array()
    {
        // ["event", "a", "b"] — multi-arg case keeps the array shape
        // because there's no obvious single value to unwrap.
        var result = InvokeExtract(new FakeContext("[\"event\",\"a\",\"b\"]"));

        Assert.NotNull(result);
        var el = result!.Value;
        Assert.Equal(JsonValueKind.Array, el.ValueKind);
        Assert.Equal(2, el.GetArrayLength());
        Assert.Equal("a", el[0].GetString());
        Assert.Equal("b", el[1].GetString());
    }

    [Fact]
    public void Invalid_Json_Returns_Raw_As_String()
    {
        // Malformed payloads fall back to wrapping the raw text in a
        // string element so users see *something* rather than nothing.
        var result = InvokeExtract(new FakeContext("not-json"));

        Assert.NotNull(result);
        Assert.Equal(JsonValueKind.String, result!.Value.ValueKind);
        Assert.Equal("not-json", result.Value.GetString());
    }

    private static JsonElement? InvokeExtract(IEventContext? ctx)
    {
        var method = typeof(BowireSocketIoProtocol).GetMethod(
            "ExtractPayload",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return (JsonElement?)method!.Invoke(null, [ctx]);
    }

    // ---- SocketIoEmitRequest — InvokeAsync's payload decoder ----

    private static string Arg(SocketIoEmitRequest r) => JsonSerializer.Serialize(Assert.Single(r.Arguments));

    [Fact]
    public void EmitRequest_Reads_Event_Data_And_Ack()
    {
        var r = SocketIoEmitRequest.Parse("{\"event\":\"join-dock\",\"data\":3,\"ack\":true}", methodEvent: null);

        Assert.Equal("join-dock", r.Event);
        Assert.Equal("3", Arg(r));
        Assert.True(r.Ack);
    }

    [Fact]
    public void EmitRequest_Defaults_To_Message_When_Event_Missing_Or_Not_A_String()
    {
        Assert.Equal("message", SocketIoEmitRequest.Parse("{\"data\":\"hello\"}", null).Event);
        Assert.Equal("message", SocketIoEmitRequest.Parse("{\"event\":null,\"data\":\"x\"}", null).Event);
        Assert.Equal("message", SocketIoEmitRequest.Parse("{\"event\":5,\"data\":\"x\"}", null).Event);
    }

    [Fact]
    public void EmitRequest_Per_Event_Method_Names_The_Event()
    {
        var r = SocketIoEmitRequest.Parse("{\"event\":\"ignored\",\"data\":{\"a\":1}}", methodEvent: "radio");

        Assert.Equal("radio", r.Event);
        Assert.Equal("{\"a\":1}", Arg(r));
        Assert.False(r.Ack);
    }

    [Theory]
    [InlineData("\"3\"", "3")]                       // text that reads as JSON is sent as that value
    [InlineData("\"{\\\"dock\\\":3}\"", "{\"dock\":3}")]
    [InlineData("\"hello\"", "\"hello\"")]            // other text stays a string
    [InlineData("{\"dock\":3}", "{\"dock\":3}")]      // a JSON value is sent as is
    public void EmitRequest_Data_Is_Sent_As_The_Value_It_Reads_As(string data, string sent)
    {
        Assert.Equal(sent, Arg(SocketIoEmitRequest.Parse("{\"data\":" + data + "}", null)));
    }

    [Fact]
    public void EmitRequest_Without_Data_Sends_No_Argument()
    {
        Assert.Empty(SocketIoEmitRequest.Parse("{\"event\":\"ping\"}", null).Arguments);
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    public void EmitRequest_Non_Object_Json_Is_The_Argument_Of_The_Default_Event(string raw)
    {
        var r = SocketIoEmitRequest.Parse(raw, null);

        Assert.Equal("message", r.Event);
        Assert.Equal(raw, Arg(r));
    }

    [Fact]
    public void EmitRequest_Malformed_Json_Is_Sent_As_Text()
    {
        var r = SocketIoEmitRequest.Parse("not-json", null);

        Assert.Equal("message", r.Event);
        Assert.Equal("\"not-json\"", Arg(r));
    }

    // ---- ExtractEventFilter — InvokeStreamAsync's filter parser ----

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("42")]
    [InlineData("{\"event\":5}")]
    [InlineData("{\"event\":[\"a\"]}")]
    public void ExtractEventFilter_Returns_Null_For_Non_Object_Or_Non_String_Event(string raw)
    {
        // No usable event name means "no filter", same as malformed JSON.
        Assert.Null(InvokeExtractFilter([raw]));
    }

    [Fact]
    public void ExtractEventFilter_Returns_Null_For_Empty_List()
    {
        Assert.Null(InvokeExtractFilter([]));
    }

    [Fact]
    public void ExtractEventFilter_Returns_Null_For_Missing_Event_Field()
    {
        Assert.Null(InvokeExtractFilter(["{\"other\":\"value\"}"]));
    }

    [Fact]
    public void ExtractEventFilter_Returns_Null_For_Empty_String_Event()
    {
        Assert.Null(InvokeExtractFilter(["{\"event\":\"\"}"]));
    }

    [Fact]
    public void ExtractEventFilter_Returns_Null_For_Null_Event_Value()
    {
        Assert.Null(InvokeExtractFilter(["{\"event\":null}"]));
    }

    [Fact]
    public void ExtractEventFilter_Returns_Event_Name_When_Set()
    {
        Assert.Equal("port-call.created",
            InvokeExtractFilter(["{\"event\":\"port-call.created\"}"]));
    }

    [Fact]
    public void ExtractEventFilter_Returns_Null_For_Malformed_Json()
    {
        // The plugin swallows malformed JSON so a stray comma in the form
        // body never breaks the listener — it just means "no filter".
        Assert.Null(InvokeExtractFilter(["not-json,"]));
    }

    private static string? InvokeExtractFilter(List<string> jsonMessages)
    {
        var method = typeof(BowireSocketIoProtocol).GetMethod(
            "ExtractEventFilter",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        return (string?)method!.Invoke(null, [jsonMessages]);
    }

    /// <summary>
    /// Minimal <see cref="IEventContext"/> stub — only <c>RawText</c>
    /// is read by the helper, so every other member throws on use to
    /// catch accidental coupling growth in future <c>ExtractPayload</c>
    /// tweaks.
    /// </summary>
    private sealed class FakeContext(string rawText) : IEventContext
    {
        public string RawText { get; } = rawText;

        public T GetValue<T>(int index) => throw new NotImplementedException();
        public object? GetValue(Type type, int index) => throw new NotImplementedException();
        public Task SendAckDataAsync(IEnumerable<object> data) => throw new NotImplementedException();
        public Task SendAckDataAsync(IEnumerable<object> data, CancellationToken cancellationToken)
            => throw new NotImplementedException();
    }
}
