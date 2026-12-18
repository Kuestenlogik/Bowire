---
title: Pre-request and post-response scripts
summary: 'Change a request before it goes out and check the response after it comes back, with a small JavaScript API, in the workbench and in bowire test alike.'
---

# Pre-request and post-response scripts

A method can carry two scripts, written in its **Scripts** tab:

- the **pre-request script** runs before the request goes out and may change it: sign a header, add a query parameter, rewrite the body;
- the **post-response script** runs after the response arrives and reads it: check it, keep a value for the next request, write a log line.

Both are JavaScript with one object in scope, `ctx`. The same script runs in the workbench and under `bowire test`, with the same `ctx` and the same outcome.

## The `ctx` object

Available in every script:

| Member | What it does |
|---|---|
| `ctx.env.get(name)`, `ctx.env.set(name, value)`, `ctx.env.keys()` | Read the environment; `set` writes the value into it, so later requests see it. |
| `ctx.vars.captured` | An object scripts share across the requests of a session or a run. |
| `ctx.vars.request` | An object that lives from a call's pre-request script to its post-response script ([#1111](https://github.com/Kuestenlogik/Bowire/issues/1111)). |
| `ctx.vars.collection` | An object stored with the collection or flow the call belongs to, kept from run to run in the workbench. `bowire test` starts from what is stored and does not write it back. |
| `ctx.vars.environment` | `ctx.env`, under its scope's name. |
| `await ctx.sendRequest({...})` | A request of the script's own, before or after the call (below). |
| `ctx.assert.ok(value, message)`, `equal(actual, expected, message)`, `notEqual`, `deepEqual` | Stop the script with a failure. |
| `ctx.assert.exists(value)`, `contains(haystack, needle)`, `match(value, pattern)`, `greater(actual, limit)`, `less(actual, limit)`, `type(value, 'string' \| 'number' \| 'boolean' \| 'object' \| 'array' \| 'null' \| 'undefined')`, `fail(message)` | More checks ([#1061](https://github.com/Kuestenlogik/Bowire/issues/1061)), each with an optional message last; a failure names the value it saw. `contains` looks into a string or an array. |
| `ctx.log(...)`, `ctx.log.debug/info/warn/error(...)` | A line in the script's log, with its level; objects are written as JSON. |
| `ctx.version` | The version of this surface: `2` since #1061, `3` since #1111. A member added later raises it; none is taken away. |
| `ctx.protocol`, `ctx.service`, `ctx.method` | What the request is. |

What the request looks like depends on its protocol:

| Protocol | Pre-request | Post-response |
|---|---|---|
| REST, GraphQL, SSE, SignalR, OData, JSON-RPC | `ctx.request.url`, `.method`, `.body`, `.headers.get/set/delete/has/keys`, `.query.get/set/delete/has/keys` | `ctx.request` (read-only), `ctx.response.body`, `.status`, `.durationMs`, `.headers`, `.json()` |
| gRPC | `ctx.metadata.get/set/delete/has/keys`, `ctx.deadline.setSeconds(n)`, `ctx.request.body` | `ctx.metadata` (read-only), `ctx.response.metadata`, `.json()` |
| MQTT | `ctx.publish.qos`, `.retain`, `.topic`, `ctx.request.body` | `ctx.publish` (read-only), `ctx.response` |
| WebSocket, Socket.IO | `ctx.request.body` | `ctx.response` |

A gRPC script's `ctx.deadline` is the call's deadline, not a header. `ctx.deadline.getSeconds()` reads the deadline the call was given (`bowire call --deadline-ms`, the MCP tool's `deadlineMs`; `0` for none), and `ctx.deadline.setSeconds(n)` replaces it: the call goes out with that deadline, and the gRPC plugin sends it as `grpc-timeout` (or `Connect-Timeout-Ms` over Connect). A value that is not a positive number is ignored. The workbench, `bowire call` and `bowire.invoke` over MCP pass it on; `bowire test` and flows call the plugin without a deadline.

```js
// Pre-request: sign the request with a key from the environment.
var sig = ctx.env.get('apiKey') + ':' + ctx.request.method;
ctx.request.headers.set('X-Signature', sig);

// Post-response: check the response and keep the id for the next request.
var order = ctx.response.json();
ctx.assert.equal(ctx.response.status, 'OK');
ctx.vars.captured.orderId = order.id;
```

## A request of the script's own

A script may send a request of its own and wait for the answer — a login that is not one of the built-in auth types, a lookup the call needs, a check after it. Scripts may `await`:

```js
// Pre-request: log in, then send the call with the token.
var login = await ctx.sendRequest({
    url: ctx.env.get('authUrl') + '/token',
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: { user: ctx.env.get('user'), password: ctx.env.get('password') }
});
ctx.assert.equal(login.status, '200', 'login');
ctx.request.headers.set('Authorization', 'Bearer ' + login.json().access_token);
```

A request by `url` is an HTTP request (`method` defaults to `GET`; a `body` object is sent as JSON). Any other protocol is named like a call: `{ protocol: 'grpc', serverUrl, service, method, body, headers }`. The answer has `status`, `body`, `headers`, `durationMs` and `json()`; a request that could not be made at all fails the script with the reason.

The request takes the path every call takes: in the workbench the invoke rpc (`POST /api/v1/invoke`), which the server holds to its target policy (recording and redaction are the workbench's, done in the browser, not by the server); in `bowire test` and `bowire call` the loaded protocol plugins; over MCP the same plugins, held to the tool's allowlist. A script may send up to `Bowire:Scripting:MaxRequests` of them (10). The time limit counts the script's own running, not the wait for an answer.

## In `bowire test`

**Export collection** in the Tests tab writes the method's scripts into the test collection, next to its assertions:

```json
{
  "name": "Create order",
  "service": "Orders",
  "method": "Create",
  "messages": ["{\"item\": \"x\"}"],
  "preScript": "ctx.request.headers.set('X-Signature', ctx.env.get('apiKey'));",
  "postScript": "ctx.assert.equal(ctx.response.json().state, 'open');",
  "assert": [ { "path": "status", "op": "eq", "expected": "OK" } ]
}
```

`bowire test` runs them as the workbench does:

- The pre-request script changes the request that goes out. If it throws or an assertion in it fails, the call is not made and the test fails with the script's message.
- The post-response script reads the response. Its failure fails the test like a failed assertion, listed as `post-response script`.
- `ctx.env.set` carries a value to the tests after it, and `ctx.vars.captured` is shared by every test of the run.
- `ctx.log` lines are printed under the test.

The request steps of a [flow](flows.md#request-req) carry the same two scripts (`preScript`, `postScript` on the step), and `bowire test` on a flow runs them the same way: a failure fails the step with its message, `ctx.env` is the flow's environment and `ctx.vars.captured` is shared by the steps of the run ([#1058](https://github.com/Kuestenlogik/Bowire/issues/1058)).

## Where a method's scripts are kept

The scripts written in the Scripts tab belong to the workspace. They are saved in its `scripts.json`, next to `flows.json` and `collections.json`: under the workspace's folder, or in the checkout of a git-native workspace, where a clone carries them ([#1059](https://github.com/Kuestenlogik/Bowire/issues/1059)). The file is keyed by `service::method`:

```json
{
  "scripts": {
    "Orders::Create": {
      "preScript": "ctx.request.headers.set('X-Signature', ctx.env.get('apiKey'));",
      "postScript": "ctx.assert.equal(ctx.response.json().state, 'open');"
    }
  }
}
```

The workbench reads and writes it through `GET` / `PUT /api/scripts?workspaceId=…`. Scripts saved by an earlier version, which kept them in the browser only, move into the file the first time the workspace opens.

## In `bowire call` and over MCP

A single call runs the scripts of its method when it names the workspace:

```bash
bowire call Orders/Create --url rest@https://api.example.com -d '{"item":"x"}' --workspace-id team
```

- `--workspace-id` takes the id `bowire workspace list` shows; `Bowire:Call:WorkspaceId` in configuration sets it for every call.
- `--pre-script file.js` / `--post-script file.js` run a script from a file instead of the workspace's.
- `--no-scripts` runs the call without any.

The pre-request script shapes the request that goes out; the post-response script runs after the response is printed. Its `ctx.log` lines go to standard error, so standard output stays the response. A failure in either script (an assertion among them) ends the call with exit code 2 and the script's message.

The MCP tool `bowire.invoke` takes the same `workspaceId`, and `scripts: false` to run none. Its answer carries `scriptError` and `scriptLog` beside the response.

## The sandbox

The scripts run in a sandbox: no file system, no process, no network, and limits on time, memory and statements. A script that reaches one is stopped and fails its test; the run goes on. The limits come from configuration:

| Setting | Default |
|---|---|
| `Bowire:Scripting:TimeoutMs` | 5000 |
| `Bowire:Scripting:MemoryMb` | 64 |
| `Bowire:Scripting:MaxStatements` | 10000000 |
| `Bowire:Scripting:MaxRequests` | 10 (`ctx.sendRequest` calls per script) |

The script engine is the package `Kuestenlogik.Bowire.Scripting`, which the `bowire` tool ships. A host that embeds Bowire without it gains no JavaScript engine; there, a test with a script fails, saying the package is not installed, rather than running without its script.

## Where a script runs

A script never runs in the workbench page itself. The page's Content-Security-Policy refuses to evaluate strings (`'unsafe-eval'`), and a script with the page's reach could read everything the workbench holds. Instead:

- **In the workbench**, a script runs in [QuickJS](https://github.com/justjake/quickjs-emscripten) compiled to WebAssembly: a heap of its own, with no DOM, no storage and no network. The page loads it the first time a script runs (about 550 KB, cached after that); the policy allows only compiling that module (`'wasm-unsafe-eval'`). Each script gets a fresh interpreter with the time and memory limits above.
- **In `bowire test`**, a script runs in Jint, from the `Kuestenlogik.Bowire.Scripting` package.

Both run the same file, the workbench's script runtime (`wwwroot/js/scripts.js`), through the same entry point, so `ctx` cannot drift between them. A conformance suite runs the same fixtures through Node, QuickJS and Jint and holds all three to the same outcome.

The limits for the workbench come from the same `Bowire:Scripting:TimeoutMs` and `Bowire:Scripting:MemoryMb` settings. A host that sets its own policy (`Bowire:ContentSecurityPolicy`, or `BowireOptions.ContentSecurityPolicy` when embedding) has to allow `'wasm-unsafe-eval'` in `script-src` for scripts to run; without it, a script fails and says the sandbox could not be loaded.
