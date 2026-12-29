---
title: AsyncAPI
summary: 'AsyncAPI 2.x and 3.0 as a discovery source — Bowire reads `asyncapi.yaml` / `.json`, surfaces channels + operations + per-message overloads in the sidebar, and dispatches calls through the wire plugin the doc''s `bindings:` declare.'
---

# AsyncAPI

AsyncAPI is the OpenAPI analogue for event-driven APIs. Where OpenAPI describes HTTP request / response, AsyncAPI describes channels, operations, messages, and the transport bindings (MQTT, Kafka, AMQP, WebSocket, HTTP, NATS, …) those channels use.

In Bowire, **AsyncAPI is a discovery source, not a wire**. The plugin parses the document, builds the method tree, and dispatches each invocation through the matching wire plugin. The mental model matches `bowire --url ./openapi.yaml`: hand Bowire the contract, it builds the method list, calls go out over the right transport.

## Package

```bash
dotnet add package Kuestenlogik.Bowire.AsyncApi
```

The package id has no `.Protocol.` segment on purpose — AsyncAPI never speaks a wire itself.

## Quick start

Point Bowire at a local file:

```bash
bowire --url ./asyncapi.yaml
```

…or a remote one:

```bash
bowire --url https://api.example.com/asyncapi.yaml
```

The sidebar now shows every channel as a service, every operation as a method, every message as a typed input. Hit Send — the call routes through whichever wire plugin the doc's `bindings:` block declares.

## Uploading the document

The document does not have to be reachable under a URL or a path on the machine Bowire runs on. Drop it on **Upload schema files** in a workspace's **Sources** (`.yaml`, `.yml` or `.json`; see [schema files](schema-files.md)). A file with a top-level `asyncapi` key is read by this plugin, whatever else shares its extension. Its channels are listed under the file's name, and calls go to the servers and bindings the document declares.

## Message forms

A message's payload schema is the form of the method that carries it: the input of a `send`, the output of a `receive`. The form follows JSON Schema the way the OpenAPI forms do:

| Schema | Form |
|---|---|
| `object` with `properties` | one field per property; `required` marks the field |
| nested `object` | a nested group of fields |
| `array` | a repeated field of its `items` type |
| `enum` | a dropdown |
| `integer` / `number` / `boolean` / `string` | a typed input; `format` (`int32`, `float`, `date-time`, …) is shown with it |
| `object` with only `additionalProperties` | key/value pairs |
| `allOf` | the properties of all branches, merged |
| `oneOf` / `anyOf`, `type: [x, "null"]` | the first branch that is not `null` |

`description` and `example` (else `examples[0]`, else `default`) are shown with each field. A schema that reaches itself is cut where it recurs.

A payload that is not an object (`type: integer`, `type: string`, an array) has no properties to make fields of: the form has one field, `value`, and the call sends the value itself, `3` rather than `{"value": 3}`. A free-form object (no `properties`) has no fields; write it in the JSON tab.

References are followed inside the document: `#/components/messages/…`, `#/channels/…/messages/…`, `#/components/schemas/…`. A reference to another file is not, and a payload in another schema format (`schemaFormat` Avro or Protobuf) has no fields.

Which message an operation carries: its `messages[]` (one method per message when there are several), else its channel's message when the channel has exactly one. In AsyncAPI 2.x, the `message` of `publish` / `subscribe`, and one method per `message.oneOf[]` entry.

A `send` is one message: the workbench shows it as one payload with its form, not as a list of messages.

## Supported bindings

Every binding key below resolves to a resolver that maps the AsyncAPI channel and its `bindings.*` fields onto a wire plugin's call. What each can do differs by direction: a `send` operation is a unary publish, a `receive` operation is a subscription that streams into the response pane. Nothing here throws at you: a binding without a subscribe shape yet answers a `receive` with one `{"error": …}` frame that says so, and a binding whose wire plugin is not loaded says which package to add.

