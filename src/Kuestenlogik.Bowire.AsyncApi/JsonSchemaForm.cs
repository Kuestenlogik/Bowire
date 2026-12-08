// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.AsyncApi;

/// <summary>
/// #1150: a message's JSON Schema payload as the fields of the workbench
/// form, in the shape the form already renders for gRPC and OpenAPI:
/// <c>message</c> for an object with properties, <c>repeated</c> for an
/// array, <c>enum</c>, <c>bool</c>, <c>int32</c>/<c>int64</c>,
/// <c>float</c>/<c>double</c>, and <c>string</c> for the rest.
/// </summary>
/// <remarks>
/// <para>
/// <c>allOf</c> merges the properties of its branches; <c>oneOf</c> and
/// <c>anyOf</c> take their first branch that is not <c>null</c>, as does a
/// <c>type</c> array. A schema that reaches itself is cut where it recurs
/// and marked truncated, as OpenAPI does (#844).
/// </para>
/// <para>
/// A payload that is not an object (a number, a string, an array) has no
/// properties to make fields of. It becomes the one field <c>value</c>, and
/// <see cref="Unwrap"/> takes the value back out of the form's
/// <c>{"value": …}</c> before the message is sent. A free-form object (no
/// properties) has no fields; the JSON tab is where it is written.
/// </para>
/// </remarks>
internal static class JsonSchemaForm
{
    /// <summary>The field a payload that is not an object is entered in.</summary>
    public const string ValueField = "value";

    private const int MaxDepth = 8;

    /// <summary>
    /// The form for <paramref name="schema"/>, named <paramref name="name"/>,
    /// and whether it wraps a payload that is not an object in
    /// <see cref="ValueField"/>.
    /// </summary>
    public static (BowireMessageInfo Message, bool WrapsValue) Describe(string name, JsonNode? schema, JsonNode? root)
    {
        var resolved = Flatten(root, schema);
        if (resolved is null) return (new BowireMessageInfo(name, name, []), false);

        if (TypeOf(resolved) is "object" || (TypeOf(resolved) is null && resolved["properties"] is JsonObject))
        {
            var path = new HashSet<JsonNode>(ReferenceEqualityComparer.Instance) { resolved };
            return (Message(name, resolved, root, path, 0), false);
        }

        var field = Field(ValueField, resolved, root, required: true, number: 1,
            new HashSet<JsonNode>(ReferenceEqualityComparer.Instance), 0);
        return (new BowireMessageInfo(name, name, [field]), true);
    }

