// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kuestenlogik.Bowire.Benchmarking;

/// <summary>
/// #621 — what one response offers an expression: its body, its headers
/// (response metadata) and the rates of the run's price profile.
/// </summary>
public sealed class BowireMetricContext
{
    /// <summary>The response body, parsed; null when it is not JSON.</summary>
    public JsonElement? Body { get; init; }

    /// <summary>The response's headers / metadata, looked up case-insensitively.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    /// <summary>The rates of the run's price profile, by name.</summary>
    public IReadOnlyDictionary<string, double> Rates { get; init; } = new Dictionary<string, double>();

    /// <summary>A context for a response body (JSON or not) and its metadata.</summary>
    public static BowireMetricContext For(string? body, IReadOnlyDictionary<string, string>? headers, IReadOnlyDictionary<string, double>? rates)
    {
        JsonElement? parsed = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                parsed = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                // Not JSON: paths into the body are missing, headers and rates still work.
            }
        }
        return new BowireMetricContext
        {
            Body = parsed,
            Headers = headers ?? new Dictionary<string, string>(),
            Rates = rates ?? new Dictionary<string, double>(),
        };
    }
}

/// <summary>
/// #621 — an arithmetic expression over the values a response reports:
/// <c>usage.prompt_tokens * rate.input + usage.completion_tokens * rate.output</c>.
/// <para>
/// Numbers, <c>+ - * /</c> and parentheses combine references. A reference
/// is a path into the JSON body (<c>usage.prompt_tokens</c>,
/// <c>choices[0].usage.total</c>, <c>data[id=gpt-x].pricing.prompt</c>,
/// <c>["x-key"]</c> for a key that is not a plain name), <c>header.name</c>
/// (or <c>header["x-retry-count"]</c>) for a response header, or
/// <c>rate.name</c> for a rate of the run's price profile. <c>body.</c>
/// names the body explicitly where a key is called <c>header</c> or <c>rate</c>.
/// </para>
/// A reference yields a number, a string holding a number, or a boolean (1 / 0);
/// anything else, or a reference that is not there, makes the value missing.
/// </summary>
public sealed class BowireMetricExpression
{
    private readonly Node _root;

    private BowireMetricExpression(Node root, string source, IReadOnlySet<string> rates)
    {
        _root = root;
        Source = source;
        Rates = rates;
    }

    /// <summary>The expression as written.</summary>
    public string Source { get; }

    /// <summary>The rate names the expression uses, which the run's price profile must have.</summary>
    public IReadOnlySet<string> Rates { get; }

