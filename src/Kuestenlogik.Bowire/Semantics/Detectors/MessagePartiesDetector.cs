// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.RegularExpressions;
using Kuestenlogik.Bowire.Semantics.Extensions;

namespace Kuestenlogik.Bowire.Semantics.Detectors;

/// <summary>
/// Detects the parties of a message (#1048): a sender and a recipient in
/// the same object, and with them the correlation and the role that pair
/// a request with its reply.
/// </summary>
/// <remarks>
/// <para>
/// Fires only on an object with exactly one field named like a sender
/// (<c>sender</c>, <c>from</c>) and exactly one named like a recipient
/// (<c>recipient</c>, <c>receiver</c>, <c>to</c>), both non-empty strings.
/// One alone says nothing about a conversation; two of either are
/// ambiguous, and the user resolves them with a right-click.
/// </para>
/// <para>
/// In that object, a string field named <c>correlationId</c> (or
/// <c>correlation_id</c>, <c>correlation</c>) is the correlation, and a
/// field <c>role</c> holding <c>request</c> (or <c>ask</c>), <c>reply</c>
/// or <c>response</c> is the role.
/// </para>
/// </remarks>
[BowireExtension]
public sealed partial class MessagePartiesDetector : IBowireFieldDetector
{
    /// <inheritdoc />
    public string Id => "kuestenlogik.message-parties";

    /// <inheritdoc />
    public IEnumerable<DetectionResult> Detect(in DetectionContext ctx)
    {
        var results = new List<DetectionResult>();
        var service = ctx.ServiceId;
        var method = ctx.MethodId;
        var messageType = ctx.MessageType;

        DetectorHelpers.Walk(ctx.Frame,
            onObject: (path, node) =>
            {
                string? sender = null, recipient = null, correlation = null, role = null;
                var senders = 0;
                var recipients = 0;

                foreach (var prop in node.EnumerateObject())
                {
                    var isText = prop.Value.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(prop.Value.GetString());
                    if (SenderPattern().IsMatch(prop.Name))
                    {
                        senders++;
                        if (isText) sender = prop.Name;
                    }
                    else if (RecipientPattern().IsMatch(prop.Name))
                    {
                        recipients++;
                        if (isText) recipient = prop.Name;
                    }
                    else if (isText && CorrelationPattern().IsMatch(prop.Name))
                    {
                        correlation = prop.Name;
                    }
                    else if (isText && RolePattern().IsMatch(prop.Name) && IsRole(prop.Value.GetString()!))
                    {
                        role = prop.Name;
                    }
                }

                if (senders != 1 || recipients != 1 || sender is null || recipient is null) return;

                Add(sender, BuiltInSemanticTags.MessageSender);
                Add(recipient, BuiltInSemanticTags.MessageRecipient);
                if (correlation is not null) Add(correlation, BuiltInSemanticTags.MessageCorrelation);
                if (role is not null) Add(role, BuiltInSemanticTags.MessageRole);

                void Add(string name, SemanticTag tag) => results.Add(new DetectionResult(
                    new AnnotationKey(service, method, messageType, path + "." + name), tag));
            },
            onLeaf: (_, _, _) => { });

        return results;
    }

    private static bool IsRole(string value) =>
        value.Equals("request", StringComparison.OrdinalIgnoreCase)
        || value.Equals("ask", StringComparison.OrdinalIgnoreCase)
        || value.Equals("reply", StringComparison.OrdinalIgnoreCase)
        || value.Equals("response", StringComparison.OrdinalIgnoreCase);

    // Anchored, so "senderName" or "tooltip" stay out.
    [GeneratedRegex("^(sender|from)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SenderPattern();

    [GeneratedRegex("^(recipient|receiver|to)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RecipientPattern();

    [GeneratedRegex("^correlation([_-]?id)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CorrelationPattern();

    [GeneratedRegex("^role$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RolePattern();
}
