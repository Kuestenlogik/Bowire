// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Invocation;

namespace Kuestenlogik.Bowire.Control;

/// <summary>A binding's request template: a JSON object with the value written at a dotted path.</summary>
internal static class ControlTemplate
{
    /// <summary>The template with <paramref name="value"/> at <paramref name="valuePath"/>; every other field kept.</summary>
    /// <exception cref="BowireInvocationException">InvalidInput when the template is not a JSON object or the path is not in it.</exception>
    public static string Fill(string template, string valuePath, double value)
    {
        var root = Parse(template);
        var (parent, name) = Locate(root, valuePath);
        parent[name] = JsonValue.Create(value);
        return root.ToJsonString();
    }

    /// <summary>The value at <paramref name="path"/> as text, for telling targets apart.</summary>
    /// <exception cref="BowireInvocationException">InvalidInput when the path is not in the template.</exception>
    public static string Read(string template, string path)
    {
        var (parent, name) = Locate(Parse(template), path);
        return parent[name] switch
        {
            JsonValue v when v.TryGetValue<double>(out var d) => d.ToString(CultureInfo.InvariantCulture),
            { } node => node.ToString(),
            null => "null",
        };
    }

    private static JsonObject Parse(string template)
    {
        try
        {
            return JsonNode.Parse(template) as JsonObject
                ?? throw Invalid("The request template must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw Invalid($"The request template is not JSON: {ex.Message}");
        }
    }

    private static (JsonObject Parent, string Name) Locate(JsonObject root, string path)
    {
        var segments = (path ?? "").Split('.');
        var current = root;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            current = current[segments[i]] as JsonObject
                ?? throw Invalid($"'{path}' is not in the request template: '{segments[i]}' is not an object there.");
        }
        var last = segments[^1];
        if (last.Length == 0 || !current.ContainsKey(last))
            throw Invalid($"'{path}' is not in the request template.");
        return (current, last);
    }

    private static BowireInvocationException Invalid(string message)
        => new(BowireInvocationFailure.InvalidInput, message);
}