    /// <summary>Parse an expression; false with a readable <paramref name="error"/> when it does not parse.</summary>
    public static bool TryParse(string? text, out BowireMetricExpression? expression, out string? error)
    {
        expression = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "the expression is empty";
            return false;
        }
        var parser = new Parser(text);
        try
        {
            var root = parser.ParseExpression();
            parser.SkipSpace();
            if (!parser.AtEnd) throw new FormatException($"unexpected '{parser.Rest}'");
            expression = new BowireMetricExpression(root, text.Trim(), parser.Rates);
            return true;
        }
        catch (FormatException ex)
        {
            error = $"'{text.Trim()}': {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// The value for one response, or null with the <paramref name="missing"/>
    /// reason (the first reference that is not there or not a number, a division by zero).
    /// </summary>
    public double? Evaluate(BowireMetricContext context, out string? missing)
    {
        ArgumentNullException.ThrowIfNull(context);
        missing = null;
        var value = _root.Evaluate(context, ref missing);
        if (value is { } v && (double.IsNaN(v) || double.IsInfinity(v)))
        {
            missing ??= "the result is not a finite number";
            return null;
        }
        return value;
    }

    /// <summary>
    /// Resolve a body path (the reference syntax, without <c>header.</c> /
    /// <c>rate.</c>) against <paramref name="root"/> — used to read a provider's
    /// served rates with the same paths an expression uses.
    /// </summary>
    public static bool TryResolve(JsonElement root, string path, out double value, out string? reason)
    {
        value = 0;
        reason = null;
        Reference reference;
        try
        {
            var parser = new Parser(path);
            reference = parser.ParseReference(allowPrefixes: false);
            parser.SkipSpace();
            if (!parser.AtEnd) throw new FormatException($"unexpected '{parser.Rest}'");
        }
        catch (FormatException ex)
        {
            reason = $"'{path}': {ex.Message}";
            return false;
        }
        string? missing = null;
        var resolved = reference.Evaluate(new BowireMetricContext { Body = root }, ref missing);
        if (resolved is null)
        {
            reason = missing;
            return false;
        }
        value = resolved.Value;
        return true;
    }

    private abstract class Node
    {
        public abstract double? Evaluate(BowireMetricContext context, ref string? missing);
    }

    private sealed class Constant(double value) : Node
    {
        public override double? Evaluate(BowireMetricContext context, ref string? missing) => value;
    }

    private sealed class Negate(Node operand) : Node
    {
        public override double? Evaluate(BowireMetricContext context, ref string? missing) => -operand.Evaluate(context, ref missing);
    }

    private sealed class Binary(char op, Node left, Node right) : Node
    {
        public override double? Evaluate(BowireMetricContext context, ref string? missing)
        {
            var l = left.Evaluate(context, ref missing);
            if (l is null) return null;
            var r = right.Evaluate(context, ref missing);
            if (r is null) return null;
            if (op == '/' && r.Value == 0)
            {
                missing ??= "a division by zero";
                return null;
            }
            return op switch
            {
                '+' => l + r,
                '-' => l - r,
                '*' => l * r,
                _ => l / r,
            };
        }
    }

    private enum Root { Body, Header, Rate }

    private abstract record Step;

    private sealed record Key(string Name) : Step;

    private sealed record Index(int Position) : Step;

    private sealed record Select(string Field, string Value) : Step;

    private sealed class Reference(Root root, IReadOnlyList<Step> steps, string text) : Node
    {
        public override double? Evaluate(BowireMetricContext context, ref string? missing)
        {
            switch (root)
            {
                case Root.Rate:
                    {
                        var name = ((Key)steps[0]).Name;
                        if (context.Rates.TryGetValue(name, out var rate)) return rate;
                        missing ??= $"{text} is not a rate of the price profile";
                        return null;
                    }
                case Root.Header:
                    {
                        var name = ((Key)steps[0]).Name;
                        var hit = context.Headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase));
                        if (hit.Key is null)
                        {
                            missing ??= $"{text} is missing";
                            return null;
                        }
                        if (TryNumber(hit.Value, out var number)) return number;
                        missing ??= $"{text} is not a number";
                        return null;
                    }
                default:
                    {
                        if (context.Body is not { } current)
                        {
                            missing ??= $"{text} is missing: the response is not JSON";
                            return null;
                        }
                        foreach (var step in steps)
                        {
                            if (!Walk(current, step, out current))
                            {
                                missing ??= $"{text} is missing";
                                return null;
                            }
                        }
                        switch (current.ValueKind)
                        {
                            case JsonValueKind.Number: return current.GetDouble();
                            case JsonValueKind.True: return 1;
                            case JsonValueKind.False: return 0;
                            case JsonValueKind.String when TryNumber(current.GetString(), out var parsed): return parsed;
                            default:
                                missing ??= $"{text} is not a number";
                                return null;
                        }
                    }
            }
        }

