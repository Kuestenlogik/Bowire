---
# The release's `#` heading. A sentence about this delivery, not the version.
title: Socket.IO learns its events, AsyncAPI payloads become forms, traces cross NATS and AMQP
version: 2.14.0
---

2.14 is the release for event-driven APIs without a reflection endpoint. Socket.IO events come from configuration, traffic and AsyncAPI, and what Bowire learned from traffic stays with the workspace. An AsyncAPI message's payload schema becomes the form of its send and receive operations. The trace context travels over NATS and AMQP as it does over MQTT, and the public API is documented throughout.

Every call now goes through gRPC: the workbench, MCP and the CLI call plugins through `bowire.invoke.v1`, reachable as native gRPC, as REST at `/api/v1/invoke` and over a WebSocket for channels. **The old `/api/invoke` and `/api/channel` routes are gone**; scripts, SDKs and widgets that called them move to the new routes (see Breaking changes).

## Highlights

<!-- Add a section per landed feature as the work merges. Pattern —
note the example heading is indented so the placeholder detector in
release.yml (which counts lines matching `^### `) does not mistake this
template for a filled-in body:

  ### <headline> (#issue)
  <2-4 sentences>
-->

### Socket.IO events come from configuration, traffic and AsyncAPI (#1148, #1151, #1154)
Socket.IO has no reflection, so the plugin no longer sniffs a connection for two seconds. Its events come from configuration, from an AsyncAPI document, and from traffic: a listen learns every event the server sends, an emit the event it sent.
What is learned is kept with the workspace (`plugin-state.json`), listed again after a restart, and can be forgotten from the method's context menu, with `bowire forget`, the MCP tool `bowire.learned-methods.forget`, `POST /api/v1/learned-methods:forget` or the `LearnedMethods` gRPC service (#1154). A running workbench stops listing a method forgotten elsewhere at once.
Under `bowire mcp serve` the plugins now get the host's services, as in the workbench, so they read their settings and workspace state there too.

### AsyncAPI payloads become forms (#1150, #1152)
A message's payload schema becomes the form of the method that carries it: the input of a send, the output of a receive. References, `allOf`, enums, arrays and maps are followed; a schema that reaches itself is cut where it recurs. A payload that is not an object is entered as one value and sent bare.

### The trace context travels over NATS and AMQP (#1125)
As with MQTT 5 since 2.13, every NATS publish, request, JetStream publish and Services request carries the call's `traceparent` and `tracestate`, as message headers. AMQP 0-9-1 carries them as headers, AMQP 1.0 as application properties (Bowire.Protocol.Amqp).
Received messages show their headers or application properties in the frame, and a `traceparent` among them as the frame's top-level `traceparent`, so the frames join their trace on the correlated timeline.

