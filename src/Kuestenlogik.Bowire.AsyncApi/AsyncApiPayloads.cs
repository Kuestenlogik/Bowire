// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Kuestenlogik.Bowire.AsyncApi;

/// <summary>
/// #1150: the payload schema of each operation's messages, read from the
/// document text, so a method's form has the fields of its message.
/// </summary>
/// <remarks>
/// <para>
/// The SDK's typed model hides payload schemas behind its own schema types,
/// so this reads the document as a JSON tree instead, as
/// <see cref="AsyncApiBindingsExtractor"/> does for bindings. Local
/// <c>$ref</c>s (<c>#/components/messages/…</c>, <c>#/channels/…/messages/…</c>,
/// <c>#/components/schemas/…</c>) resolve against that tree; a reference to
/// another file does not, and its operation keeps an empty form.
/// </para>
/// <para>
/// Messages are keyed by the name <see cref="AsyncApiBindingsExtractor"/>
/// gives a per-message overload (the last segment of its <c>$ref</c>), and
/// the message of a single-message operation under <see cref="Single"/>.
/// </para>
/// </remarks>
internal sealed class AsyncApiPayloads
{
    /// <summary>The key of the one message of a single-message operation.</summary>
    public const string Single = "";

    private readonly Dictionary<string, Dictionary<string, JsonNode>> _byOperation;

    private AsyncApiPayloads(JsonNode? root, Dictionary<string, Dictionary<string, JsonNode>> byOperation)
    {
        Root = root;
        _byOperation = byOperation;
    }

    /// <summary>The whole document, which a payload's <c>$ref</c>s resolve against.</summary>
    public JsonNode? Root { get; }

    /// <summary>
    /// The payload schema of <paramref name="messageName"/> on the operation,
    /// or of its single message when <paramref name="messageName"/> is
    /// <see langword="null"/>. A v3 operation is named by its key, a v2 one by
    /// <see cref="V2Key"/>.
    /// </summary>
    public JsonNode? Payload(string operation, string? messageName) =>
        _byOperation.TryGetValue(operation, out var messages)
        && messages.TryGetValue(messageName ?? Single, out var payload)
            ? payload
            : null;

    /// <summary>The operation key of a v2 channel's <c>publish</c> or <c>subscribe</c> slot.</summary>
    public static string V2Key(string channelKey, string slot) => channelKey + "\n" + slot;

    /// <summary>Read the payloads of a v3 document.</summary>
    public static AsyncApiPayloads ReadV3(string yaml)
    {
        var root = Parse(yaml);
        var result = new Dictionary<string, Dictionary<string, JsonNode>>(StringComparer.Ordinal);
        if (root?["operations"] is not JsonObject operations) return new AsyncApiPayloads(root, result);

        foreach (var (opKey, opNode) in operations)
        {
            if (Resolve(root, opNode) is not JsonObject op) continue;
            var messages = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            var declared = op["messages"] as JsonArray;

            if (declared is { Count: > 0 })
            {
                foreach (var entry in declared)
                {
                    if (entry is not JsonObject reference || Text(reference["$ref"]) is not { } target) continue;
                    if (PayloadOf(root, entry) is { } payload) messages[LastSegment(target)] = payload;
                }
                if (declared.Count == 1 && messages.Count == 1) messages[Single] = messages.Values.First();
            }
            else if (ChannelOf(root, op) is JsonObject channel
                     && Resolve(root, channel["messages"]) is JsonObject channelMessages
                     && channelMessages.Count == 1
                     && PayloadOf(root, channelMessages.First().Value) is { } only)
            {
                // No messages on the operation: it carries the channel's
                // message, which is unambiguous only when there is one.
                messages[Single] = only;
            }

            if (messages.Count > 0) result[opKey] = messages;
        }

        return new AsyncApiPayloads(root, result);
    }

    /// <summary>Read the payloads of a v2 document.</summary>
    public static AsyncApiPayloads ReadV2(string yaml)
    {
        var root = Parse(yaml);
        var result = new Dictionary<string, Dictionary<string, JsonNode>>(StringComparer.Ordinal);
        if (root?["channels"] is not JsonObject channels) return new AsyncApiPayloads(root, result);

        foreach (var (channelKey, channelNode) in channels)
        {
            if (Resolve(root, channelNode) is not JsonObject channel) continue;
            foreach (var slot in (string[])["publish", "subscribe"])
            {
                if (Resolve(root, channel[slot]) is not JsonObject op) continue;
                var message = op["message"];
                var messages = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
                if (message is JsonObject { } m && m["oneOf"] is JsonArray oneOf)
                {
                    foreach (var entry in oneOf)
                    {
                        if (entry is JsonObject reference && Text(reference["$ref"]) is { } target
                            && PayloadOf(root, entry) is { } payload)
                        {
                            messages[LastSegment(target)] = payload;
                        }
                    }
                }
                else if (PayloadOf(root, message) is { } payload)
                {
                    messages[Single] = payload;
                }

                if (messages.Count > 0) result[V2Key(channelKey, slot)] = messages;
            }
        }

        return new AsyncApiPayloads(root, result);
    }

