# Control without the panel: check, CLI, MCP and the assistant

Issues: #1223 (check), #1224 (server-held sessions), #1225 (CLI), #1226 (MCP and the assistant).

## Intent

Control is reached today only through the panel: the `Operate` stream wants a
heartbeat every 80 ms and lets go on silence. Every other protocol in Bowire is
reachable from the CLI and from MCP as well, and the owner wants Control to be no
exception: steer the drone from a terminal, and from an LLM, most of all from
Bowire's own assistant ("fly to 47.05 N, 8.31 E"). Before any of that, a cockpit
should be checkable without taking control (#1223).

## Goals

- **Check (#1223):** a dry run of what Take control would find, from the designer,
  the CLI and MCP.
- **Server-held sessions:** an operate session the server holds for a client that
  cannot keep a stream alive (an LLM, a shell script). Reached by unary gRPC calls,
  REST through transcoding, MCP tools and the CLI; the same claims, take policy,
  takeover, audit and reachability checks as the panel's session (#1211, #1215).
- **CLI:** `bowire control …` against a running host (`--host`), whose sessions
  then count with the panel's, or standalone, loading the plugins itself.
- **Assistant:** control tools for Bowire's assistant, registered only where the
  write-side tools are switched on, as `invoke` is today.

## Non-goals

- No new safety model: every way in ends at an `OperateSession` with its dead man,
  claims and neutral values.
- No raw stick stream over MCP: an LLM sets a value with a hold time, or flies a
  route.

## Anti-goals

- A value that stays set because a client went away. Every set value is held for a
  bounded time and then neutral; every idle server-held session closes, sending
  neutral.
- A parallel implementation per interface. REST, MCP, CLI and the assistant call the
  same gRPC methods.

## Design

### 1. Check (#1223)

`rpc CheckCockpit(CheckCockpitRequest) returns (CheckCockpitResponse)`, REST
`POST /api/v1/control/check`. The request carries server URL, protocol, bindings,
feeds, `page_size` and `page_token`. The response has one row per subject (binding,
feed, service, claim) in a stable order: kind, then id. The page token is the last
subject's key, and a page checks only the subjects after it. Each row has a state
(`ok`, `problem` or `unknown`), a reason, and the element it concerns.

- **Bindings:** every failure of the open checks, not only the first
  (`OperateSession.Validate` gives a list).
- **Methods:** a channel is opened per service and method and closed without
  sending. On onboardapi that creates a DDS writer, which announces itself but
  sends no sample.
- **Reachability:** per bound and fed service, through `IBowireReachability`.
- **Feeds:** the stream is opened, and the check waits for the first message that
  passes `match`, up to `Bowire:Control:CheckFeedTimeoutMs` (default 3000). The
  server then reads `value_path` (the panel's dotted path with `[n]`).
- **Claims:** whether another session of this host holds axes of this cockpit, and
  what `TakePolicy` would answer.

The check sends nothing to the target and writes no audit line.

In the designer, a **Check** button lists the rows in the design panel and outlines
the elements with a problem; a row opens the tab where its subject is set up
(the designer has no element selection). On the command line it is
`bowire control check` (#1225), and on MCP the tool `bowire.control.check` (#1226):
they come with the CLI and MCP plumbing for Control, which does not exist yet.

### 2. Server-held sessions

Unary rpcs on `ControlService`, each with REST transcoding:

| rpc | Does |
|---|---|
| `OpenSession(cockpit or bindings+feeds, server_url, protocol)` | opens an `OperateSession` the server holds; returns `session_id` |
| `TakeSession(session_id, take_over)` | takes control: answered taken or refused (with reason and `held`) |
| `SetSession(session_id, binding_id, value, hold_ms)` | sends the value and holds it for `hold_ms`, then neutral |
| `FlySession(session_id, element, waypoints, guidance)` and `PauseSession`, `ResumeSession`, `AbortSession` | a route the server flies (#1207) |
| `GetSession(session_id)` | state: in control, reachability, operators, the last instrument readings, the route |
| `ReleaseSession(session_id)` and `CloseSession(session_id)` | as the panel's release and close |

**Hold time:** `hold_ms` is capped by `Bowire:Control:MaxHoldMs` (default 5000). A
dead-man binding goes neutral when the hold ends; a binding without a dead man keeps
its value, as in the panel. A second set restarts the hold.

**Idle sessions:** a session with no call for `Bowire:Control:SessionIdleMs`
(default 60000) closes, sending neutral. A route in flight keeps the session alive
until the route ends.

**Ownership:** the session belongs to its opener (`OperateOwner`). Another user's
call on it is refused, and an administrator takes over through `take_over`.

**Instruments:** the session runs the feeds as Watch does, and `GetSession` returns
the latest value per feed. That gives an LLM "where am I" without streaming.

The `Operate` stream stays the panel's way in. Both forms share `OperateSession`
and `OperateSessions`.

### 3. CLI

- `bowire control check`
- `bowire control operate`: interactive; keys move the axes and hold the dead man
  while the process runs. Over `--host` it streams `Operate`.
- One-shot commands on the server-held session: `bowire control fly --to LAT,LON[,ALT]`,
  `set BINDING VALUE --hold MS`, `take`, `release`, `state`.
- `--host URL` talks to a running host's control rpcs. Without it the CLI starts the
  control services in-process with the plugins (`--plugin-dir`, appsettings).

The commands live in `Kuestenlogik.Bowire.Control` as an `IBowireCliCommand`.

### 4. MCP and the assistant

MCP tools `bowire.control.check`, `.open`, `.take`, `.set`, `.fly`, `.pause`,
`.resume`, `.abort`, `.state`, `.release` and `.close`, each one rpc above. The
assistant gets the same set as AIFunctions, registered only when its write-side
tools are switched on (the switch that gates `invoke`, #109). "Fly to a coordinate"
is `open` with the cockpit, then `take`, then `fly` with one waypoint. A cockpit
without a route element or position feeds answers that it cannot fly a route.

## Slices

1. **#1223 Check:** the rpc and REST, the designer button and marks.
   `bowire control check` and `bowire.control.check` ship with #1225 and #1226.
2. **Server-held sessions:** open, take, set with hold, release, close and state,
   with idle close, REST and tests.
3. **Routes on the server-held session:** fly, pause, resume, abort.
4. **CLI:** `bowire control` with `--host` and standalone; one-shot commands and
   interactive `operate`.
5. **MCP tools and assistant tools**, each behind its switch; docs and release note.

Each slice ships, is tested and is closed on its own: slice 1 is #1223, slices 2–3
are #1224, slice 4 is #1225, slice 5 is #1226.

## Left to the builder

- Names of messages and fields beyond those above.
- The interactive key layout of `bowire control operate`.
- Whether `GetSession` readings carry the derived values (rate, ground speed) or
  only the raw ones. Derivations run in the browser today; the first cut reports a
  derived feed as not computed (#1228 computes them on the server).

## Builder's calls (#1224, #1225)

- The CLI calls the rpcs through their HTTP forms (REST transcoding, Watch as
  newline-delimited JSON, the Operate WebSocket), not native gRPC: a Bowire host on
  plain http serves no HTTP/2 without TLS, and the HTTP form is the same rpc with the
  same rights, audit and errors. The in-process host is reached the same way, so
  both paths share one client.
- With `--session` a command works on a session the host holds and leaves it open;
  `open` prints the id. Without it, `set` and `fly` hold an Operate stream for as
  long as they run (heartbeat, then close with neutral) and `state` reads a watch
  once. `take`, `release`, `pause`, `resume`, `abort` and `close` need a session.
- `operate` moves bindings in steps of a tenth of their range: a terminal reports no
  key release, so nothing springs back.
- `FlySession` without an element flies the session's one element with a route.

## Builder's calls (#1226)

- The tools are defined once in Control (`ControlTools`) and offered twice: as MCP
  tools `bowire.control.*` and as assistant functions `bowire_control_*` (providers
  allow no dots in a function name).
- MCP reaches the rpcs as the CLI does, through the host at `Bowire:Control:Host` or
  control services started in the MCP server on first use; the session outlives a
  call for as long as the server runs. A target URL is held to the MCP allowlist,
  as for `bowire.invoke`; an omitted URL is the host's configured one.
- The assistant's tools run in the host for the chat request's caller
  (`ControlLocalCalls`, the same code the gRPC service runs), so ownership, the take
  policy and the audit name the person chatting. A module contributes them as keyed
  `AITool` services (`BowireAssistantTools.WriteSideKey`); the assistant offers that
  key only while AI invokes are on.
- A tool answers the rpc's JSON, or `{"error": "…"}` with the rpc's reason: an agent
  reads a refusal instead of a failed call.
