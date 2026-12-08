// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.AsyncApi.Tests;

/// <summary>
/// #1150: a message's payload schema becomes the form of the method that
/// carries it: the input of a send, the output of a receive. It used to be
/// an empty type for every binding, so a message could only be written in
/// the JSON tab.
/// </summary>
public sealed class AsyncApiPayloadFormTests
{
    private const string HarborV3 = """
        asyncapi: 3.0.0
        info:
          title: Harbor
          version: 1.0.0
        servers:
          broker:
            host: 'localhost:1883'
            protocol: mqtt
        channels:
          portCalls:
            address: harbor/port-calls
            messages:
              portCall:
                $ref: '#/components/messages/PortCall'
          berths:
            address: harbor/berths
            messages:
              assign:
                payload:
                  $ref: '#/components/schemas/Assignment'
              release:
                payload:
                  type: object
                  properties:
                    berth:
                      type: integer
          docks:
            address: harbor/docks
            messages:
              dock:
                payload:
                  type: integer
                  format: int32
                  description: Dock number
          tracks:
            address: harbor/tracks
            messages:
              track:
                schemaFormat: application/vnd.apache.avro;version=1.9.0
                payload:
                  type: record
                  name: Track
                  fields: []
          nodes:
            address: harbor/nodes
            messages:
              node:
                payload:
                  $ref: '#/components/schemas/Node'
        operations:
          announcePortCall:
            action: send
            channel:
              $ref: '#/channels/portCalls'
          portCallAnnounced:
            action: receive
            channel:
              $ref: '#/channels/portCalls'
            messages:
              - $ref: '#/channels/portCalls/messages/portCall'
          berthChanges:
            action: send
            channel:
              $ref: '#/channels/berths'
            messages:
              - $ref: '#/channels/berths/messages/assign'
              - $ref: '#/channels/berths/messages/release'
          joinDock:
            action: send
            channel:
              $ref: '#/channels/docks'
          sendTrack:
            action: send
            channel:
              $ref: '#/channels/tracks'
          sendNode:
            action: send
            channel:
              $ref: '#/channels/nodes'
        components:
          messages:
            PortCall:
              payload:
                $ref: '#/components/schemas/PortCall'
          schemas:
            PortCall:
              type: object
              required: [shipId, status]
              properties:
                shipId:
                  type: integer
                  description: The ship's id
                  example: 140
                status:
                  type: string
                  enum: [Scheduled, Arrived, Departed]
                eta:
                  type: [string, 'null']
                  format: date-time
                ship:
                  $ref: '#/components/schemas/Ship'
                cargo:
                  type: array
                  items:
                    type: object
                    properties:
                      kind:
                        type: string
                      tons:
                        type: number
                tags:
                  type: array
                  items:
                    type: string
                labels:
                  type: object
                  additionalProperties:
                    type: string
            Ship:
              type: object
              properties:
                name:
                  type: string
                imo:
                  oneOf:
                    - type: 'null'
                    - type: integer
            Assignment:
              allOf:
                - $ref: '#/components/schemas/Ship'
                - type: object
                  required: [berth]
                  properties:
                    berth:
                      type: integer
            Node:
              type: object
              properties:
                name:
                  type: string
                child:
                  $ref: '#/components/schemas/Node'
        """;