    /// <summary>
    /// The JSON Schema payload of a message, following <c>$ref</c>s. A v3
    /// multi-format payload (<c>{schemaFormat, schema}</c>) gives its schema
    /// when the format is JSON Schema or AsyncAPI's own; an Avro or Protobuf
    /// payload has no fields here.
    /// </summary>
    private static JsonNode? PayloadOf(JsonNode root, JsonNode? message)
    {
        if (Resolve(root, message) is not JsonObject resolved) return null;
        if (!IsJsonSchemaFormat(Text(resolved["schemaFormat"]))) return null;
        var payload = Resolve(root, resolved["payload"]);
        if (payload is JsonObject multiFormat && multiFormat.ContainsKey("schemaFormat") && multiFormat.ContainsKey("schema"))
        {
            return IsJsonSchemaFormat(Text(multiFormat["schemaFormat"])) ? multiFormat["schema"] : null;
        }
        return payload;
    }

    private static bool IsJsonSchemaFormat(string? format) =>
        format is null
        || format.StartsWith("application/vnd.aai.asyncapi", StringComparison.OrdinalIgnoreCase)
        || format.StartsWith("application/schema+json", StringComparison.OrdinalIgnoreCase)
        || format.StartsWith("application/schema+yaml", StringComparison.OrdinalIgnoreCase);

    private static JsonNode? ChannelOf(JsonNode root, JsonObject operation) =>
        Resolve(root, operation["channel"]);

    /// <summary>
    /// Follow <paramref name="node"/>'s <c>$ref</c> chain inside the document.
    /// A reference to another file, a broken one or a loop gives
    /// <see langword="null"/>.
    /// </summary>
    public static JsonNode? Resolve(JsonNode? root, JsonNode? node)
    {
        for (var hops = 0; hops < 32; hops++)
        {
            if (node is not JsonObject obj || Text(obj["$ref"]) is not { } reference) return node;
            node = Pointer(root, reference);
        }
        return null;
    }

    private static JsonNode? Pointer(JsonNode? root, string reference)
    {
        if (!reference.StartsWith("#/", StringComparison.Ordinal)) return null;
        var node = root;
        foreach (var raw in reference[2..].Split('/'))
        {
            var segment = raw.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            node = node switch
            {
                JsonObject obj => obj[segment],
                JsonArray arr when int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var i)
                                   && i < arr.Count => arr[i],
                _ => null,
            };
            if (node is null) return null;
        }
        return node;
    }

    private static string LastSegment(string reference)
    {
        var slash = reference.LastIndexOf('/');
        return slash < 0 ? reference : reference[(slash + 1)..];
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>
    /// The document as a JSON tree. A plain scalar keeps the type YAML gives
    /// it (number, boolean, null), so a schema's <c>enum</c>, <c>default</c>
    /// and <c>example</c> read as the values they are.
    /// </summary>
    internal static JsonNode? Parse(string yaml)
    {
        try
        {
            var stream = new YamlStream();
            using var reader = new StringReader(yaml);
            stream.Load(reader);
            return stream.Documents.Count == 0 ? null : Convert(stream.Documents[0].RootNode);
        }
        catch (YamlException)
        {
            return null;
        }
    }

    private static JsonNode? Convert(YamlNode node)
    {
        switch (node)
        {
            case YamlMappingNode mapping:
                var obj = new JsonObject();
                foreach (var (key, value) in mapping.Children)
                {
                    if (key is YamlScalarNode { Value: { } name }) obj[name] = Convert(value);
                }
                return obj;
            case YamlSequenceNode sequence:
                var arr = new JsonArray();
                foreach (var item in sequence.Children) arr.Add(Convert(item));
                return arr;
            case YamlScalarNode scalar:
                return Scalar(scalar);
            default:
                return null;
        }
    }

    private static JsonValue? Scalar(YamlScalarNode scalar)
    {
        var text = scalar.Value;
        if (text is null) return null;
        if (scalar.Style != ScalarStyle.Plain) return JsonValue.Create(text);
        switch (text)
        {
            case "" or "~" or "null" or "Null" or "NULL": return null;
            case "true" or "True" or "TRUE": return JsonValue.Create(true);
            case "false" or "False" or "FALSE": return JsonValue.Create(false);
        }
        if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
            return JsonValue.Create(integer);
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number))
            return JsonValue.Create(number);
        return JsonValue.Create(text);
    }
}