### Secrets come from Vault, AWS Secrets Manager and Azure Key Vault (#682, #1157, #1158)
`{{vault.secret/harbor/api#token}}` reads a field of a key/value secret from HashiCorp Vault when a request needs it, in the workbench and under `bowire test`. It authenticates as the Vault CLI does: `VAULT_ADDR` with `VAULT_TOKEN`, `~/.vault-token` or AppRole. The value is masked in every export, recording and test report.
Each secret store is a package of its own (`bowire plugin install Kuestenlogik.Bowire.Secrets.Vault`), so core carries no store's client. A reference whose package is missing names the package instead of sending a placeholder.
`{{awssm.prod/db#password}}` reads a secret, or a field of a JSON secret, from AWS Secrets Manager through the AWS default credential chain (`Kuestenlogik.Bowire.Secrets.AwsSecretsManager`, #1157).
`{{akv.my-vault/db-password}}` reads a secret from Azure Key Vault, its current version or one named, signing in with `DefaultAzureCredential` (`Kuestenlogik.Bowire.Secrets.AzureKeyVault`, #1158).
The Compose request builder now also reads `{{keyring.…}}` references before it sends.

### Calls go through gRPC (#1167)
Every call of the workbench, MCP and the CLI now goes through one service, `bowire.invoke.v1.Invoke`, with the same target policy, tracing and errors whichever way it arrives. Over HTTP it is `POST /api/v1/invoke`, `/api/v1/invoke:prepare` and `/api/v1/invoke:stream` (line-delimited JSON); client-streaming and duplex calls run over a WebSocket at `/api/v1/channel`; native gRPC reaches the same rpcs. A refusal names its reason (`details[0].reason`, for example `TARGET_NOT_ALLOWED` with the setting that allows the target). A plugin names its own failures with `BowireInvocationException`: `InvalidInput` for a message it cannot read, `Refused` (`REFUSED`) when its configuration does not allow the call. In a channel either one rejects only that message (`sendRejected` with the plugin's reason), and the channel stays open.
A call can carry a `deadline`: the gRPC request builder's Deadline tab now takes effect, `bowire call --deadline-ms` and MCP's `deadlineMs` set one, and an expired deadline ends the call with `DEADLINE_EXCEEDED` (HTTP 504) (#1169).

### The public API is documented (#782)
Every public type and member of the packages carries an XML doc comment, so IntelliSense explains what it is and does. A public member without one now fails the build.

## Fixes along the way

- A tab that is reused or let go no longer ends another tab's stream (#1131).
- Frames received on a channel reach the field detectors (#1127).
- Plaintext on loopback is reported as info, not high (#1147); a scan target on this machine is shown as code, not as a link (#1146).
- `bowire discover` and `bowire call` take the `grpcweb@` hint (#1017).
- The Socket.IO service keeps its name in the sidebar (#1149).
- A local path in the sidebar is shown as given, not as `/C:/...` (#1153).
- A method opened from Discover after a visit to Compose shows its own form, not the last Compose tab (#1173).
- An API key sent as a query parameter (query auth) goes to the target only; errors, logs and traces show the URL without it (#1172).
- ASP.NET Core packages move to 10.0.16 for CVE-2026-133295 (denial of service), which reaches the gRPC JSON transcoding that `AddBowire` now turns on. Hosts should also run on the patched ASP.NET Core 10.0.16 runtime.
- The mock's MQTT broker on port 0 listens on the port it reports; it no longer loses that port to another socket between choosing and binding it. A transport that fails to start says why in `MockServer.TransportFailures` (#1161).
- A script's time limit counts only the script's own work: the first script of a run no longer pays for the script engine's start-up, which on a busy machine could use up its whole budget (#1164).

## Breaking changes

### Implementation types are no longer public (#1155)

Types that only Bowire itself, its CLI or its tests used are now `internal`. None of them was meant as an extension point:

- **Core:** `SidecarBowireProtocol`, `SidecarPluginDiscovery`, `BowireLintRailContribution`, `PluginUpdateCheckHostedService`, the built-in lint rules (`MissingPaginationRule`, `MissingVersioningRule`, `MixedFieldNamingRule`, `MixedMethodNamingRule`, `PiiErrorFieldRule`, `PiiResponseFieldRule`, `SensitiveResponseFieldRule`, `StringTimestampFieldRule`), `FuzzExecutor` with `FuzzExecutorRequest` and `FuzzRunResult`, and `BowireCatalogueOverride` with `BowireCatalogueOverrideStore`, `BowireKubernetesCatalogueOverrideOptions` and `BowireAgentCatalogueOverrideOptions`. `BowireRecordingSessionState.Mode` can no longer be set from outside.
- **Security.Scanner:** `ScanCommand`, `ScanOptions`, `MutateCommand`, `MutateOptions`, `SpiderCommand`, `SpiderOptions`, `ScannerProbeRunner` and `CveDatabase`.
- **Mcp:** `BowireMcpDualHandlerDispatcher`.
- **Protocol.Mqtt:** `MqttReactiveResponder` and `MqttProactiveEmitter`.
- **Protocol.Rest:** `RestProbeLog`, `RestProbeLogLevel` and `RestProbeLogEntry`.

Lint rules, rail contributions, CLI commands and catalogue providers are still found the same way; a plugin brings its own through the public interfaces (`IBowireLintRule`, `IBowireCliCommand`, …).

### `/api/invoke` and `/api/channel` are gone (#1167)

The hand-written call routes are replaced by `bowire.invoke.v1`:

| Before | Now |
|---|---|
| `POST /api/invoke?serverUrl=…` | `POST /api/v1/invoke`, `serverUrl` in the body |
| `POST /api/invoke/prepare?serverUrl=…` | `POST /api/v1/invoke:prepare` |
| `GET /api/invoke/stream?…` (Server-Sent Events) | `POST /api/v1/invoke:stream`, one JSON object per line: the trace id, then `{"frame":…}`; a failure ends it with a `google.rpc.Status` line |
| `POST /api/channel/open`, `…/{id}/send`, `…/{id}/close`, `GET …/{id}/responses` | one WebSocket at `/api/v1/channel`: `{"open":…}`, `{"send":…}`, `{"close":true}` in; `opened`, `frame`, `sent`, `done` out; a failure closes with 4000 + the gRPC code |

Fields are camelCase (`durationMs`, `traceId`), and proto JSON refuses `null`: leave a field out instead. Errors are a `google.rpc.Status` (`code`, `message`, `details[0].reason` and `metadata`) instead of a problem document.

Migration: a host that maps Bowire calls `services.AddBowire()`, which registers the service. Scripts and tools that called the old routes post the call to `/api/v1/invoke`. Benchmark exports (k6, Artillery) from an earlier version post to the old route: export them again.

A browser may open the channel only from Bowire's own origin; allow others with `Bowire:AllowedChannelOrigins`. A message the plugin cannot read is answered with `sendRejected` and the channel stays open.

### `AddBowire` turns on gRPC JSON transcoding for the host (#1167)

Transcoding is host-wide: an embedding host's own gRPC services with `google.api.http` annotations become reachable over REST too. Secure those routes like the gRPC service, or drop the annotations where a service must stay gRPC-only.
