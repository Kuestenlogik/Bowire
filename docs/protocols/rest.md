---
title: REST
summary: 'The Kuestenlogik.Bowire.Protocol.Rest plugin lets Bowire browse and exercise REST APIs alongside gRPC, SignalR, SSE, and MCP.'
---

# REST / OpenAPI

The `Kuestenlogik.Bowire.Protocol.Rest` plugin lets Bowire browse and exercise REST APIs alongside gRPC, SignalR, SSE, and MCP. Together with [Authentication](../features/authentication.md), [Workspaces](../features/workspaces.md), [Request Chaining](../features/response-chaining.md), and [Performance Graphs](../features/performance.md), it makes Bowire a single tool for testing every kind of HTTP-based API in your stack.

## Two discovery modes

The REST plugin discovers endpoints in **two completely different ways** depending on how Bowire is hosted:

| Mode | How | Cost |
|------|-----|------|
| **Embedded** | Reads the OpenAPI document the host generates, in-process; without one, the host's `IApiDescriptionGroupCollectionProvider` | No HTTP |
| **URL** | Fetches the **exact** OpenAPI 3 / Swagger 2.0 document the user provides | One HTTP GET + one parse |

When the plugin is loaded inside an ASP.NET Core process via `app.MapBowire()`, embedded discovery wins automatically. URL discovery is only used when no service provider is available -- typically the standalone `bowire` CLI tool pointed at a remote server.

### What embedded discovery reads

1. **The host's OpenAPI document**, when the host registers a generator (`AddOpenApi()`, Swashbuckle, NSwag) and references an OpenAPI adapter package. Bowire asks the generator for the document in-process and reads it the way it reads an uploaded one. The host does not have to publish the document: `MapOpenApi()` is not needed for this. What you see is what the host publishes: property names after the JSON naming policy, schemas after your transformers, examples and descriptions.
2. **ApiExplorer plus the CLR types**, otherwise. Bowire walks the endpoint metadata and reflects over the body types. That yields the shape the types have, which is close to the document and not the same: no examples, no schema transformers, property names camel-cased from the CLR names whatever the host serialises.

The adapter is the package that parses OpenAPI for the REST plugin. For ASP.NET Core's own `AddOpenApi()`, which is built on Microsoft.OpenApi 2.x, that is `Kuestenlogik.Bowire.Protocol.Rest.OpenApi2`:

```bash
dotnet add package Kuestenlogik.Bowire.Protocol.Rest.OpenApi2
```

Without an adapter, or if the generator throws, discovery falls back to ApiExplorer.

Two things look different when the document is the source. An endpoint without a tag is listed under the tag the generator gives it (ASP.NET Core uses the application name) where ApiExplorer discovery says `Default`. An operation without an `operationId` is named from its verb and path; give it one with `.WithName("GetTodo")`.

## Embedded discovery

Drop the REST plugin into a Minimal API or controller-based host and you're done. No configuration:

```csharp
using Kuestenlogik.Bowire;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();   // optional: with it and an adapter package, the document is the source

var app = builder.Build();

app.MapGet("/todos/{id:int}", (int id) => Todos.Get(id))
    .WithName("GetTodo")
    .WithTags("Todos")
    .WithSummary("Get a todo by id")
    .WithDescription("Returns 404 if not found.");

app.MapBowire();  // <-- the REST plugin discovers all endpoints automatically
app.Run();
```

What gets extracted from the host:

| Bowire field | Source |
|---------------|--------|
| Service name | First `.WithTags()` value, or `[Tags]` attribute, or `ApiDescription.GroupName`, or `"Default"` |
| Method name | `.WithName(...)`, or sanitized `verb_path` |
| HTTP method + path | `ApiDescription.HttpMethod` + `RelativePath` (route constraints stripped) |
| Path / query / header / body params | `ParameterDescription.Source` (`BindingSource.Path`/`Query`/`Header`/`Body`) |
| Body fields | Walked from the body parameter's CLR type properties (one Bowire field per property) |
| Required | `ParameterDescription.IsRequired` |
| Summary | `IEndpointSummaryMetadata` (set by `.WithSummary(...)`) |
| Description | `IEndpointDescriptionMetadata` (set by `.WithDescription(...)`) |

Route constraints inside path templates are stripped automatically: `/users/{id:int}` becomes `/users/{id}` and matches the parameter name `id`.

## URL discovery

For standalone usage, point Bowire at the **exact OpenAPI document URL** -- not the API root, not a guess. The plugin makes one HTTP GET, parses the document, and reads `servers[0].url` from the spec for the actual API base URL where requests will be sent.

```bash
bowire --url=https://api.example.com/openapi.json
```

If the spec has no `servers` block, the plugin falls back to the doc URL's origin (e.g. `https://api.example.com` from the example above). For specs that declare relative server URLs (`{ "url": "/v2" }`), Bowire resolves them against the doc URL.

**There is no path probing.** If you typed the wrong URL, Bowire won't try `/swagger.json` or `/openapi.yaml` to "find it for you" -- you'll get a clear "no services discovered" message and you can correct the URL. This avoids the brittle, surprising behavior where a slightly-wrong URL silently picks up a stale schema cached at a different path.

