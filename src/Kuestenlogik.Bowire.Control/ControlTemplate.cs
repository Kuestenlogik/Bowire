// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Invocation;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// A binding's request template: a JSON object with the value written at a
/// path: dotted names, with [n] for a list entry (#1205), as a feed's value path.
/// </summary>
internal static class ControlTemplate
{
    /// <summary>The template with <paramref name="value"/> at <paramref name="valuePath"/>; every other field kept.</summary>
    /// <exception cref="BowireInvocationException">InvalidInput when the template is not a JSON object or the path is not in it.</exception>
    public static string Fill(string template, string valuePath, double value) => Put(template, valuePath, JsonValue.Create(value));

    /// <summary>#1208: the template with <paramref name="value"/> at <paramref name="path"/>, which must be in it.</summary>
    /// <exception cref="BowireInvocationException">InvalidInput when the template is not a JSON object or the path is not in it.</exception>
    public static string Put(string template, string path, JsonNode? value)
    {
        var root = Parse(template);
        var (parent, step) = Locate(root, path);
        if (step.Name is { } name) ((JsonObject)parent)[name] = value;
        else ((JsonArray)parent)[step.Index] = value;
        return root.ToJsonString();
    }

    /// <summary>#1208: throws unless the template is a JSON object.</summary>
    /// <exception cref="BowireInvocationException">InvalidInput naming what is wrong.</exception>
    public static void Check(string template) => Parse(template);

    /// <summary>#1208: whether <paramref name="path"/> names a list in the template.</summary>
    /// <exception cref="BowireInvocationException">InvalidInput when the template is not a JSON object or the path is not in it.</exception>
    public static bool IsList(string template, string path)
    {
        var (parent, step) = Locate(Parse(template), path);
        return (step.Name is { } name ? ((JsonObject)parent)[name] : ((JsonArray)parent)[step.Index]) is JsonArray;
    }

    /// <summary>The value at <paramref name="path"/> as text, for telling targets apart.</summary>
    /// <exception cref="BowireInvocationException">InvalidInput when the path is not in the template.</exception>
    public static string Read(string template, string path)
    {
        var (parent, step) = Locate(Parse(template), path);
        var at = step.Name is { } name ? ((JsonObject)parent)[name] : ((JsonArray)parent)[step.Index];
        return at switch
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

    /// <summary>One step of a path: a field name, or an index into a list.</summary>
    private readonly record struct Step(string? Name, int Index);

    /// <summary>The node that holds the path's last step, and that step; every step before it must be in the template.</summary>
    private static (JsonNode Parent, Step Last) Locate(JsonObject root, string path)
    {
        var steps = Steps(path ?? "") ?? throw Invalid($"'{path}' is not in the request template.");
        JsonNode current = root;
        for (var i = 0; i < steps.Count - 1; i++)
        {
            current = Child(current, steps[i])
                ?? throw Invalid($"'{path}' is not in the request template: '{Prefix(steps, i)}' is not there.");
            if (current is not (JsonObject or JsonArray))
                throw Invalid($"'{path}' is not in the request template: '{Prefix(steps, i)}' is not an object or a list there.");
        }
        var last = steps[^1];
        var held = last.Name is { } name
            ? current is JsonObject o && o.ContainsKey(name)
            : current is JsonArray a && last.Index < a.Count;
        if (!held) throw Invalid($"'{path}' is not in the request template.");
        return (current, last);
    }

    private static JsonNode? Child(JsonNode node, Step step) => step.Name is { } name
        ? (node as JsonObject)?[name]
        : node is JsonArray a && step.Index < a.Count ? a[step.Index] : null;

    private static string Prefix(List<Step> steps, int upTo)
    {
        var text = new System.Text.StringBuilder();
        for (var i = 0; i <= upTo; i++)
        {
            if (steps[i].Name is { } name) text.Append(text.Length == 0 ? "" : ".").Append(name);
            else text.Append('[').Append(steps[i].Index.ToString(CultureInfo.InvariantCulture)).Append(']');
        }
        return text.ToString();
    }

    /// <summary>"a.b[1][2].c" as steps; null when the path is malformed.</summary>
    private static List<Step>? Steps(string path)
    {
        var steps = new List<Step>();
        foreach (var segment in path.Split('.'))
        {
            var open = segment.IndexOf('[', StringComparison.Ordinal);
            var name = open < 0 ? segment : segment[..open];
            if (name.Length == 0) return null;
            steps.Add(new Step(name, 0));
            for (var rest = open < 0 ? "" : segment[open..]; rest.Length > 0;)
            {
                var close = rest.IndexOf(']', StringComparison.Ordinal);
                if (rest[0] != '[' || close < 2
                    || !int.TryParse(rest.AsSpan(1, close - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                    return null;
                steps.Add(new Step(null, index));
                rest = rest[(close + 1)..];
            }
        }
        return steps;
    }

    private static BowireInvocationException Invalid(string message)
        => new(BowireInvocationFailure.InvalidInput, message);
}