| `bindings:` key | Dispatched via | `send` | `receive` | Channel address &rarr; |
|---|---|---|---|---|
| `mqtt` / `mqtt5` | [`Kuestenlogik.Bowire.Protocol.Mqtt`](../protocols/mqtt.md) | publish | subscribe | Topic. QoS / retain / will fields ride on the metadata bag. |
| `nats` | `Kuestenlogik.Bowire.Protocol.Nats` | publish | subscribe | Subject. `queue` / `replyTo` map onto the plugin's `queue_group` / `reply_to`. |
| `kafka` | [`Kuestenlogik.Bowire.Protocol.Kafka`](../protocols/kafka.md) | produce | not yet | Topic. Schema-Registry hints + key / partition on metadata. |
| `amqp` (0.9.1) | [`Kuestenlogik.Bowire.Protocol.Amqp`](https://github.com/Kuestenlogik/Bowire.Protocol.Amqp) | send | not yet | Exchange / routing key. |
| `amqp1` (1.0) | [`Kuestenlogik.Bowire.Protocol.Amqp`](https://github.com/Kuestenlogik/Bowire.Protocol.Amqp) | send | not yet | Address. |
| `ws` | [`Kuestenlogik.Bowire.Protocol.WebSocket`](../protocols/websocket.md) | open + send + close | not yet | Channel address as URL path. |
| `socketio` / `socketio-secure` | [`Kuestenlogik.Bowire.Protocol.SocketIo`](../protocols/socketio.md) | emit, with the ack when `ack: true` | listen | Event name. The server's `pathname` is the namespace; the ids are Bowire's own. |
| `http` | Built-in `HttpClient` (no extra wire needed) | request | not yet | URL path + verb. |
| `sns` | degrades — no wire plugin yet | error result | error frame | Topic ARN. |
| `sqs` | degrades — no wire plugin yet | error result | error frame | Queue URL. |

"not yet" on the `receive` column means the wire plugin has no subscribe shape for that binding today; the stream pane shows the sentence instead of a stack trace. A binding key that no resolver claims is reported the same way, naming the shipped resolvers.

A call dials the server the document names, not the address the document was
loaded from. On a host that restricts targets
([`AllowedServerUrls`](../embedding/options.md#allowedserverurls-liststring-default-empty)),
that server has to be in the allowed set too, whatever the binding; otherwise
the call ends with "Target not allowed on this server". The HTTP binding and
loading a document over HTTP use Bowire's shared HTTP client (proxy, CA
bundle, redirect checks, HTTP auth).

## Spec coverage

* **AsyncAPI 2.x and 3.0** — both YAML and JSON.
* **`$ref` resolution** — local + remote; `components.messages` / `components.schemas` are expanded inline.
* **Multi-server documents** — `servers[]` becomes multiple Bowire targets in one discovery pass; the same shape as `--url X --url Y`.
* **Operation polarity** — AsyncAPI tags `send` / `receive` from the application's perspective; Bowire is the test client, so the polarity inverts once in the mapping layer rather than per binding.
* **Per-message overloads** — operations declaring multiple `messages[]` emit one method per message, named `opKey::messageName`.

## Architecture

```
+-------------------+
|  asyncapi.yaml    |
|  asyncapi.json    |
+-------------------+
          |
          v
+-------------------+        +-----------------------+
|  AsyncAPI plugin  |  -->   |  BindingResolver      |
|  (channels +      |        |  per bindings.* key   |
|   operations)     |        +-----------------------+
+-------------------+                  |
                                       v
              +------------+   +------------+   +------------+   +------------+   +------------+
              | Protocol.  |   | Protocol.  |   | Protocol.  |   | Protocol.  |   |  built-in  |
              | Mqtt       |   | Kafka      |   | Amqp       |   | WebSocket  |   |  HTTP      |
              +------------+   +------------+   +------------+   +------------+   +------------+
```

The benefit: an AsyncAPI doc travels as the contract surface (review it in PRs, version it in Git), but the runtime is whatever wire the broker speaks. Switch from Kafka to MQTT by editing the `bindings:` block; no Bowire-side changes needed.

## Building blocks

Built on the official AsyncAPI .NET SDK ([`Neuroglia.AsyncApi.Core`](https://github.com/asyncapi/net-sdk) + `.IO`). The `Client.Bindings.*` packages are *not* used — they ship their own MQTT / Kafka clients that would duplicate Bowire's existing wire plugins. Neuroglia is the schema reader; wire calls go through `BowireProtocolRegistry` at runtime.

## Schema export (planned)

Inverse of the loader: emit an AsyncAPI 3.0 document from the discovered topics / methods of running MQTT / Kafka / WebSocket targets. Mirrors the planned OpenAPI export from REST discovery. Tracked in the [roadmap](https://github.com/Kuestenlogik/Bowire/blob/main/ROADMAP.md#asyncapi-as-a-discovery-source).

## Related

* [MQTT](../protocols/mqtt.md) — wire dispatched by `bindings.mqtt` / `mqtt5`
* [Kafka](../protocols/kafka.md) — wire dispatched by `bindings.kafka`
* [WebSocket](../protocols/websocket.md) — wire dispatched by `bindings.ws`
* [Custom protocols](../protocols/custom.md) — how to add a new `BindingResolver` for an unsupported binding key