The plugin handles JSON and YAML transparently and accepts both OpenAPI 3.x and Swagger 2.0 documents, courtesy of `Microsoft.OpenApi.Readers`.

## What's in the form

Each REST method shows the same form-based or raw-JSON editor as gRPC methods. Fields are annotated with **source badges** so you can tell at a glance whether a value goes into the URL path, the query string, an HTTP header, or the request body:

| Source | Color | Example |
|--------|-------|---------|
| `path` | orange | `id` in `/users/{id}` |
| `query` | blue | `?tag=work` |
| `header` | purple | `X-Api-Key` |
| `body` | green | JSON request body fields |

Required parameters get a red asterisk and the operation summary appears under the method name in the request pane header. Deprecated operations are struck through and tagged with `DEPR` in the sidebar.

## Invocation

`RestInvoker` reconstructs the HTTP request from the form values:

1. **Path parameters** are URL-encoded and substituted into `{name}` placeholders in the path template
2. **Query parameters** are appended as `?key=value&...` (arrays expand to repeated params)
3. **Header parameters** become request headers
4. **Body fields** are serialized as a single JSON document and sent with `Content-Type: application/json`. A `Content-Type` header you set yourself replaces that label, for example `application/merge-patch+json`. In a freeform request the same header labels whatever body you typed, so a form body goes out as `application/x-www-form-urlencoded` and XML as `application/xml`; without the header the body is labelled `application/json`
5. **Auth helper headers** from the active environment are merged in (manual metadata wins on case-insensitive collisions)

Verbs that don't carry a body (`GET`, `HEAD`, `DELETE`, `OPTIONS`, `TRACE`) skip body serialization even if you filled in body fields. The HTTP status code is mapped onto Bowire's existing color-coded status names so 2xx is green, 4xx is yellow, and 5xx is red in the action bar.

## Auth, environments, chaining, and benchmarks

The REST plugin doesn't reimplement any of these features -- they Just Work because they live one layer above the protocol plugin. You get:

- **[Authentication](../features/authentication.md)** -- Bearer / Basic / API Key / JWT / OAuth 2.0 (client_credentials, authorization_code+PKCE), AWS Sig v4, **mTLS** (PEM client cert + optional CA bundle), and a **per-environment cookie jar** for `POST /login` → `GET /me` flows
- **[Workspaces](../features/workspaces.md)** -- per-workspace variables substituted into URL, headers, body
- **[Request Chaining](../features/response-chaining.md)** -- `${response.path}` from a previous REST response feeds into the next
- **[Console / Log View](../features/console.md)** -- chronological stream of REST calls
- **[Performance Graphs](../features/performance.md)** -- benchmark any unary REST endpoint with histogram + timeline

### mTLS

When the active environment carries an mTLS auth helper, the JS layer ships the PEM material as a `__bowireMtls__` metadata marker. `RestInvoker` parses it via the shared `Kuestenlogik.Bowire.Auth.MtlsConfig` (same code path the gRPC, WebSocket, SignalR, and Kafka plugins use) and creates a per-call `HttpClient` whose `HttpClientHandler` carries the client certificate plus an optional CA bundle. The marker is stripped from headers before the wire call, so the secret material never reaches the server as a regular header.

### Cookie jar

Mark a request with the `__bowireCookieEnv__` marker (the active environment id) and the call goes through a per-env `CookieContainer` instead of a stateless `HttpClient`. Subsequent requests against the same origin replay the cookies the server set — useful for sessions that depend on a `Set-Cookie: session=…` from `POST /login`. The container is in-memory only (process restart = logged out), and the workbench has a "Clear cookies" button per environment.

mTLS and cookie-jar mode compose: when both markers are present on a single request, the `CookieContainer` is attached to the same `HttpClientHandler` that already carries the client cert.

## Multipart / form-data

`multipart/form-data` operations are first-class. OpenAPI discovery walks request body content types and tags the operation as multipart when one of `multipart/form-data` or `application/x-www-form-urlencoded` is declared. Each schema property becomes one form field; `type: string, format: binary` properties become file inputs.

In the request form, file fields accept either:

- a plain base64 string (filename stays empty on the wire), or
- an object `{ "filename": "photo.jpg", "data": "<base64>" }` to set the filename hint.

`RestInvoker` builds a `MultipartFormDataContent` body from those parts: text values become `StringContent`, binary values become `StreamContent` with the supplied filename. The `Content-Type` boundary header is set automatically.

## Multi-URL

Bowire accepts any number of `--url` flags so you can test microservices across multiple hosts in a single session:

```bash
bowire --url=https://users.example.com:50051 \
        --url=https://orders.example.com/openapi.json \
        --url=https://chat.example.com/notifications
```

Each URL is fetched independently. Every protocol plugin tries each URL — the matching one wins for that URL. The discovered services are merged into a single sidebar list, each tagged with its **origin URL** so invocations route back to the right host. You can also add and remove URLs in the sidebar at runtime when not running in locked mode (via the `+ Add URL` / `Refresh` controls under the URL list). Per-URL status dots show which discoveries succeeded.

