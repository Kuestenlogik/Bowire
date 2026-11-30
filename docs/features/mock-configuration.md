---
title: Mock configuration (schema-mock refinement)
summary: 'A persisted, versioned sidecar that refines a schema-generated mock — per-field response overrides, per-method conditional rules, and an enforced auth requirement.'
---

# Mock configuration

A schema mock ([`bowire mock --schema` / `--grpc-schema` / `--graphql-schema`](../recordings/bwr-format.md)) synthesises plausible-but-generic responses straight from the declared types — strings become `"sample"`, numbers `1`, and so on. **Declared examples in the schema are honoured in preference to those type-defaults** ([#559](https://github.com/Kuestenlogik/Bowire/issues/559)): OpenAPI `example` / `examples` (schema-level, the 3.1 `examples` array, and media-type-level under `content.<type>`), proto2 field defaults (`[default = …]`), and a GraphQL `@example(value: …)` field directive. Where a schema declares nothing, the values are placeholders — and the **mock configuration** is the persisted sidecar that refines them without re-discovering ([#558](https://github.com/Kuestenlogik/Bowire/issues/558)).

The config format defines the versioned envelope, the workspace store, the `--mock-config` flag, and applies **per-field response overrides** at startup ([#558](https://github.com/Kuestenlogik/Bowire/issues/558)). **Per-method conditional rules** are applied live by the workbench editors ([#560](https://github.com/Kuestenlogik/Bowire/issues/560)/[#561](https://github.com/Kuestenlogik/Bowire/issues/561)), and the **auth requirement** is enforced by the mock's auth gate ([#562](https://github.com/Kuestenlogik/Bowire/issues/562)).

## The file

A mock configuration is a JSON document:

```json
{
  "configFormatVersion": 1,
  "source": { "kind": "openapi", "path": "./orders.openapi.yaml" },
  "fieldOverrides": [
    { "service": "Orders", "method": "listOrders", "jsonPath": "$.status", "value": "shipped" },
    { "jsonPath": "$.items[0].sku", "value": "SKU-OVERRIDE" }
  ],
  "conditionalRules": [],
  "auth": null
}
```

- **`configFormatVersion`** — the envelope version. Parsing is version-tolerant: an absent version defaults to the current one, and a *newer* version still loads (unknown fields are ignored).
- **`fieldOverrides`** — the arm applied today. Each entry sets the value at `jsonPath` in the response of the matching `(service, method)`.
  - `service` / `method` — the scope. Absent, empty, or `"*"` is a **wildcard** (applies to every method). Otherwise a case-insensitive match against the discovered service tag / operation id.
  - `jsonPath` — the path into the response body, in the syntax [test assertions](test-assertions.md#jsonpath) use: `$.status`, `user.role`, `items[0].sku`. On a plain path, missing intermediate objects are created; an out-of-range array index is a no-op (arrays are never grown). A query (`$.items[?(@.done == true)].status`, `$.items[*].sku`) sets every value it selects and creates nothing. A `null` / absent value, or a path that does not parse, is a no-op.
  - `value` — the override value, as arbitrary JSON (string, number, object, array).
- **`conditionalRules`** — per-method `request-predicate → response-variant` rules, evaluated by the conditional-rules editor.
- **`seed`** — a whole number that makes the generated values of every answer reproducible: `{{uuid}}`, `{{random}}` and `{{faker.*}}` follow from it and the request ([#1099](https://github.com/Kuestenlogik/Bowire/issues/1099), see [dynamic values](mock-server.md#dynamic-values-in-response-bodies)). Override values and rule responses carry the same tokens, `{{request.*}}` included. The Mocks rail's **Reproducible values** card sets it.
- **`auth`** — the auth-requirement block: `required` (bool), `scheme` (`bearer` / `basic` / `apikey`, default bearer), `credential` (the exact accepted value; empty = presence-only), `header` (the header to read; default `Authorization`), and `authRecordingId` (resolves to a captured credential from the auth-recording store, [#563](https://github.com/Kuestenlogik/Bowire/issues/563)). Enforced by the auth gate: when `required`, an HTTP/WebSocket request that presents no credential — or the wrong one — gets a **401 before replay**.

## Using it

**CLI** — pass a config file to a schema mock:

```console
$ bowire mock --schema orders.openapi.yaml --mock-config overrides.json --port 6000
$ curl -s localhost:6000/orders | jq .status
"shipped"          # the override wins over the schema-typed default
```

The overrides and conditional rules reach the schema-only modes (`--schema` / `--grpc-schema` / `--graphql-schema`); rules are compiled into higher-priority stubs at start, as the workbench's apply compiles them ([#1109](https://github.com/Kuestenlogik/Bowire/issues/1109)). A recording-file mock (`--recording`) mounts its middleware straight from disk for hot-reload, so overrides don't apply there in this slice.

**From the workbench** ([#560](https://github.com/Kuestenlogik/Bowire/issues/560)) — the Mocks rail has a **Start a schema mock** card: pick a kind (OpenAPI / GraphQL), paste the schema, and Start. It POSTs the `{ schemaKind, schemaInline }` shape to `POST /api/mocks` (the same `MockServer` schema-load path the CLI uses), and on success seeds the mock's configuration artifact so the refinement editors have a target. The started mock shows up in the rail alongside recording-derived mocks. The DI wiring gives the workbench the plugin-contributed schema sources **and** hosting extensions, so a workbench-started mock is reachable at CLI parity (gRPC reflection, REST schema-discovery endpoints).

**The editors** ([#561](https://github.com/Kuestenlogik/Bowire/issues/561)) — a REST schema mock's detail pane carries two cards:

- **Response overrides** — override individual response field values by `(service, method)` and JSON path.
- **Conditional rules** — when a request to `(service, method)` matches a body predicate (`equals` / `contains` / `matches`), serve a response variant instead of the default; distinct from fault injection.

Apply both persists the config (`PUT /config`) **and** applies it live to the running mock (`POST /api/mocks/{id}/config/apply`) — no restart. A conditional rule compiles into a higher-priority match stub, so the existing mock matcher chooses the variant when the predicate matches and falls back to the default (override-applied) response otherwise; re-applying recomputes from the baseline, so edits never compound. The editors apply to **REST (OpenAPI)** schema mocks — a GraphQL/gRPC schema mock serves via a live handler that bypasses the stub middleware, so its detail pane shows a REST-only notice instead.

**Require authentication** ([#562](https://github.com/Kuestenlogik/Bowire/issues/562)) — a schema mock's detail pane also carries a **Require authentication** card (toggle + scheme picker + header + credential), applied through the same persist-and-apply flow. Because the gate is pipeline-level it also covers GraphQL/gRPC schema mocks, not just the stub-based REST path. From the CLI, `--require-auth <token>` starts a mock that demands a matching bearer token:

```console
$ bowire mock --schema orders.openapi.yaml --require-auth s3cret --port 6000
$ curl -s -o /dev/null -w '%{http_code}' localhost:6000/orders            # 401
$ curl -s -o /dev/null -w '%{http_code}' -H 'Authorization: Bearer s3cret' localhost:6000/orders   # 200
```

The gate answers **401 before replay** and exempts the mock's own control surface (`/__bowire/mock/*`). It covers HTTP and WebSocket replay; plugin transports (MQTT, DIS, …) run on their own sockets and are **not** gated.

The `auth` block of a configuration guards a mock however it is started: from the workbench, with `bowire mock --mock-config`, or through MCP `bowire.mock.start mockConfig` ([#1103](https://github.com/Kuestenlogik/Bowire/issues/1103)). An `authRecordingId` is resolved from the auth-recording store before the mock starts; one that does not resolve stops the start instead of opening the gate. `--require-auth` is the flag form of the same requirement, so giving both is a usage error.

**Auth recordings** ([#563](https://github.com/Kuestenlogik/Bowire/issues/563)) — instead of pasting a token, an `auth` block can reference a captured credential by id via `authRecordingId`. The credential is resolved **at apply-time** from the per-workspace auth-recording store (`workspaces/<wsId>/auth-recordings/<id>.json`, a `{ id, name, scheme, header, credential }` document) and populated into the gate — so the token itself never has to live in the mock-config sidecar (only the id does). Resolution is scoped to the mock's own workspace, and a referenced id that can't be resolved (no recording, or an empty credential) fails the apply rather than silently weakening the gate. The Require-authentication card has a **Credential source** picker that lists the workspace's recordings (`GET /api/auth-recordings`, credential-free summaries) and binds the choice to `authRecordingId`; picking one replaces the inline-credential field.

**Capturing recordings** — create / list / remove recordings from any of the three co-equal surfaces (the same store backs all of them):

- **CLI** — `bowire auth-recording capture --id <id> --credential-env <VAR>` (static, reads the credential from an env var so it never lands in shell history), or `--flow <flow.json>` (Bowire runs a scriptable login → token chain and stores the captured token); plus `list` and `remove`.
- **Workbench** — a **＋ New recording** form in the auth card, with a *Static credential* / *From auth flow* mode, and a per-recording remove.
- **MCP** — `bowire.auth-recording.capture` / `.capture-flow` / `.list` / `.remove` tools (the mutators sit behind the two-step confirmation gate; the credential is never echoed back).

Flow capture runs the login chain — an **outbound HTTP call** — only ever as a direct, explicit operator action; secrets in the flow file come from `{{env.NAME}}`, never inlined.

**Workspace artifact** — the workbench persists a mock's configuration per (workspace, mock) at `workspaces/<wsId>/mocks/<mockId>.json` and reads/writes it over `GET` / `PUT /api/mocks/{mockId}/config`. Persisting to disk (not browser storage) lets the config survive a browser reset, ride the workspace export, and sync via git.

## Data buckets and CRUD routes

A recording has no state: a `POST /users` followed by `GET /users` returns whatever was recorded. To build a UI against the mock, you need it to remember what it was told. **Buckets** hold JSON that requests change, and **CRUD routes** read and write them the way a small REST backend would ([#1096](https://github.com/Kuestenlogik/Bowire/issues/1096)):

```json
{
  "buckets": [
    { "name": "todos", "data": [ { "id": 1, "title": "Write the docs", "done": false } ] },
    { "name": "ships", "idProperty": "imo", "data": [] },
    { "name": "settings", "data": { "theme": "dark" } }
  ],
  "crudRoutes": [
    { "path": "/api/todos", "bucket": "todos" },
    { "path": "/api/ships", "bucket": "ships" },
    { "path": "/api/settings", "bucket": "settings" }
  ]
}
```

```bash
bowire mock --mock-config backend.json --port 5300
```

The configuration is enough on its own: with CRUD routes it needs no recording or schema. Together with one, the CRUD routes answer first and everything else replays as before.

| Request | Answer |
|---|---|
| `GET /api/todos` | 200, the records: filtered, sorted and paged, with `X-Total-Count` (all) and `X-Filtered-Count` (matched) |
| `POST /api/todos` | 201 with `Location`; the record gets an id when it has none; 409 when the id is taken |
| `PUT /api/todos` | 200, the bucket replaced by the array sent |
| `DELETE /api/todos` | 204, the bucket emptied |
| `GET /api/todos/1` | 200, the record, or 404 |
| `PUT /api/todos/1` | 200, the record replaced; its id stays |
| `PATCH /api/todos/1` | 200, the body merged in as a [JSON Merge Patch](https://www.rfc-editor.org/rfc/rfc7396) (`null` removes a field); its id stays |
| `DELETE /api/todos/1` | 204, the record removed |

An object bucket (like `settings`) answers `GET`, `PUT`, `PATCH` and `DELETE` on its path as a whole. A method a path does not take gets 405 with `Allow`.

**Ids**: `idProperty` names the field (default `id`). A new record without one gets the next number when the ids count up, else a UUID.

**Collection reads** take query parameters as json-server and Mockoon users know them:

- `field=value` matches equal values. `field_op=value` uses one of the operators `eq`, `ne`, `gt`, `gte`, `lt`, `lte`, `like` (contains, ignoring case), `start` or `end`. `field` may be a path (`address.city_like=kiel`). Values compare as numbers when both sides are numbers. Several values of one parameter match any of them, and different parameters must all match.
- `_sort=priority,title&_order=desc,asc` sorts by those fields.
- `_page=2&_limit=20` returns one page.

**State** lives in memory: every request sees the changes of the ones before it, and a restart starts again from the configuration's `data`.

### Buckets from an OpenAPI schema

An OpenAPI schema often says what its resources are: `GET /pets` answers a list, `GET /pets/{petId}` one record of the same shape. With `--derive-buckets`, a schema mock turns every such pair into a bucket and a CRUD route, seeded with three records of that shape (ids `1` to `3`, as numbers or as text, as the schema has them), so the mock remembers what a `POST` created ([#1098](https://github.com/Kuestenlogik/Bowire/issues/1098)):

```bash
bowire mock --schema petstore.yaml --derive-buckets --port 5300
curl -s -X POST -H 'Content-Type: application/json' -d '{"name":"Rex"}' localhost:5300/pets   # 201, id 4
curl -s localhost:5300/pets/4                                                                 # {"id":4,"name":"Rex"}
```

- The record's own id field names the bucket's `idProperty` when it has one (`id`, or the path parameter's name); the bucket is named after the collection path's last segment (`/api/v1/ships` → `ships`).
- Only a collection path that is one literal path is taken: `/owners/{ownerId}/pets` is not, because a CRUD route answers one path. A list and a record of different shapes are not taken either.
- Every other operation answers from the schema as before. Buckets and routes in `--mock-config` win over a derived one with the same name or path, and a reload keeps the derived buckets under the file's own.
- `Bowire:Mock:DeriveBuckets` sets the default. The Mocks rail offers **Derive buckets with CRUD routes from the schema's resources** when starting an OpenAPI schema mock, and the data card then shows the derived buckets; MCP `bowire.mock.start` takes `deriveBuckets` with `schema`.

### From the workbench and MCP

The same configuration reaches the mocks the workbench and an agent run ([#1097](https://github.com/Kuestenlogik/Bowire/issues/1097)):

- **Mocks rail** — *Start a schema mock* offers **Mock configuration (CRUD routes)**: paste a configuration and Start, and a mock runs on its routes alone. Every running mock has a **Data and CRUD routes** card, one row per bucket (name, route path, id property, seed). **Apply** takes the configuration to the running mock and saves it as the mock's own only once the mock took it, for every card; a configuration the mock refuses is shown with the reason and not saved. Apply keeps the data of a bucket whose name, seed and id property are unchanged; a new or changed bucket starts from its seed, and a route that is gone stops answering.
- **MCP** — `bowire.mock.start` takes `mockConfig`, the path of the file `--mock-config` takes, alone or with `recording` / `schema` / `grpcSchema` / `graphqlSchema`. A configuration whose routes name a missing bucket is refused before anything starts.
- **HTTP** — `POST /api/mocks` takes a `config` object, alone (`{ "config": {…}, "label": "backend" }`) or next to any other start shape; `POST /api/mocks/{mockId}/config/apply` takes buckets and routes live. A configuration that does not add up is a 400 that names what is wrong, and changes nothing.

### Changing the data while the mock runs

A test starts from a state it names: read, set and reset a bucket, switch a CRUD route off and on, and reload the configuration's buckets and routes, all while the mock runs ([#1100](https://github.com/Kuestenlogik/Bowire/issues/1100)).

| Request (under `/__bowire/mock/`) | Answer |
|---|---|
| `GET buckets` | each bucket with its id property, `kind` (`array` or `object`) and how many records it holds now |
| `GET buckets/{name}` | the bucket's content |
| `PUT buckets/{name}` | the content replaced: an array of records, or one object for an object bucket; anything else is a 400 and changes nothing |
| `POST buckets/{name}/reset`, `POST buckets/reset` | one bucket, or every bucket, back at its seed |
| `GET routes` | each route with its bucket and whether it is on |
| `POST routes/enabled` | `{ "path": "/api/todos", "enabled": false }`: a route that is off answers nothing, so its requests go on to the recording or schema |
| `POST reload` | the buckets and routes of the `--mock-config` file read again; unchanged buckets keep their data, a route that was off stays off |

This is the mock's control surface, so it answers only to a mock started with `--control-token` and only to requests that carry `X-Bowire-Mock-Token`. Reload takes buckets and routes; field overrides and rules are built into the mock when it starts and change on a restart.

The same operations from the other surfaces:

```bash
bowire mock --mock-config backend.json --port 5300 --control-token s3cret
bowire mock-data buckets --url http://localhost:5300 --control-token s3cret
bowire mock-data set todos --file known-state.json --url http://localhost:5300 --control-token s3cret
bowire mock-data disable /api/todos --url http://localhost:5300 --control-token s3cret
bowire mock-data reset --url http://localhost:5300 --control-token s3cret     # every bucket
```

- **Mocks rail** — the **Data and CRUD routes** card shows, per bucket, how many records it holds now, **Show data**, **Reset** and a **Route on** switch, plus **Reset all data**. It goes through `/api/mocks/{mockId}/data/…`, the same operations behind the workbench instead of a control token.
- **MCP** — `bowire.mock.data` with `action` `buckets`, `get`, `set`, `reset`, `reset-all`, `routes`, `enable-route`, `disable-route` or `reload`, for a mock started with `bowire.mock.start`.

## Latency and faults per route

`--chaos` and `--faults` act on the whole mock, or on requests no stub matches. `routeFaults` gives single routes their own latency and fault, in the configuration, so they travel with it to the CLI, MCP and the workbench ([#1101](https://github.com/Kuestenlogik/Bowire/issues/1101)):

```json
{
  "routeFaults": [
    { "service": "Orders", "method": "listOrders", "latency": { "distribution": "normal", "meanMs": 400, "stdDevMs": 100 } },
    { "crudRoute": "/api/todos", "httpMethod": "POST", "kind": "error", "errorStatusCode": 503, "rate": 0.2 },
    { "crudRoute": "/api/todos", "kind": "partial-response", "partialBytes": 64 }
  ]
}
```

- **The route** — a step by `service` and `method` (as `fieldOverrides` name it; `"*"` or absent is any, so conditional-rule variants of the step are covered too), or a CRUD route by `crudRoute`, its collection and its records alike. Not both. `httpMethod` narrows either to one verb.
- **The fault** — the fields of a [fault rule](mock-server.md): `kind` (`latency-only`, the default, `error`, `partial-response`, `connection-drop` or `malformed-response`), `rate` (0..1, default 1), `errorStatusCode` (default 503), `partialBytes` (default 1024), `partialFrames`, and `latency` (`fixed` `valueMs`, `uniform` `minMs`..`maxMs`, `normal` `meanMs`/`stdDevMs`, `exponential` `meanMs`). The latency applies on every request to the route, the kind at its rate.
- **Order** — the first entry that covers a request applies. For a step, it wins over the `--faults` rules; `--chaos` still applies first, as before. A CRUD route takes only its own entry.
- **Checks** — an entry that names no route, both kinds of route, a CRUD route the configuration does not declare, an unknown kind or distribution, or a rate outside 0..1 is refused, at start or on apply, before anything changes.

In the Mocks rail, the **Route faults** card edits the entries of any running mock; **Apply** takes them live and saves them with the configuration. Reload (`POST reload`, `bowire mock-data reload`) reads them again with the buckets and routes. Each injection is in the request log, as for the mock-wide rules.

## Not yet

- The auth gate covers HTTP/WebSocket replay only; the plugin transports (MQTT, DIS, …) are not gated.
- Flow capture runs the login chain **once** at capture time and stores the resulting token; it does not auto-refresh an expired token — re-run the capture when it expires.
- The workbench schema-mock picker offers OpenAPI + GraphQL (paste); protobuf needs a binary `FileDescriptorSet`, reachable via `POST /api/mocks` with `schemaPath`. Conditional rules + overrides apply to the REST (OpenAPI) schema-mock path only.
- Overriding a field *to* JSON `null` (or removing it) is not expressed — a `null` value is treated as "no override".
- Reloading a running mock takes the configuration's buckets, routes and route faults, not its field overrides and rules; those change on a restart.
