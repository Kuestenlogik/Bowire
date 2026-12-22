// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;

namespace Kuestenlogik.Bowire.Mock.Replay;

/// <summary>
/// The channel envelope a recorder wraps a socket frame in:
/// <c>{ "type": "text", "text": &lt;frame&gt; }</c>, where the frame is either the
/// text that went over the wire or, when that text was JSON, the parsed object.
/// </summary>
/// <remarks>
/// <para>
/// Five paths of <see cref="UnaryReplayer"/> unwrapped it with the same four
/// lines of condition (#709): the WebSocket send, the GraphQL subscription
/// rewrite, the SignalR frame serialisation and both halves of the SignalR
/// invocation pairing. Same reasoning as <see cref="FramePacer"/> and
/// <see cref="Chaos.FrameBudget"/>: a rule written out for the third time gets a name.
/// </para>
/// <para>
/// The helper reports, it does not decide. What a path does with a frame whose
/// text is not JSON differs and stays with the path: the WebSocket and SignalR
/// sends pass it through verbatim, the GraphQL rewrite passes it through
/// unrewritten, the invocation pairing skips it.
/// </para>
/// </remarks>
internal static class TextEnvelope
{
    /// <summary>
    /// Whether <paramref name="frame"/> is a text envelope, and its <c>text</c> member.
    /// The envelope's <c>type</c> is compared without regard to case.
    /// </summary>
    public static bool TryUnwrap(JsonElement frame, out JsonElement text)
    {
        if (frame.ValueKind == JsonValueKind.Object
            && frame.TryGetProperty("type", out var type)
            && type.ValueKind == JsonValueKind.String
            && string.Equals(type.GetString(), "text", StringComparison.OrdinalIgnoreCase)
            && frame.TryGetProperty("text", out text))
        {
            return true;
        }
        text = default;
        return false;
    }

    /// <summary>
    /// The text that goes over the wire for an envelope's <c>text</c>: the string
    /// itself, or the compact JSON an object or other value stands for.
    /// </summary>
    public static string Wire(JsonElement text)
        => text.ValueKind == JsonValueKind.String ? text.GetString() ?? string.Empty : text.GetRawText();

    /// <summary>
    /// An envelope's <c>text</c> as a JSON value: a string parsed as JSON, anything
    /// else as it is. False when the string is not JSON. The value is detached
    /// from the document it came from.
    /// </summary>
    public static bool TryParse(JsonElement text, out JsonElement value)
    {
        if (text.ValueKind != JsonValueKind.String)
        {
            value = text.Clone();
            return true;
        }
        try
        {
            using var doc = JsonDocument.Parse(text.GetString() ?? string.Empty);
            value = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            value = default;
            return false;
        }
    }
}
