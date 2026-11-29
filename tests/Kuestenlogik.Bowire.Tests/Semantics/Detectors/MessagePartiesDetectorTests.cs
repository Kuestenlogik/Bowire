// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Semantics;
using Kuestenlogik.Bowire.Semantics.Detectors;

namespace Kuestenlogik.Bowire.Tests.Semantics.Detectors;

/// <summary>The parties of a message, and what pairs a request with its reply (#1048).</summary>
public sealed class MessagePartiesDetectorTests
{
    private static readonly MessagePartiesDetector s_detector = new();

    private static Dictionary<string, string> Detect(string json)
    {
        var ctx = new DetectionContext("svc", "m", AnnotationKey.Wildcard, JsonDocument.Parse(json).RootElement);
        return s_detector.Detect(in ctx).ToDictionary(r => r.Key.JsonPath, r => r.Semantic.Kind, StringComparer.Ordinal);
    }

    [Fact]
    public void An_Akka_Tap_Frame_Names_Sender_Recipient_Correlation_And_Role()
    {
        var found = Detect("""
            { "Recipient": "akka://Harbor/user/dock-1", "Sender": "akka://Harbor/user/harbor-master",
              "MessageType": "PortCall", "Timestamp": "2026-11-29T21:00:00Z",
              "CorrelationId": "akka://Harbor/temp/$a", "Role": "ask" }
            """);

        Assert.Equal(new Dictionary<string, string>
        {
            ["$.Sender"] = "message.sender",
            ["$.Recipient"] = "message.recipient",
            ["$.CorrelationId"] = "message.correlation",
            ["$.Role"] = "message.role",
        }, found);
    }

    [Fact]
    public void From_And_To_In_A_Nested_Envelope_Count_Too()
    {
        var found = Detect("""{ "envelope": { "from": "client-7", "to": "orders/new", "correlation_id": "c-1" } }""");

        Assert.Equal("message.sender", found["$.envelope.from"]);
        Assert.Equal("message.recipient", found["$.envelope.to"]);
        Assert.Equal("message.correlation", found["$.envelope.correlation_id"]);
    }

    [Theory]
    [InlineData("""{ "sender": "a" }""")]                                         // one side only
    [InlineData("""{ "sender": "a", "recipient": "" }""")]                        // an empty party
    [InlineData("""{ "sender": "a", "recipient": 7 }""")]                         // not a name
    [InlineData("""{ "sender": "a", "from": "b", "to": "c" }""")]                 // two senders: ambiguous
    [InlineData("""{ "senderName": "a", "tooltip": "b" }""")]                     // only look-alike names
    public void Nothing_Fires_Without_Exactly_One_Sender_And_One_Recipient(string json)
    {
        Assert.Empty(Detect(json));
    }

    [Fact]
    public void A_Role_That_Is_Not_Request_Or_Reply_Is_Left_Alone()
    {
        var found = Detect("""{ "sender": "a", "recipient": "b", "role": "admin", "correlationId": "" }""");

        Assert.Equal(["$.recipient", "$.sender"], found.Keys.Order(StringComparer.Ordinal));
    }
}