The URL list is persisted in browser `localStorage` so user-added URLs survive reloads. In locked mode (when URLs come from `--url` flags), the list is read-only.

## Local schema upload

Don't have a running server but you do have an OpenAPI doc on disk? Drop it on **Upload schema files** in a workspace's **Sources**. A `.json`, `.yaml` or `.yml` file that is neither AsyncAPI nor OpenRPC is stored as OpenAPI and read by this plugin during discovery, through `Microsoft.OpenApi.Readers`. Its services are listed with the file name as their origin. [Schema files](../features/schema-files.md) lists every format the drop zone takes and how a file's format is decided.

Upload also works programmatically:

```bash
# Standalone CLI — endpoints land at the root (empty prefix).
curl -X POST "http://localhost:5080/api/schema/upload?name=customers.yaml" \
     --data-binary @./customers.yaml

# Embedded mode — prefix the host's MapBowire mount-point (default `/bowire`).
# curl -X POST "http://localhost:5001/bowire/api/schema/upload?name=customers.yaml" …
```

`/api/openapi/upload` takes the same body and skips the format check: what it is sent is stored as OpenAPI.

## Schema-aware nested body editing

In embedded mode, complex CLR body types are walked recursively into nested message fields. So a `CreateOrder` parameter with a `ShippingAddress` property of type `Address { Street, City, Zip }` shows up in the form as a nested `shippingAddress` block with three sub-fields, not as a flat raw JSON dump. Arrays of complex types become repeated message fields. Recursion depth is capped at 4 to keep cyclic types from blowing up the field tree.

OpenAPI URL discovery handles the same case via `OpenApiDiscovery.SchemaToMessage` which has always been recursive.

## Deprecation detection

For embedded mode, Bowire reads `[Obsolete]` attributes on Minimal API delegates and controller actions and surfaces them as `Deprecated = true`. Deprecated methods get a strikethrough name and a `DEPR` badge in the sidebar, plus a `DEPRECATED` label in the request pane header. URL discovery already used the OpenAPI document's `deprecated` field — both paths now produce the same result.

## What's still missing

Tracked on the [roadmap](https://github.com/Kuestenlogik/Bowire/blob/main/ROADMAP.md):

- Code snippet export (curl, python, JavaScript)

## Try it with a public endpoint

If you'd rather poke at a real-world API before standing up your own host, these public endpoints serve well-known OpenAPI specs and accept anonymous calls. Pass any of them as `--url` to the standalone tool, or add them via the **Sources** rail in the workbench:

| Use case | URL | Notes |
|----------|-----|-------|
| OpenAPI 3 discovery | `https://petstore3.swagger.io/api/v3/openapi.json` | The canonical Petstore — GETs, POSTs, path + query + body params, auth-protected endpoints |
| Swagger 2 discovery | `https://petstore.swagger.io/v2/swagger.json` | The older Petstore for backwards-compat testing |
| Schema-free Freeform | `https://jsonplaceholder.typicode.com` | `/posts`, `/users`, `/comments` — fast, deterministic; ideal for recording / replay |
| Schema-free Freeform | `https://dummyjson.com` | `/products`, `/auth/login` (Bearer-token roundtrip), `/users` with pagination |
| Schema-free Freeform | `https://reqres.in/api` | `/users?page=1`, `/login` — small, deterministic test fixtures |
| Latency / status probes | `https://httpbin.org` | `/get`, `/post`, `/status/{code}`, `/delay/{n}` — perfect for the Benchmarks rail mode |

`httpbin.org/delay/{n}` returns after exactly *n* seconds; combine it with the Benchmarks rail's concurrency setting to see p50/p95 behaviour change as you fan out. `httpbin.org/status/500` produces a deterministic error stream for testing your error-handling assertions.

> These are third-party services that may rate-limit, slow down, or disappear without notice. Treat them as convenience for getting started — for sustained testing, run the [combined REST sample](https://github.com/Kuestenlogik/Bowire/tree/main/samples/Kuestenlogik.Bowire.Sample.Rest) locally.

## Sample

[`samples/Kuestenlogik.Bowire.Sample.Rest`](https://github.com/Kuestenlogik/Bowire/tree/main/samples/Kuestenlogik.Bowire.Sample.Rest) is a combined "server + embedded workbench" sample: one Minimal API host with a .NET 10 native OpenAPI document, backed by an in-memory pet store (`GET /pets`, `GET /pets/{id}`, `POST /pets`, `DELETE /pets/{id}`). It calls `app.MapBowire("/bowire")`, so a single project demonstrates both ways Bowire meets a REST service. Run it:

```bash
dotnet run --project samples/Kuestenlogik.Bowire.Sample.Rest
```

The server listens on <http://localhost:5181> (OpenAPI at `/openapi/v1.json`), and you can drive it either way:

- **Embedded** — open <http://localhost:5181/bowire>; the pet-store operations are already in the Sources rail via embedded discovery, no configuration needed.
- **Separate** — point the standalone tool at the same server with `bowire --url rest@http://localhost:5181`.