    [Fact]
    public async Task A_Send_Has_The_Fields_Of_Its_Message_Through_Its_References()
    {
        var (asyncApi, _, url) = await Discover(HarborV3);
        try
        {
            var method = Method(asyncApi.Services, "portCalls", "announcePortCall");
            var fields = method.InputType.Fields.ToDictionary(f => f.Name);
            Assert.Equal(["shipId", "status", "eta", "ship", "cargo", "tags", "labels"], method.InputType.Fields.Select(f => f.Name));

            Assert.Equal("int64", fields["shipId"].Type);
            Assert.True(fields["shipId"].Required);
            Assert.Equal("The ship's id", fields["shipId"].Description);
            Assert.Equal("140", fields["shipId"].Example);

            Assert.Equal("enum", fields["status"].Type);
            Assert.Equal(["Scheduled", "Arrived", "Departed"], fields["status"].EnumValues!.Select(e => e.Name));

            Assert.Equal("string", fields["eta"].Type);
            Assert.Equal("date-time", fields["eta"].SchemaType);
            Assert.False(fields["eta"].Required);

            Assert.Equal("message", fields["ship"].Type);
            Assert.Equal(["name", "imo"], fields["ship"].MessageType!.Fields.Select(f => f.Name));
            Assert.Equal("int64", fields["ship"].MessageType!.Fields[1].Type);

            Assert.True(fields["cargo"].IsRepeated);
            Assert.Equal("message", fields["cargo"].Type);
            Assert.Equal(["kind", "tons"], fields["cargo"].MessageType!.Fields.Select(f => f.Name));
            Assert.Equal("double", fields["cargo"].MessageType!.Fields[1].Type);

            Assert.True(fields["tags"].IsRepeated);
            Assert.Equal("string", fields["tags"].Type);

            Assert.True(fields["labels"].IsMap);
            Assert.Equal("string", fields["labels"].Type);

            Assert.Empty(method.OutputType.Fields);
        }
        finally
        {
            File.Delete(url);
        }
    }

    [Fact]
    public async Task A_Receive_Has_Them_On_Its_Output()
    {
        var (asyncApi, _, url) = await Discover(HarborV3);
        try
        {
            var method = Method(asyncApi.Services, "portCalls", "portCallAnnounced");
            Assert.Empty(method.InputType.Fields);
            Assert.Contains(method.OutputType.Fields, f => f.Name == "shipId");
        }
        finally
        {
            File.Delete(url);
        }
    }

    [Fact]
    public async Task Each_Overload_Has_Its_Own_Message_And_AllOf_Merges()
    {
        var (asyncApi, _, url) = await Discover(HarborV3);
        try
        {
            var assign = Method(asyncApi.Services, "berths", "berthChanges::assign");
            Assert.Equal(["name", "imo", "berth"], assign.InputType.Fields.Select(f => f.Name));
            Assert.True(assign.InputType.Fields.Single(f => f.Name == "berth").Required);

            var release = Method(asyncApi.Services, "berths", "berthChanges::release");
            Assert.Equal(["berth"], release.InputType.Fields.Select(f => f.Name));
        }
        finally
        {
            File.Delete(url);
        }
    }

    [Fact]
    public async Task A_Schema_That_Reaches_Itself_Is_Cut_Where_It_Recurs()
    {
        var (asyncApi, _, url) = await Discover(HarborV3);
        try
        {
            var node = Method(asyncApi.Services, "nodes", "sendNode");
            var child = node.InputType.Fields.Single(f => f.Name == "child");
            Assert.Equal("message", child.Type);
            Assert.True(child.MessageType!.Truncated);
        }
        finally
        {
            File.Delete(url);
        }
    }

    [Fact]
    public async Task A_Payload_In_Another_Schema_Format_Has_No_Fields()
    {
        var (asyncApi, _, url) = await Discover(HarborV3);
        try
        {
            Assert.Empty(Method(asyncApi.Services, "tracks", "sendTrack").InputType.Fields);
        }
        finally
        {
            File.Delete(url);
        }
    }

