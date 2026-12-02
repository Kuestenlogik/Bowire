---
# The release's `#` heading. A sentence about this delivery, not the version.
title: A mock that stands in for the backend, scripts that send requests of their own, and who sent what to whom
version: 2.12.0
---

2.12 is the release for working without the real backend. A mock keeps state now: buckets of JSON with CRUD routes over them, derived from an OpenAPI schema if you like, latency and faults per route, an admin API a test drives, and a GitHub Action that runs it as a service of a CI job. Scripts live in the workspace, run on flow steps, in `bowire call` and in MCP, and may await a request of their own. A stream reads as a sequence diagram of who sent what to whom, and reaches an agent as an MCP tool that answers with a bounded sample. Viewers open beside the answer and can open another method with its request filled in, and on Linux Bowire gets its tray item.

## Highlights

<!-- Add a section per landed feature as the work merges. Pattern —
note the example heading is indented so the placeholder detector in
release.yml (which counts lines matching `^### `) does not mistake this
template for a filled-in body:

  ### <headline> (#issue)
  <2-4 sentences>
-->

### A viewer says where it opens (#1084)
An extension's viewer declares `defaultLayout: 'tab' | 'split-horizontal' | 'split-vertical'`.
A viewer without a split opens as a tab next to the answer's JSON tab, for unary answers as for streams, instead of below the answer.
The map declares its split itself, and the user's tab/split toggle per method still wins.

### A widget can offer actions (#1083)
A viewer's `ctx.workbench.open({ protocol, service, method, body })` opens another method in a new request tab with its request filled in, and the user runs it.
A widget can now act on what it shows, for example watch an actor's messages from the actor tree.
A method the workbench does not list is refused with a toast.