        private static bool Walk(JsonElement from, Step step, out JsonElement next)
        {
            next = default;
            switch (step)
            {
                case Key key:
                    return from.ValueKind == JsonValueKind.Object && from.TryGetProperty(key.Name, out next);
                case Index index:
                    if (from.ValueKind != JsonValueKind.Array || index.Position >= from.GetArrayLength()) return false;
                    next = from[index.Position];
                    return true;
                case Select select:
                    if (from.ValueKind != JsonValueKind.Array) return false;
                    foreach (var item in from.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object
                            && item.TryGetProperty(select.Field, out var field)
                            && string.Equals(field.ValueKind == JsonValueKind.String ? field.GetString() : field.GetRawText(), select.Value, StringComparison.Ordinal))
                        {
                            next = item;
                            return true;
                        }
                    }
                    return false;
                default:
                    return false;
            }
        }

        private static bool TryNumber(string? text, out double value) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private sealed class Parser(string text)
    {
        private int _pos;

        public HashSet<string> Rates { get; } = new(StringComparer.Ordinal);

        public bool AtEnd => _pos >= text.Length;

        public string Rest => text[_pos..];

        public void SkipSpace()
        {
            while (_pos < text.Length && char.IsWhiteSpace(text[_pos])) _pos++;
        }

        private char Peek()
        {
            SkipSpace();
            return _pos < text.Length ? text[_pos] : '\0';
        }

        public Node ParseExpression()
        {
            var left = ParseTerm();
            while (Peek() is '+' or '-')
            {
                var op = text[_pos++];
                left = new Binary(op, left, ParseTerm());
            }
            return left;
        }

        private Node ParseTerm()
        {
            var left = ParseFactor();
            while (Peek() is '*' or '/')
            {
                var op = text[_pos++];
                left = new Binary(op, left, ParseFactor());
            }
            return left;
        }

        private Node ParseFactor()
        {
            var c = Peek();
            if (c == '\0') throw new FormatException("it ends where a value is expected");
            if (c == '-')
            {
                _pos++;
                return new Negate(ParseFactor());
            }
            if (c == '(')
            {
                _pos++;
                var inner = ParseExpression();
                if (Peek() != ')') throw new FormatException("a '(' is not closed");
                _pos++;
                return inner;
            }
            if (char.IsDigit(c) || c == '.')
            {
                var start = _pos;
                while (_pos < text.Length && (char.IsDigit(text[_pos]) || text[_pos] == '.')) _pos++;
                // An exponent: 3e-6, 1.5E+3.
                if (_pos < text.Length && text[_pos] is 'e' or 'E')
                {
                    var save = _pos++;
                    if (_pos < text.Length && text[_pos] is '+' or '-') _pos++;
                    if (_pos < text.Length && char.IsDigit(text[_pos]))
                    {
                        while (_pos < text.Length && char.IsDigit(text[_pos])) _pos++;
                    }
                    else
                    {
                        _pos = save;
                    }
                }
                var number = text[start.._pos];
                if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    throw new FormatException($"'{number}' is not a number");
                return new Constant(value);
            }
            return ParseReference(allowPrefixes: true);
        }

        public Reference ParseReference(bool allowPrefixes)
        {
            SkipSpace();
            var start = _pos;
            var steps = new List<Step>();
            if (Peek() == '[') steps.Add(ParseBracket());
            else steps.Add(new Key(ParseName()));
            while (_pos < text.Length && text[_pos] is '.' or '[')
            {
                if (text[_pos] == '.')
                {
                    _pos++;
                    steps.Add(new Key(ParseName()));
                }
                else
                {
                    steps.Add(ParseBracket());
                }
            }
            var source = text[start.._pos].Trim();

            var root = Root.Body;
            if (allowPrefixes && steps[0] is Key { Name: "header" or "rate" or "body" } prefix)
            {
                steps.RemoveAt(0);
                if (prefix.Name != "body")
                {
                    root = prefix.Name == "header" ? Root.Header : Root.Rate;
                    if (steps.Count != 1 || steps[0] is not Key)
                        throw new FormatException($"'{source}' names one {prefix.Name}: {prefix.Name}.name");
                    if (root == Root.Rate) Rates.Add(((Key)steps[0]).Name);
                }
                else if (steps.Count == 0)
                {
                    throw new FormatException("'body' needs a path after it");
                }
            }
            return new Reference(root, steps, source);
        }

        private string ParseName()
        {
            var start = _pos;
            while (_pos < text.Length && (char.IsLetterOrDigit(text[_pos]) || text[_pos] is '_' or '$')) _pos++;
            if (_pos == start)
                throw new FormatException(AtEnd ? "it ends where a name is expected" : $"unexpected '{text[_pos]}'");
            return text[start.._pos];
        }

        private Step ParseBracket()
        {
            _pos++; // '['
            SkipSpace();
            Step step;
            if (_pos < text.Length && text[_pos] is '"' or '\'')
            {
                step = new Key(ParseQuoted());
            }
            else
            {
                var start = _pos;
                while (_pos < text.Length && text[_pos] is not (']' or '=')) _pos++;
                var head = text[start.._pos].Trim();
                if (_pos < text.Length && text[_pos] == '=')
                {
                    _pos++;
                    SkipSpace();
                    string value;
                    if (_pos < text.Length && text[_pos] is '"' or '\'')
                    {
                        value = ParseQuoted();
                    }
                    else
                    {
                        var vs = _pos;
                        while (_pos < text.Length && text[_pos] != ']') _pos++;
                        value = text[vs.._pos].Trim();
                    }
                    if (head.Length == 0) throw new FormatException("a selector needs a field: [id=value]");
                    step = new Select(head, value);
                }
                else if (int.TryParse(head, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                {
                    step = new Index(index);
                }
                else
                {
                    throw new FormatException($"'[{head}]' is neither an index, a quoted key nor a selector");
                }
            }
            SkipSpace();
            if (_pos >= text.Length || text[_pos] != ']') throw new FormatException("a '[' is not closed");
            _pos++;
            return step;
        }

        private string ParseQuoted()
        {
            var quote = text[_pos++];
            var sb = new StringBuilder();
            while (_pos < text.Length && text[_pos] != quote) sb.Append(text[_pos++]);
            if (_pos >= text.Length) throw new FormatException("a quote is not closed");
            _pos++;
            return sb.ToString();
        }
    }
}