    [Fact]
    public async Task A_Payload_That_Is_Not_An_Object_Is_Entered_As_Value_And_Sent_Bare()
    {
        var (asyncApi, mqtt, url) = await Discover(HarborV3);
        try
        {
            var joinDock = Method(asyncApi.Services, "docks", "joinDock");
            var value = Assert.Single(joinDock.InputType.Fields);
            Assert.Equal(JsonSchemaForm.ValueField, value.Name);
            Assert.Equal("int32", value.Type);
            Assert.Equal("Dock number", value.Description);

            var ct = TestContext.Current.CancellationToken;
            await asyncApi.Protocol.InvokeAsync(url, "docks", "joinDock", ["""{"value":3}"""], false, null, ct);
            Assert.Equal("3", Assert.Single(mqtt.LastJsonMessages!));

            // The JSON tab's own bare value goes through as written.
            await asyncApi.Protocol.InvokeAsync(url, "docks", "joinDock", ["4"], false, null, ct);
            Assert.Equal("4", Assert.Single(mqtt.LastJsonMessages!));

            // An object payload is never unwrapped.
            await asyncApi.Protocol.InvokeAsync(url, "berths", "berthChanges::release", ["""{"value":3}"""], false, null, ct);
            Assert.Equal("""{"value":3}""", Assert.Single(mqtt.LastJsonMessages!));
        }
        finally
        {
            File.Delete(url);
        }
    }

    [Fact]
    public async Task A_V2_Document_Has_The_Same_Forms()
    {
        var (asyncApi, _, url) = await Discover("""
            asyncapi: 2.6.0
            info:
              title: Harbor
              version: 1.0.0
            servers:
              broker:
                url: 'localhost:1883'
                protocol: mqtt
            channels:
              harbor/port-calls:
                publish:
                  operationId: announcePortCall
                  message:
                    $ref: '#/components/messages/PortCall'
                subscribe:
                  operationId: berthChanged
                  message:
                    oneOf:
                      - $ref: '#/components/messages/Assign'
                      - $ref: '#/components/messages/Release'
            components:
              messages:
                PortCall:
                  payload:
                    type: object
                    properties:
                      shipId:
                        type: integer
                Assign:
                  payload:
                    type: object
                    properties:
                      berth:
                        type: integer
                      ship:
                        type: string
                Release:
                  payload:
                    type: string
            """);
        try
        {
            var send = Method(asyncApi.Services, "harbor/port-calls", "announcePortCall");
            Assert.Equal(["shipId"], send.InputType.Fields.Select(f => f.Name));

            var assign = Method(asyncApi.Services, "harbor/port-calls", "berthChanged::Assign");
            Assert.Equal(["berth", "ship"], assign.OutputType.Fields.Select(f => f.Name));
            var release = Method(asyncApi.Services, "harbor/port-calls", "berthChanged::Release");
            Assert.Equal([JsonSchemaForm.ValueField], release.OutputType.Fields.Select(f => f.Name));
        }
        finally
        {
            File.Delete(url);
        }
    }

    [Theory]
    [InlineData("""{"value":3}""", "3")]
    [InlineData("""{"value":{"a":1}}""", """{"a":1}""")]
    [InlineData("""{"value":3,"other":1}""", """{"value":3,"other":1}""")]
    [InlineData("{}", "{}")]
    [InlineData("3", "3")]
    [InlineData("not json", "not json")]
    public void Unwrap_Takes_Only_A_Lone_Value_Out(string message, string expected)
    {
        Assert.Equal(expected, JsonSchemaForm.Unwrap(message));
    }

    private sealed record Discovered(BowireAsyncApiProtocol Protocol, List<BowireServiceInfo> Services);

    private static async Task<(Discovered AsyncApi, CapturingBowireProtocol Mqtt, string Url)> Discover(string document)
    {
        var mqtt = new CapturingBowireProtocol("mqtt");
        var registry = new BowireProtocolRegistry();
        registry.Register(mqtt);
        var services = new ServiceCollection();
        services.AddSingleton(registry);
        var asyncApi = new BowireAsyncApiProtocol();
        asyncApi.Initialize(services.BuildServiceProvider());

        var url = Path.Combine(Path.GetTempPath(), $"asyncapi-payload-form-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(url, document, TestContext.Current.CancellationToken);
        var discovered = await asyncApi.DiscoverAsync(url, false, TestContext.Current.CancellationToken);
        return (new Discovered(asyncApi, discovered), mqtt, url);
    }

    private static BowireMethodInfo Method(List<BowireServiceInfo> services, string channel, string method) =>
        services.Single(s => s.Name == channel).Methods.Single(m => m.Name == method);
}