### A mock that remembers: data buckets and CRUD routes (#1096)
The mock configuration can now declare buckets, JSON that requests change, and CRUD routes over them, so a `POST` followed by a `GET` returns what was just created, until the mock restarts.
Collection reads filter (`field_op=value`), sort and page, with `X-Total-Count` and `X-Filtered-Count`; new records get the next numeric id or a UUID.
`bowire mock --mock-config backend.json` runs on such a configuration alone; with a recording or schema, the CRUD routes answer first.
The Mocks rail starts a mock from a pasted configuration and edits any running mock's buckets and routes live, keeping the data of a bucket that did not change; MCP `bowire.mock.start` takes `mockConfig`, and `POST /api/mocks` a `config` (#1097).
`--derive-buckets` turns the resources an OpenAPI schema makes obvious (a list path and an item path under it over the same shape) into buckets with CRUD routes, seeded with records of that shape, in the CLI, the Mocks rail and MCP (#1098).
While the mock runs, a test reads, sets and resets its buckets, switches routes off and on and reloads the configuration's buckets and routes: under `/__bowire/mock/*` behind the control token, with `bowire mock-data`, in the Mocks rail and through MCP `bowire.mock.data` (#1100).
A route can carry its own latency and fault in the configuration's `routeFaults`: a step by service and method, or a CRUD route by its path, for every verb or one. It wins over the mock-wide fault rules and is edited in the Mocks rail's **Route faults** card (#1101).
`--seed` (or `seed` in the configuration) makes `{{uuid}}`, `{{random}}` and `{{faker.*}}` follow from the seed and the request, so a mock in CI answers byte-identically across runs; the tokens, `{{request.*}}` included, also work in field overrides and rule responses, and faker knows addresses, phone numbers, companies, ids and date-times (#1099).
The **bowire-mock** GitHub Action runs the mock as a service of a CI job: it starts `bowire mock` from a recording, schema or configuration, waits for its ready line, hands on `url` and `port`, and stops it when the job ends (#1102).

### Who sent what to whom: the sequence view (#1048)
A stream whose frames name a sender and a recipient can now be read as a sequence diagram: lifelines per party, an arrow per message, and a reply paired with its request and the time between them.
The new semantic kinds `message.sender`, `message.recipient`, `message.correlation` and `message.role` come from a plugin's hints, a built-in detector or a right-click; the Akka.NET tap names them.
Parties can be hidden, rows zoomed, the view paused while the stream runs on; only the rows in sight are drawn.
For extension authors: `pairing.optional` names kinds a viewer uses when they are there, and `ctx.method` says which method a viewer was mounted for.
A recorded stream draws too: a streaming step in the Recordings rail shows its frames in the response pane, with every viewer they call for and the recording's own times, whether or not the method is reachable now (#1095).

### Streams as MCP tools, sampled (#1088)
The MCP adapter now offers a server-streaming method as a tool too, so an agent can look at a plugin's live events, not only call its unary methods.
A call returns the frames that arrive until `_maxFrames`, `_durationMs` or the end of the stream, whichever comes first.
Defaults and caps come from `BowireMcpAdapterOptions` (`DefaultSampleWindow`, `MaxSampleWindow`, `MaxSampleFrames`), so no stream runs on into a model's context.
A tool's input schema now spells out nested messages with their own fields, and enums with their value names (#1090), so an agent sees the shape it has to send instead of a bare object.

### SOAP snippets (#1064)
Code export offers curl, Python (requests), C# (HttpClient) and PowerShell for SOAP, sending the envelope the SOAP plugin builds from the WSDL with the content type of the SOAP version and `SOAPAction`. A plugin that builds its own requests can now prepare one without sending it (`IBowireRequestPreview`, `POST /api/invoke/prepare`).

### GraphQL scaffolds in Go and Rust (#1070)
`bowire scaffold --protocol graphql` now writes its stub in Go too, on graph-gophers/graphql-go resolving the embedded `schema.graphql`, and in Rust, on async-graphql with axum, so GraphQL comes in all five languages REST and gRPC do; `scripts/scaffold/verify.mjs` runs both smoke tests green.

### Scripts on flow steps (#1058)
A flow's request step carries a pre-request and a post-response script, edited in the step panel with the Scripts tab's `ctx`; the workbench's flow runner and `bowire test` run them alike, with the flow's environment as `ctx.env` and `ctx.vars.captured` shared across the run. Every script gets more checks (`ctx.assert.exists`, `contains`, `match`, `greater`, `less`, `type`, `fail`), log levels (`ctx.log.warn(...)` and its siblings) and `ctx.version`, alike in the workbench and `bowire test` (#1061).

### MCP Apps, run and replayed (#1071)
A flow step runs the MCP App its tool shows, with the call's input and result, and expects a message from it (`tools/call` with given arguments, say); a step that fails lists what the app sent. `bowire test` runs the app in a headless Chromium (Chrome, Edge or Chromium on the machine, or `Bowire:Browser:Path`), `--app-browser headed` shows it; the workbench's flow runner runs it in its own browser. The recorder keeps an app session with its tool call, and the Recordings rail replays it with the server stopped, answering the app from the recording.

### A method's scripts, wherever it is called (#1059)
The Scripts tab saves into the workspace's `scripts.json` (in a git-native workspace's checkout, so a clone carries them), and scripts kept in the browser before move there on the first open. `bowire call --workspace-id <id>` runs a method with them, `--pre-script` / `--post-script` run a file instead and `--no-scripts` none; a failing script ends the call with exit code 2. MCP `bowire.invoke` takes `workspaceId` and `scripts`, and answers with `scriptError` and `scriptLog`.

### The tray item on Linux (#1073)
Started from the application menu, Bowire puts its icon in the panel's notification area as a StatusNotifierItem (KDE, Xfce, Cinnamon, MATE, LXQt, GNOME with the AppIndicator extension): click it to open the workbench, or open its menu for **Open Bowire**, **Start at login** (an XDG autostart file) and **Quit**. The desktop entry runs `bowire --tray` (`Bowire:Tray`); a desktop without a StatusNotifierWatcher runs Bowire as before, without the icon. `BowireTrayOptions.LoginEntry` takes any `ILoginEntry`, of which `XdgAutostart` is the Linux one.

### Scripts may await a request of their own (#1111)
`await ctx.sendRequest({ url, method, headers, body })` — or `{ protocol, serverUrl, service, method }` for any other plugin — sends a request from a pre-request or post-response script and continues with its answer: a login that is not one of the built-in auth types, a lookup the call needs. It goes the way every call goes (`/api/invoke` in the workbench, the plugins in `bowire test`, `bowire call` and MCP `bowire.invoke`), up to `Bowire:Scripting:MaxRequests` per script; waiting does not count against the time limit. Variables gain scopes: `ctx.vars.request` from a call's pre-request to its post-response script, `ctx.vars.collection` stored with the collection or flow, `ctx.vars.environment` beside `ctx.env`. `ctx.version` is 3. Both engines run scripts as async functions; QuickJS and Jint settle their promises natively, so the workbench's sandbox stays the same size.

### Fixes
- Editing a SOAP request no longer asks the server to prepare its envelope on every keystroke: the Code tab builds its snippet only while it is open (#1115).
- Bowire started from the home directory, as a desktop launcher starts it, or from a large checkout listens at once again: the hosts it builds no longer watch the working directory and everything below it for configuration changes, which took minutes (#1114).
- A standalone workbench started with `--url` no longer logs a 502 from `/api/services` on every load: the url-less discovery request answers an empty list, as the configured URLs are discovered by their own requests (#1113).
- A text box the workbench builds shows its text again (the flow step body, the Scripts tab editors, benchmark and intercept bodies, GraphQL query and variables): its value was set as an attribute a textarea ignores (#1110).
- A schema mock started from the CLI or MCP with `--mock-config` applies the configuration's conditional rules, not only its field overrides (#1109).
- The dropdowns of the Mocks rail's fault editors keep their value when the card renders again, instead of going blank (#1107); the fault-injection card counts its rules in the workbench's language (#1108).
- The `auth` block of a mock configuration guards a mock started with `bowire mock --mock-config` or MCP `bowire.mock.start mockConfig`, not only one started from the workbench; an auth recording it names is resolved first, and `--require-auth` together with an auth block is a usage error (#1103).
- MCP `bowire.mock.start` starts a schema mock: `bowire mcp serve` now hands the loaded plugins' mock schema sources to the tool, which before failed every `schema`, `grpcSchema` and `graphqlSchema` start with "No IBowireMockSchemaSource registered" (#1105).
- The effective annotations of a method include a plugin's schema hints the first time the method is called, not only once another layer has seen it (#1082). `IAnnotationStore` gains `EnumerateEffective(service, method)`, with a default for other implementations.
- A viewer no longer disappears when the appearance switches between light and dark (#1085).
- A stream or channel in the second pane of a split work area follows new messages again, and scrolling its list pauses and resumes following as in the first pane (#1092). Lists that messages keep arriving in show a visible scrollbar.
- A viewer in the second pane of a split work area mounts, and maximize and Esc act on the viewer's own pane (#1093).
- A plugin's schema hints reach the annotations in a host that maps Bowire (#1094).
- The MCP adapter offers the plugins of its own host, not those of whichever Bowire host in the process mapped last (#1089). `AddBowire` registers a `BowireHostRegistry` that `MapBowire` fills.

## Dependencies

`OpenTelemetry.Exporter.OpenTelemetryProtocol` moves to 1.21.0. The Linux tray item brings `Tmds.DBus.Protocol` 0.95.2 into the desktop host, which speaks D-Bus to the panel with it.

## Breaking changes

<!-- Each change has been on a back-compat ramp through the prior minor
and is removed in this release. Add a section per breaking change, with
the migration path. -->

### `bowirew.exe` is gone (#1076)
`bowire.exe` is now the one executable for the terminal and the desktop. Its manifest asks Windows for no console when it starts outside one (`consoleAllocationPolicy`), so the Start-menu entry and the desktop icon start it directly and show the notification-area icon as before; in a terminal nothing changes. On Windows older than 11 24H2 a console window flashes briefly at a desktop start.

Migration: the MSI's shortcuts point at `bowire.exe`. A **Start at login** entry 2.11 wrote for `bowirew.exe` moves to `bowire.exe` the next time Bowire starts from the desktop; until then, start it once from the Start menu. A shortcut or script of your own that names `bowirew.exe` should name `bowire.exe`.