    /// <summary>
    /// The message to send for a form that <see cref="Describe"/> wrapped:
    /// <c>{"value": 3}</c> is sent as <c>3</c>. Anything else, the JSON tab's
    /// own <c>3</c> among it, is sent as written.
    /// </summary>
    public static string Unwrap(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                using var properties = root.EnumerateObject();
                if (properties.MoveNext() && properties.Current.NameEquals(ValueField) && !properties.MoveNext())
                    return root.GetProperty(ValueField).GetRawText();
            }
        }
        catch (JsonException)
        {
            // Not JSON: the wire plugin decides what text means.
        }
        return message;
    }

    private static BowireMessageInfo Message(
        string name, JsonNode schema, JsonNode? root, HashSet<JsonNode> path, int depth)
    {
        var fields = new List<BowireFieldInfo>();
        if (schema["properties"] is not JsonObject properties) return new BowireMessageInfo(name, name, fields);

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema["required"] is JsonArray list)
        {
            foreach (var item in list)
            {
                if (Text(item) is { } r) required.Add(r);
            }
        }

        var number = 1;
        foreach (var (propertyName, propertySchema) in properties)
        {
            fields.Add(Field(propertyName, Flatten(root, propertySchema), root,
                required.Contains(propertyName), number++, path, depth));
        }
        return new BowireMessageInfo(name, name, fields);
    }

    private static BowireFieldInfo Field(
        string name, JsonNode? schema, JsonNode? root, bool required, int number, HashSet<JsonNode> path, int depth)
    {
        var isArray = TypeOf(schema) is "array";
        var element = isArray ? Flatten(root, schema!["items"]) : schema;
        var type = FormType(element);

        var isMap = false;
        BowireMessageInfo? nested = null;
        List<BowireEnumValue>? enumValues = null;

        if (type is "message")
        {
            if (element!["properties"] is JsonObject { Count: > 0 })
            {
                nested = path.Contains(element) || depth >= MaxDepth
                    ? new BowireMessageInfo(name, name, []) { Truncated = true }
                    : Nested(name, element, root, path, depth);
            }
            else
            {
                // A free-form object: keys the author picks, values of one
                // kind. The form edits it as key/value pairs.
                isMap = !isArray;
                type = isMap ? FormType(Flatten(root, element["additionalProperties"])) : "string";
                if (type is "message") type = "string";
            }
        }
        else if (element?["enum"] is JsonArray { Count: > 0 } values)
        {
            type = "enum";
            enumValues = [];
            var i = 0;
            foreach (var value in values)
            {
                if (value is null) continue;
                enumValues.Add(new BowireEnumValue(Text(value) ?? value.ToJsonString(), i++));
            }
        }

        return new BowireFieldInfo(
            Name: name,
            Number: number,
            Type: type,
            Label: required ? "required" : "optional",
            IsMap: isMap,
            IsRepeated: isArray,
            MessageType: nested,
            EnumValues: enumValues)
        {
            Required = required,
            Description = Text(schema?["description"]) ?? Text(element?["description"]),
            Example = Example(schema) ?? Example(element),
            SchemaType = Text(element?["format"]),
        };
    }

    private static BowireMessageInfo Nested(
        string name, JsonNode schema, JsonNode? root, HashSet<JsonNode> path, int depth)
    {
        path.Add(schema);
        try
        {
            return Message(Text(schema["title"]) ?? name, schema, root, path, depth + 1);
        }
        finally
        {
            path.Remove(schema);
        }
    }

    /// <summary>
    /// The schema to read fields from: its <c>$ref</c> followed, its
    /// <c>allOf</c> branches merged, its first non-null <c>oneOf</c> /
    /// <c>anyOf</c> branch taken.
    /// </summary>
    private static JsonNode? Flatten(JsonNode? root, JsonNode? schema)
    {
        for (var hops = 0; hops < MaxDepth; hops++)
        {
            schema = AsyncApiPayloads.Resolve(root, schema);
            if (schema is not JsonObject obj) return schema;

            if (obj["allOf"] is JsonArray allOf)
            {
                // The merged schema is a new node; the parts it was merged
                // from are what a recursion check would recognise, so a
                // self-reference through allOf is cut by MaxDepth instead.
                var merged = new JsonObject();
                var properties = new JsonObject();
                var required = new JsonArray();
                foreach (var part in allOf.Prepend(Without(obj, "allOf")))
                {
                    if (Flatten(root, part) is not JsonObject branch) continue;
                    foreach (var (key, value) in branch)
                    {
                        if (key is "properties" && value is JsonObject props)
                        {
                            foreach (var (p, s) in props) properties[p] = s?.DeepClone();
                        }
                        else if (key is "required" && value is JsonArray req)
                        {
                            foreach (var r in req) required.Add(r?.DeepClone());
                        }
                        else if (!merged.ContainsKey(key))
                        {
                            merged[key] = value?.DeepClone();
                        }
                    }
                }
                if (properties.Count > 0)
                {
                    merged["properties"] = properties;
                    merged["type"] ??= "object";
                }
                if (required.Count > 0) merged["required"] = required;
                return merged;
            }

            var choice = (obj["oneOf"] ?? obj["anyOf"]) as JsonArray;
            if (choice is null) return obj;
            schema = choice.FirstOrDefault(branch => TypeOf(AsyncApiPayloads.Resolve(root, branch)) is not "null");
        }
        return null;
    }

    private static JsonObject Without(JsonObject obj, string key)
    {
        var copy = new JsonObject();
        foreach (var (k, v) in obj)
        {
            if (k != key) copy[k] = v?.DeepClone();
        }
        return copy;
    }

    /// <summary>The schema's <c>type</c>; of a type array, the first that is not <c>null</c>.</summary>
    private static string? TypeOf(JsonNode? schema)
    {
        var type = schema?["type"];
        if (Text(type) is { } single) return single;
        if (type is JsonArray types)
        {
            foreach (var t in types)
            {
                if (Text(t) is { } name && name != "null") return name;
            }
        }
        return null;
    }

    private static string FormType(JsonNode? schema)
    {
        var format = Text(schema?["format"]);
        return TypeOf(schema) switch
        {
            "integer" => format is "int32" ? "int32" : "int64",
            "number" => format is "float" ? "float" : "double",
            "boolean" => "bool",
            "object" => "message",
            null when schema?["properties"] is JsonObject => "message",
            _ => "string",
        };
    }

    /// <summary>An example value as JSON text: <c>example</c>, then <c>examples[0]</c>, then <c>default</c>.</summary>
    private static string? Example(JsonNode? schema)
    {
        if (schema is not JsonObject obj) return null;
        var value = obj["example"] ?? (obj["examples"] as JsonArray)?.FirstOrDefault() ?? obj["default"];
        return value?.ToJsonString();
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
