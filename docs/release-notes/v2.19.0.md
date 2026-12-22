---
# The release's `#` heading: a sentence about this delivery, not the version.
title: A camera in the cockpit, and control that holds steady
version: 2.19.0
---

2.19 puts a camera on the control panel's deck and makes control without the panel dependable: held sessions derive the same values the panel does, the CLI and MCP tools sign in to a host with a token, the panel takes over from the assistant's session, and an MCP agent can follow a stream page by page. A focus mode gives any rail's stage the whole window.

## Highlights

### A camera stream on the deck (#1245, #1246, #1247)

The new extension package `Kuestenlogik.Bowire.Control.Video` adds the element kind `kuestenlogik.video`. It plays the stream whose browser address its feeds fill, WebRTC WHEP first and HLS where the browser plays it, and shows the active channel. A binding may name choices, so one button per choice switches the camera's channel; the choice is sent as text. The element says why it shows no picture, offers to try again, keeps its stream while the panel redraws, and also plays a WHEP answer that names no stream for its tracks. A feed's value path may name another value of its element in braces, such as `[Name=WhepUri.{channel}]`. Out of control only the controls are dimmed; instruments, the map and the video stay clear.

### Held sessions derive rate, ground speed and course (#1228)

A session the server holds used to read a derived feed as "not computed". The derivations now run on the server too, and `GetSession` reports their values. The panel and the server are held to the same cases, so a script, an agent and the panel read the same climb, speed and course.

### The CLI and MCP tools sign in to a host (#1229)

`bowire control --host` and the MCP control tools now present a bearer token on every REST call and on the Operate WebSocket. `Bowire:Control:Token` (or `BOWIRE_Control__Token`) holds the token or a secret reference such as `{{vault.secret/bowire#token}}`. `--token` overrides it and takes only a secret reference: a token typed on the command line is refused. A token goes only over https, or over http to loopback.

### The panel takes over from the assistant (#1241)

Sessions the workbench assistant opens are marked as the assistant's. Watch says "Your assistant operates this target", with its held values, and the map draws its route and active waypoint. Taking control of a target that only your own assistant holds takes it at once, without an administrator: the assistant's session goes neutral, a guided route flies on in the panel from its active waypoint, and a mission the target flies itself is followed without an abort. The assistant's next set or fly is refused with `CONTROL_TAKEN_OVER`, naming who took over.

### MCP: follow a stream with a cursor (#1232)

`bowire.subscribe` with `follow: true` keeps the subscription open on the server and returns its id and cursor 0. `bowire.subscription.read` pages the numbered frames after a cursor up to the head, then waits for the next one with `waitMs`; `bowire.subscription.close` ends it. Frames are kept up to `SubscriptionMaxFrames` and `SubscriptionMaxAgeMs`, a read reports what the buffer let go of as missed, and a subscription nobody reads ends after `SubscriptionIdleTimeoutMs`.

### Focus mode (#1212)

⛶ in the topbar or `Ctrl/Cmd+Shift+F` gives the active rail's stage the whole window. A small floating rail keeps every rail, the command palette and the way out. Esc leaves; in an armed control panel the first Esc releases control and the second leaves. In Control the stage is the deck and its slim bar, so Release control stays in view. The choice survives a reload.

### Fixes

- **Control panel (#1191).** The busy check compares targets, not how they are spelled. Cockpit names, a corrupt cockpit file and the store's lock are handled. Watch ends its feeds on any failure and stops on a failed write. Queued inputs are coalesced, and input offered without control is dropped. Controller push-buttons release, and a spare controller leaving no longer disturbs the one in use. The Operate WebSocket's message size is bounded.
- **Scripts (#1175, #1176).** A script's time is checked after its last slice too, so it can no longer run close to twice its budget. `ctx.deadline.setSeconds` sets the call's deadline.
- **gRPC (#1177).** Over the Connect transport, the call's deadline is sent as `Connect-Timeout-Ms`.
- **Security scan (#1180).** The SSE slow-read probe starts its budget at the first event.
- **Storage (#1181).** `AddBowire` keeps a user store the host set, and resolving the catalogue override path no longer creates `~/.bowire`.
- **`bowire mcp serve` on stdio (#1231).** Native output from a plugin no longer corrupts the protocol stream.
- **CLI (#1235).** The order of the flags no longer decides what the bootstrap reads; `--plugin-dir` after a switch without a value is no longer taken as that switch's value. `bowire` starts on a host without IPv6.
- **Assistant (#1239, #1242, #1243).** The Assistant tab reads as loading until the AI status is known, instead of saying the package is not installed. The right drawer follows a window resize and has a splitter to change its width.

## Breaking changes

None.
