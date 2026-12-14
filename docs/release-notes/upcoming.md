---
# The release's `#` heading: a sentence about this delivery, not the version.
title: <what this delivery is about — under 60 chars; v1.6.1 style>
version: 2.18.0
---

<One-sentence summary of what the release is about. Sets the frame
before Highlights drops into specifics.>

## Highlights

### One operator per target on a host (#1211)

Two panels on one Bowire host no longer steer the same target against each other. Taking control claims the target's axes: a second session opens and watches, its Take control is refused with the reason, and it sees "Another session on this host operates this target", or "You operate this target in another tab". An administrator can take over: the holder gets neutral values and returns to watching, told who took over. Take, refusal, takeover and the end of control go to the audit log with the user, target and cockpit. `Bowire:Control:TakePolicy` (`OnePerTarget`, the default, or `Shared`) decides whether a held target is refused; see the control panel architecture page.

### Check a cockpit before taking control (#1223)

**Check** in the control panel's Design runs a dry run on the server of what Take control would find: every binding (all failures at once), every bound method (a channel opened and closed, nothing sent), the target's and each service's reachability, every feed (a message within `Bowire:Control:CheckFeedTimeoutMs` whose value path finds a value) and whether another session holds the cockpit's axes. One row per subject with the reason; the elements with a problem are outlined while designing. The same check is `CheckCockpit`, REST `POST /api/v1/control:check`.

### Operate without the panel: sessions the server holds (#1224)

A script or an LLM can now fly a cockpit without keeping a stream alive. `OpenSession` (REST `POST /api/v1/control/sessions`) opens a session on a saved cockpit, a preset or bindings given; take, set, release, fly, pause, resume, abort and close are unary calls on it. A value set on a dead-man binding is held for at most `Bowire:Control:MaxHoldMs` and then goes neutral; a session idle for `Bowire:Control:SessionIdleMs` closes, sending neutral, unless a route is in flight. `GetSession` returns the control state, the latest instrument readings and the route. Claims, take policy, take over and the audit log are those of the panel. The CLI and MCP tools come next, on these calls.

### `bowire control`: check and fly from the command line (#1225)

`bowire control check` runs Check from a shell (exit code 2 on a problem). `bowire control open --host …` opens a session the host holds; `take`, `set lift 0.6 --hold 2000`, `fly --to 47.05,8.31`, `state`, `release` and `close` work on it with `--session`. Without a session, `set` and `fly` take control themselves, hold it while they run and let go with neutral; `operate` steers from the keyboard. Without `--host` the control services run in the command's own process with the loaded plugins.

### Agents fly too: `bowire.control.*` on MCP and in the assistant (#1226)

An MCP agent checks a cockpit (`bowire.control.check`), opens a session the host holds, takes control, sets values, flies a route to a coordinate and reads the instruments back (`bowire.control.state`). The workbench assistant gets the same tools as `bowire_control_*` once AI invokes are switched on in its drawer. Rights, audit and errors are those of the control rpcs; MCP holds the target URL to its allowlist.

### The assistant knows the control rail next to it (#1240)

With a cockpit on screen, the assistant is told which one, its target, whether this tab is in control, the instruments' latest readings and how the route goes, and that its `bowire_control_*` tools reach this cockpit with that URL and cockpit or preset. Asked to fly, it no longer asks where Bowire is or opens the workspace's default cockpit. A module adds such a section through `bowireRegisterAssistantContext`; the Ai and Control packages stay independent.

## Fixes along the way

- **Control panel (#1217).** A second Take control while the first is being checked joins it, so a client gets one answer. A take whose check comes back while the panel closes takes nothing. A plugin whose reachability watch throws while its enumerator is created or disposed reads as unknown and no longer leaves a fault unobserved. A greyed toggle or stepper keeps its state on screen, and a button let go after its service went away still sends its release. Editing a binding's service in the designer keeps the instruments' readings. The checklist says "Not connected: <reason>" instead of repeating "Target:".
- **Control panel: Design froze with a large cockpit (#1227).** While preparing or designing, every message of a feed whose value was still unknown (a derived course while the vehicle hovers) counted as its first value and redrew the whole workbench. With the drone preset in Design the page stopped answering. Only a value becoming known redraws now.

## Breaking changes

Each change has been on a back-compat ramp through the prior minor and
is removed in this release.

### A target is claimed at Take control, not when the operation opens (#1211)

Opening an operate session no longer claims its targets, and a second session on a held target no longer fails with `FAILED_PRECONDITION` / `CONTROL_TARGET_BUSY`. It opens, and its `take` is answered with `take_refused`, naming the target. The claim ends with control (dead man, lost stream, shutdown) and when the session closes. `Bowire:Control:TakePolicy` (`OnePerTarget`, the default, or `Shared`) decides whether a take on a held target is refused. An API client that read `CONTROL_TARGET_BUSY` from the open reads `take_refused` from the take instead.

## Acknowledgements

<Optional. Short. Names contributors who exercised the rc series or
reported the bugs that landed as fixes.>
