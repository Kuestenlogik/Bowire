# Control panel

The control rail drives a target live: named sticks, levers, steppers, switches and buttons send values through method calls, and instruments show what streaming methods report. A drone, a gimbal and a camera zoom are the cases it was built for, but nothing in it knows about them — a plugin preset or a saved cockpit supplies the elements, the bindings and the feeds.

It ships in the `Kuestenlogik.Bowire.Control` package. The contract (`IBowireControlPresets`, `BowireControlPreset` and its records) sits in the core so a protocol plugin can offer presets without depending on the package.

## Prepare, watch, operate

The rail is in one of three states, each showing only what it needs (#1209):

| State | Shows | Way on |
|---|---|---|
| **Prepare** | The target, the choice of what is open, **Design**, and a checklist: the target, the bindings, how many feeds deliver, whether a position has arrived, whether the controller the cockpit maps is connected. No deck. | **Watch**, **Take control** |
| **Watch** | The deck with live readings under a slim bar. The controls show where they and the controller stand, as a check before taking control, but nothing is sent; they are dimmed, while instruments, the map and a video stay clear (#1245). | **Take control**, **Back to preparation** |
| **Operate** | The same deck, in control, under a red bar with **Release control**, what has to be centred, and the route being flown. | **Release control** |

Taking control puts every stick and lever at the neutral of its bindings, latching ones too; steppers and toggles mirror the target and keep their state. A latching stick or lever that the controller moves and that stands away from its neutral when control is taken is held until it has passed through neutral once, so a throttle left half open does not jump the vehicle; the bar names it. **Esc** releases control wherever the focus is, and Space still lets go of a focused stick. In [focus mode](../ui-guide/topbar.md#focus-mode) the stage is the deck and its slim bar, so **Release control** stays visible; the first Esc releases control, and only the next one leaves focus mode. Every way out of Operate (Release control, the dead man, a lost or ended operation) lands in Watch with the reason, so the vehicle stays in view. While operating, the screen is kept awake where the browser allows. A page reloaded while watching or operating opens that cockpit in Watch, never in control.

## Designing

**Design**, offered in Prepare, adds a side panel beside the deck, with saving (name, Save, rename, delete, Default) and the configuration in tabs: Elements, Bindings, Feeds, Controller, Route and Check. The panel scrolls on its own, so the deck stays in view while it is set up. Nothing can be armed while designing.

Controls that belong together sit together (an element over a video is drawn on its picture instead; see [Elements over the picture](#elements-over-the-picture)): an element may name a **group**, drawn as a framed section titled by its name, in the order groups first appear (elements without a group form an unframed one). Inside a group, an element may name its **row** and its **column** in that row, both counting from 1: placed rows come first in row order, each ordered by column, and elements without a row follow in list order. The Elements tab edits all three. While designing, each element on the deck also carries a grip in its corner: drag it onto another element to sit before that one, onto the end of a row to join it, or onto a group to start a row of its own; focused, the grip moves the element with the arrow keys, within its row or to the row above or below. The element itself stays usable, so a map takes waypoints while designing. Where it lands is written to its group, row and column, as if edited in the table.

### Check

**Check**, beside Save, is a dry run of what Take control would find, so a cockpit's problems show while it is set up rather than at the take. `CheckCockpit` answers one row per subject, in this order:

| Row | Checked |
|---|---|
| target | the target's reachability, as the plugin reports it |
| binding | everything the operate session checks when it opens: id, range, neutral, the template filled at the value path, the target key read. Every failure, not only the first |
| method | a channel opened on each bound method and closed again; nothing is sent |
| service | each bound and fed service's reachability |
| feed | the first message the feed reads (its filter holds) within `CheckFeedTimeoutMs`, and its value path finds a value in it, read as the panel reads it |
| claims | whether another session of this host holds axes of this cockpit, and what `TakePolicy` would answer |

Each row says ok, problem or unknown, with the reason. The Check tab lists them, and a row opens the tab where its subject is set up (Bindings, Feeds). While designing, the elements a problem names are outlined, with the reason as their tooltip. The check sends nothing to the target and writes no audit line; on onboardapi, opening a channel creates a DDS writer, which announces itself but sends no sample. The rows are paged with a cursor over their order, and a page checks only its own rows.

## What a cockpit holds

| Part | What it is |
|---|---|
| **Elements** | The named controls on the deck: `stick_spring`, `stick_hold`, `lever` (one way, or both ways from the centre; optionally springing back), `stepper`, `toggle`, `button`, and the instruments `readout`, `gauge`, `dial`, `lamp` — plus the kinds a loaded UI extension adds, named with a dot (`kuestenlogik.attitude`). Each has a layout (horizontal or vertical). **Add control** opens a gallery of every kind, each with a preview as the deck draws it. |
| **Bindings** | What an input sends. A stick offers `<id>.x` and `<id>.y`, every other control its id. A binding names a method, a JSON template, the value path the value goes into (dotted, with `[n]` for a list entry: `AxisRotations[0].Angle[0]`), the range (min equal to max sends that one value, for a button with a fixed command), a neutral value, a dead zone, whether it inverts, and whether the dead man covers it. With `Choices` (#1246) the binding sends text: the value is a whole index into the list, min, max and neutral are whole indices within it, and the choice it names goes to the value path (`Daylight`, `Infrared` for a camera channel). With `ChoicesFeed` (#1338) and no `Choices`, the list is what a feed reports, as the channels a camera has: the binding names the feed's id, the panel sends that feed with the open, and the server reads it with the feed's value path and filter, so the index names the entry of the list it last reported (clamped to it). Min, max and neutral are whole indices, 0 or above; before the feed reports a list, the binding sends nothing and says so. Fixed `Choices` win where both are set. `TargetKeyPath` names the template field that tells targets apart (`Axis.KeyAxisIndex`). A plugin's preset sets the dead zone and the inversion with `DeadZone` and `Invert` on `BowireControlBinding`; the panel applies both before it scales the input, the server never sees them. |
| **Feeds** | What an instrument shows: a server-streaming method, its request, the value path read from each message (`PositionList[0].Altitude`, or a list entry picked by a field: `AxisRotations[AxisId=YawAbsolute].Angle[0]`), an optional filter (`IsRemoved=false`) and the range and unit. A dot inside a pick belongs to its value (`[Name=WhepUri.Daylight]`), and a pick may name another value of the same element in braces: `[Name=WhepUri.{channel}]` reads the entry of the element's current `channel`; see [A camera's video](#a-cameras-video). An instrument that shows several values (an attitude indicator's `roll` and `pitch`) takes each from a feed of its own, which names the `value` it fills. A feed can show what it reads (the default) or derive from it — see [Derived values](#derived-values). |
| **Controller mappings** | Which axis or button of a game controller moves which input, numbered as the browser's Gamepad API numbers them. |

Several cockpits can be saved per workspace, by name, and one of them — or a plugin preset — is the default the rail opens with. What the user picks while the default still loads stays open; when the panel changes, the feeds of the one before stop and every derivation starts over. They live under the workspace: `control/cockpits/cockpit-<name>.json` and `control/default.json`. A save carries the revision it read and is refused with `REVISION_CONFLICT` when another save came first. Names are unique with case ignored and kept in Unicode normalisation form C; a name with a compatibility character (a long s, a full-width letter, a ligature) is refused, so a file system's case folding cannot make two names one file. A file in the folder that is not a cockpit is left out of the list. Saves and deletes take `control/.lock` in the workspace, so two Bowire processes on one workspace do not interleave; a write that cannot get it within ten seconds is refused with `COCKPIT_STORE_BUSY` (#1191).

Picking a method from discovery fills the binding: the template is built from the method's request schema, the value path is offered from its numeric fields, and a boolean or unsigned field narrows the range.

## The calls

Everything goes through `bowire.control.v1`, transcoded to REST where transcoding carries it:

| rpc | REST |
|---|---|
| `ListPresets` | `GET /api/v1/control/presets` |
| `ListCockpits`, `GetCockpit`, `SaveCockpit`, `DeleteCockpit` | `GET/PUT/DELETE /api/v1/control/cockpits[/{name}]` |
| `GetDefault`, `SetDefault` | `GET/PUT /api/v1/control/default` |
| `GetReachability` | `POST /api/v1/control:reachability` |
| `CheckCockpit` | `POST /api/v1/control:check` |
| `Watch` (server streaming) | `POST /api/v1/control:watch` |
| `Operate` (bidirectional) | WebSocket `/api/v1/control/operate` |
| `OpenSession`, `ListSessions`, `GetSession`, `CloseSession` | `POST/GET/DELETE /api/v1/control/sessions[/{session_id}]` |
| `TakeSession`, `SetSession`, `ReleaseSession` | `POST /api/v1/control/sessions/{session_id}:take`, `:set`, `:release` |
| `FlySession`, `PauseSession`, `ResumeSession`, `AbortSession` | `POST /api/v1/control/sessions/{session_id}:fly`, `:pause`, `:resume`, `:abort` |

Lists are paged with a cursor on the name; sessions with a cursor on their id.

## Operating

The panel opens one `Operate` session. The server opens the bound methods' channels itself, through the invocation pipeline, so an operation call has the same rights, audit and errors as any other call, and the server is the only place that can stop a target when the tab freezes or closes.

The work is split:

- **The client** applies the dead zone, the scaling and the rate limit (`SendIntervalMs` per input).
- **The server** clamps, rejects values that are not numbers, fills the template and sends. It sends the newest value per binding, one after another; reading the panel's stream never waits for the target, so a slow target cannot starve the heartbeat. Against a slow target, values that arrive while one send is under way join the one send that waits after it, so the queue does not grow with every input; a value offered without control is dropped, never kept for a later take (#1191).

Nothing is sent until control is taken.

A message on the Operate WebSocket may be at most 1 MiB; a larger one ends the operation with `INVALID_ARGUMENT` (close code 4003), as a message that is not valid JSON does.

### Reachability

Whether the target is there is asked of the target's plugin, through the invocation pipeline (target policy and protocol pick as for a call), on two levels:

- **The target application.** While its plugin says it is unreachable, **Take control** is disabled with the reason as its hint and a **Check again** button, the checklist marks it ✗, and a `take` on the Operate stream is answered by `takeRefused { reason }` instead of `taken`: the operation stays open and sends nothing. The panel is in control only once the server answers `taken`. In control, a target that goes away shows a warning in the bar; **Release control** and Esc stay as they are.
- **Each service.** An element whose binding's service, or an instrument whose feed's service, has no connection is greyed out with the hint "No connection (service)", and nothing is sent to it. The route bar's buttons are never greyed.

The watch carries it: `WatchRequest.services` names the bound and fed services, the watch sends a `reachability` event at once and at each change, and it runs for the services alone when a cockpit has no feeds. The Operate stream sends `reachability` the same way. `GetReachability` is the one look behind **Check again**.

A plugin that cannot tell — every plugin without `IBowireReachability` — reads *unknown*: nothing is disabled or greyed, and the bar says "Reachability unknown". A plugin that checks once per request answers at open and at each take; how often a plugin looks on its own is its setting. Nothing is sent to the target to find out.

### The dead man

The server sends the neutral value of every binding marked `deadMan` when:

| Cause | When |
|---|---|
| `release` | The last springing element held is let go. The panel keeps control. |
| `dead_man` | No heartbeat for `DeadManMs` — a frozen tab, a tab sent to the background, a lost network. |
| `close` | The panel releases control or closes the session. |
| `stream_lost` | The session's stream ends without a close. |
| `idle` | A session the server holds has had no call for `SessionIdleMs`. |
| `shutdown` | Bowire stops. |

A neutral the target did not take stays owed and is sent again by the next cause, in control or not. After `shutdown` nothing takes control again and no new operation starts.

Every cause other than `release` releases control. The session then ignores input until the panel takes control again, so a tab that comes back from the background does not resume flying on its own. A binding without `deadMan` keeps its last value: a zoom does not reset because a tab was lost.

### One operator per target

A session claims its targets when it takes control and frees them when control ends (any cause but `release`) or the session closes; opening a session claims nothing, so a second panel can prepare and watch freely. A target is the server URL plus service, method and the value of the template's key field: a pilot on axes 0–3 and a payload operator on axes 4–6 share one vehicle, a zoom both bind collides. A binding without a target key drives every key of its method, so it collides with any binding of that method. The server URL is compared in one spelling (scheme and host in lower case, the default port spelled out, no trailing slash), and the key value as text, so `0` and `"0"` are one target (#1191).

`Bowire:Control:TakePolicy` says what a take on a target another session of this host holds gets:

| Value | A take on a held target |
|---|---|
| `OnePerTarget` (default) | Refused with `take_refused`, naming the target. Other targets stay free. |
| `Shared` | Taken: any number of sessions steer the same target. |

An unknown value is refused at start, naming the key and the allowed values.

Watch shows who else is in control: a watch with `operators` set reports the sessions of this host in control of its server URL, now and at each change (`ControlOperators`), and then runs until the client leaves. `OperateOpened.session_id` names a panel's own session, which it leaves out. The notice names the user only for their own other tab (`same_user`); anyone else reads as another session, so nothing about another user crosses to the watcher.

An operate session belongs to the signed-in user; two tabs of one user are two sessions, and the policy holds across all users of the host. Where the host keeps an audit log (a multi-user install), each session records `control.take`, `control.take_refused` and `control.release` (the end of control, with its cause: dead man, close, lost stream, shutdown) with the user, the target (server URL and the bound services), the cockpit (`OperateOpen.cockpit`) and the reason. Under impersonation the line names the administrator as actor and the user as acting-as.

An administrator can take over a held target: `OperateTake.take_over` neutralises every session holding a target the take claims, as the dead man would, with cause `taken_over` and `OperateNeutralised.by` naming the administrator, and then takes. The holder's panel lands in Watch and says who took over; the audit log records `control.taken_over` for the taker and `control.release` with cause `taken_over` for the holder. A take over from anyone else is refused. A take refused because the target is held says so (`OperateTakeRefused.held`), so the panel offers Take over to an administrator (`/api/me` `canAdminister`). Without an auth provider the single user administers the install and may take over their own other tab.

This is no lock at the target: a pub/sub target takes inputs from anyone allowed to publish. It keeps the sessions of one Bowire host from steering a target against each other; a lock at the target would be a plugin capability (a control lease).

### Sessions the server holds

A client that cannot keep the Operate stream and its heartbeat alive — a shell script, the CLI, an LLM over MCP — operates through a session the server holds. `OpenSession` opens it on a saved cockpit, a plugin's preset or the bindings, feeds and elements given (exactly one of them) and returns its id; the calls on it are unary and work as the stream's messages do. It is an `OperateSession` like the panel's, so claims, `TakePolicy`, take over, reachability and the audit log are the same: `TakeSession` answers taken, or refused with the reason and `held`.

In place of the heartbeat:

- **A held value.** `SetSession` sends a value and, on a binding with a dead man, holds it for `hold_ms` (none or 0: `MaxHoldMs`; more is capped at it), then sends neutral. A second set restarts the hold. A binding without a dead man keeps its value, as in the panel. The answer says whether the target took the value, the value clamped and the hold in effect; without control the set is refused.
- **An idle close.** A session without a call for `SessionIdleMs` closes, sending neutral; each call starts the window again. A route in flight keeps it open until the route ends.

`GetSession` returns the state an LLM needs without streaming: in control, reachability, the other operators, each binding's value and how long it is held, the latest reading of every feed (the session runs the feeds as Watch does; and derives rate, ground speed and course as the panel does, #1228; until a derived feed has a value it reads with neither value nor error), the last neutral and the rejected values, the route and when the session closes when idle. `FlySession` flies an element's route — its own waypoints or those given — with the element's guidance and the position feeds the panel's route tab would pick; an element with a mission hands it to the target. A waypoint that leaves out its latitude or longitude refuses the route; it is not read as 0. Pause, resume and abort work as on the map.

A session belongs to the user who opened it: another user's call is refused, and only the opener sees it in `ListSessions`. `ReleaseSession` and `CloseSession` are the panel's release and close. When Bowire stops, every session sends neutral and closes.

### From the command line

`bowire control` calls the same rpcs, through their HTTP forms (REST, the Watch stream as newline-delimited JSON, the Operate WebSocket), so rights, audit and errors are those of any call. `--host URL` talks to a running host, its sessions counting with the panels'; without it the command starts the control services in its own process with the plugins it loaded (`--plugin-dir`) and its configuration. A command names what to fly with `--cockpit` or `--preset PLUGIN/ID` (default: the workspace's default) and the target with `--url`.

| Command | Does |
|---|---|
| `check` | The Check above, one row per subject; exit code 2 when a row has a problem. |
| `open` | Opens a session the host holds (`--host` required) and prints its id. |
| `take`, `release`, `close`, `pause`, `resume`, `abort` | That call on the session named with `--session`. |
| `set BINDING VALUE [--hold MS]` | With `--session`: `SetSession`. Without: takes control over the Operate stream, sends, keeps the value for the hold while its heartbeat holds the dead man, and closes, sending neutral. |
| `fly --to LAT,LON[,ALT] [--element ID]` | With `--session`: `FlySession`. Without: takes control, flies the route and reports it until it ends; Ctrl+C aborts. `--to` repeats for a route. |
| `state` | With `--session`: `GetSession`. Without: the target's reachability and a first reading of each feed (within `CheckFeedTimeoutMs`). |
| `operate` | Interactive over the Operate stream: 1–9 pick a binding, Up/Down move it a tenth of its range (a terminal reports no key let go, so nothing springs back), 0 neutral, Space release, `t` take again, `q` closes. |

Exit codes: 0 done, 1 a call failed or was invalid, 2 the answer is no (take refused, a check problem, a route that did not get there, a value not sent). `--json` prints the rpc's answer. `--host` and `--session` default to `Bowire:Control:Host` and `Bowire:Control:Session`, so a script sets them once.

A host that signs users in (an auth provider such as OIDC) needs to know who calls, so its sessions, claims and audit lines name the user (#1229). The commands then present a bearer token on every call and on the Operate WebSocket: the token at `Bowire:Control:Token` (appsettings, or the `BOWIRE_Control__Token` environment variable), or a secret reference there such as `{{vault.secret/bowire#token}}`, read through the installed secret sources. `--token` overrides it and takes only a secret reference: the token itself on a command line would stay in the shell history and the process list, so it is refused. A token goes only over https, or over http to this machine; a host the command starts itself signs no one in and gets none.

### From an agent

MCP tools `bowire.control.check`, `.open`, `.take`, `.set`, `.fly`, `.pause`, `.resume`, `.abort`, `.release`, `.state` and `.close` are the same calls as the commands above, one rpc each, on the host at `Bowire:Control:Host` (with the token at `Bowire:Control:Token`, as above) or on control services the MCP server starts with its plugins; a session opened by one call is there for the next. A target URL is held to the MCP allowlist. The workbench assistant has the same tools as `bowire_control_*`, offered only while AI invokes are switched on in its drawer; there they run in the host as the person chatting. With a cockpit on screen, the rail adds a section to the assistant's workbench context (#1240): the cockpit or preset and its target, whether the tab is in control, the other operators, the latest readings and the routes, and which url and cockpit or preset the tools take. Each answers the rpc's JSON, or `{"error": "…"}` with the rpc's reason.

### Taking over from the assistant

The workbench assistant operates through a session of its own on the host (`bowire_control_*`), which the host marks as the assistant's (`ControlSession.assistant`). The person sees its work and can carry on from it at any moment, as in an agent harness (#1241):

- **The rail names it.** Watch's operators mark the person's own assistant session (`ControlOperator.assistant`) and carry its route as last reported, the waypoints it flies and the value each binding last sent (`values`). The rail says "Your assistant operates this target" with those values, the map draws the assistant's route and marks its active waypoint, and the state bar reads "Assistant: …". The map offers no commands for it. None of this goes to another user's watch, who sees only another session.
- **Take control takes it at once.** A take on a target only the same user's assistant holds needs no administrator and no take over: the assistant's session gets neutral with cause `taken_over` and `by` naming the person, and the panel is in control. A route the assistant was flying passes to the panel and flies on from its active waypoint, paused if it was paused; a mission the target flies is followed from the panel without an abort. Pause and abort work on it from there. The audit log records `control.taken_over` "from the assistant of …".
- **The assistant hears of it.** Its session is out of control: its next set is refused with `CONTROL_TAKEN_OVER` naming who took over, a fly is refused the same way, `state` shows the neutral with cause `taken_over`, and a take is refused as held, saying the person took over, until they release.

Another tab of the same user, a CLI or an MCP session is no assistant's: a take on its target is refused as before.

### A game controller

While the panel has control and the tab is visible, the workbench reads the controller once an animation frame and moves the mapped elements as the on-screen ones would move, so dead zone, scaling, rate limit and dead man apply alike. A springing element back at rest lets go. A push-button that several controls map is down while any of them is. The controller in use disconnecting, a hidden tab or releasing control lets go of everything the controller held; a second controller that is not in use disconnecting changes nothing (#1191). Where each control stands when reading starts is its rest — a trigger reported as an axis rests at −1: taking control never sends a control that has not moved.

## Instruments

`Watch` opens every feed's streaming method through the invocation pipeline and carries their messages over one stream, each message once with the ids of the feeds it serves; feeds on the same call share one stream. A stream that ends or fails ends only its own feeds, with the reason, whatever failed: the plugin or the host itself (#1191). When writing to the client fails, every stream of the watch stops at once. One stream for all instruments because a browser keeps six HTTP/1.1 connections per host, and a stream per instrument left the third waiting.

The watch runs while the control rail is shown, in control or not. Leaving the rail ends it and releases control. It opens again only when a feed's call changes; the value path, filter, range and unit are read as each message arrives.

### Derived values

A feed's `derive` setting makes it show something taken from successive messages instead of the value itself:

| `derive` | Reads | Shows |
|---|---|---|
| *(empty)* | `value_path` | the value |
| `rate` | `value_path` | its change per second — a climb rate from an altitude |
| `ground_speed` | `value_path` (latitude), `longitude_path` | the speed over ground, m/s |
| `course` | `value_path` (latitude), `longitude_path` | the course over ground, degrees from north; a position that has not moved keeps the last course |

Each is taken over the time the host received the messages (`FeedMessage.received_at`), not when the browser read them, and over a window of half a second rather than between neighbouring messages: a target that reports sixty times a second would otherwise make the needle jitter. In between, the last value taken stays. A session the server holds (`GetSession`) derives the same way, on the server: `FeedDerivation` is held to the panel's `control-derive.js` by the shared cases in `tests/Kuestenlogik.Bowire.Tests/Fixtures/control/derive-cases.json` (#1228). ISO text without an offset is read as UTC there, where the browser would read it as its local time.

Where a message says when it was taken, the feed's `time_path` names it (#1200): seconds and nanoseconds, as `google.protobuf.Timestamp` in any letter case, or ISO 8601 text. Derivations then run over that time. A stream that replays a backlog when it opens (DDS durability, MQTT retain, a log read from an offset) hands the host seconds of messages within milliseconds; over receive times a rate or ground speed would be far off. With or without a time path, a message older than the last one the feed used is skipped, so a replayed message never moves an instrument back.

### Element kinds from extensions

A UI extension adds element kinds to the panel. Its descriptor declares them — `IBowireUiExtension.ControlElements`, each a `BowireControlElementKind` with the kind, a display name and the values it shows — and its bundle registers how to draw them:

```js
BowireExtensions.registerControlElement({
    kind: 'vendor.attitude',        // a dot, so it never meets a built-in kind
    label: 'Attitude',              // shown in the gallery; may be a getter, to follow the language
    values: ['roll', 'pitch'],      // the names its feeds fill
    render: function (ctx) { /* return the node to place */ },
    update: function (node, ctx) { /* move it to new values in place (optional) */ },
});
```

`ctx` holds the `element`, its `values` by name (`undefined` until one arrives), the `feeds` behind them (for their unit and range), `error` and `ended` when the stream failed or ended, and `preview` when the gallery draws a card, where an element may show a sketch instead of loading what it needs. `update` runs on every message; without it the panel draws the element again.

The host takes a cockpit element of such a kind only while an extension declares it: a save with an unknown kind is refused. A stored cockpit whose extension is gone still loads; its element shows that the extension is missing and keeps its feeds. An extension element takes no input unless its kind says so (`TakesInput`, `takesInput` in the bundle's registration, #1246): then its id is an input, like a control's, that bindings and controller mappings may name, and the bundle sends values through the context's `input`, only while the panel is in control.

### Flight instruments

`Kuestenlogik.Bowire.Control.Instruments` adds the classic flight instruments, drawn in SVG as a pilot knows them. It is an extension of its own: an assembly is either part of the workbench bundle or an extension, never both, and a host that wants the panel without the instruments leaves the package out.

| Kind | Values | Unit of the feed picks |
|---|---|---|
| `kuestenlogik.attitude` — attitude indicator | `roll`, `pitch` (degrees) | |
| `kuestenlogik.altimeter` — altimeter | `altitude` (m) | `m` or `ft` |
| `kuestenlogik.heading` — heading indicator | `heading` (degrees from north) | |
| `kuestenlogik.speed` — speed indicator | `speed` (m/s) | `m/s`, `km/h` or `kn`; the feed's max ends the scale |
| `kuestenlogik.vertical-speed` — vertical speed indicator | `climb` (m/s) | `m/s` or `ft/min`; the feed's max ends the scale |

Values arrive in SI units; the feed's unit picks what the instrument shows. An instrument without a value, or whose stream ended or failed, shows its off flag rather than a needle at rest. Positions alone feed the altimeter, the vertical speed indicator (a `rate`), the heading indicator (a `course`) and the speed indicator (a `ground_speed`).

#### Tapes, scales and camera dials

Many vehicles are flown from a camera view or a glass display, where the same values read as tapes and scales. The package draws those modern counterparts too (#1289), next to the round gauges, so a cockpit can use either:

| Kind | Shows | Values | Settings |
|---|---|---|---|
| `kuestenlogik.speed-tape` — speed tape | a vertical tape running past a fixed readout box, labels on the left; the tape stops at zero | `speed` (m/s; the feed's unit `m/s`, `km/h` or `kn`) | `step`, `scale`, `compact` |
| `kuestenlogik.altitude-tape` — altitude tape | the same tape for height, labels on the right | `altitude` (m; `m` or `ft`) | `step`, `scale`, `compact` |
| `kuestenlogik.vertical-speed-scale` — vertical speed scale | a fixed scale with a bar growing from zero; the bar stops at the scale's end, the number shows the true value | `climb` (m/s; `m/s` or `ft/min`) | `range`, `compact` |
| `kuestenlogik.horizon` — horizon | a horizon line that rolls with the roll and moves with the pitch, behind a fixed crosshair | `roll`, `pitch` (degrees) | `fov`, `compact` |
| `kuestenlogik.heading-tape` — heading tape | a compass band with the heading in a readout box; a second mark for another direction (a camera), pinned to the band's edge when it lies outside the span | `heading`, optional `bearing` (degrees from north) | `span`, `compact` |
| `kuestenlogik.camera-azimuth` — camera azimuth | a dial with the nose up and the camera's direction as a needle and wedge | `azimuth` (degrees from the nose, right positive) | `compact` |
| `kuestenlogik.camera-elevation` — camera elevation | an arc from the highest to the lowest angle with a needle at the camera's elevation; beyond the arc the needle stops, the number tells the true value | `elevation` (degrees, up positive) | `min`, `max`, `compact` |

The settings are the element's own, edited in a row under it in the Elements tab and stored with the cockpit; nothing about the scale is fixed in code. An empty setting falls back to a default per unit:

| Setting | Meaning | Default |
|---|---|---|
| `step` | the tape's label step, in the feed's unit; a minor tick sits halfway | speed: 5 m/s, 10 km/h, 10 kn; altitude: 20 m, 100 ft |
| `scale` | pixels per unit of the tape | speed: 4 (m/s), 2 (km/h), 3 (kn); altitude: 1 (m), 0.25 (ft) |
| `range` | the vertical speed scale's end, both ways (±) | 5 m/s, 1000 ft/min |
| `fov` | the horizon's field of view, top to bottom of its frame, in degrees; set it to the camera's vertical field of view and the line lies on the real horizon in the picture | none: 2 px per degree |
| `span` | the heading tape's width in degrees; labels every 10°, every 30° above 120° | 60 |
| `min`, `max` | the camera elevation arc | -90 and +20 |
| `compact` | a smaller variant for small panels, drawn at its own size rather than shrunk | off |

The modern instruments have no face of their own: only the readout box is filled. Every line and glyph carries a dark outline, so they stay readable over a bright or busy background, such as a video element. A tape hides labels too close to its readout box, so the current value is always legible. Without a value, or when the feed ended or failed, an instrument is greyed out.

The usual camera-view row is speed, horizon, altitude and vertical speed: give the four elements one group and row, with columns 1 to 4 (speed left, horizon in the centre, altitude right, vertical speed directly outside the altitude).

#### Element settings

An extension's kind may declare settings in its bundle's registration (`settings`: name, label, type `number`, `text`, `check` or `choice`, default, choices). The Elements tab shows them in a row under each element of that kind, and the element keeps them as text in `settings`; the instrument reads them from the context's `element.settings`. A save refuses a setting whose name does not start with a letter or uses anything but letters, digits and `_` (at most 40), a value over 200 characters, or more than 32 settings on one element, naming the element and the setting. A plugin preset sets them through `BowireControlElement.Settings`.

### A camera's video

`Kuestenlogik.Bowire.Control.Video` adds `kuestenlogik.video` (#1245): the stream of a camera, played in the panel. The target or a media server beside it offers the stream to browsers; the element's feeds bring its addresses:

| Value | What the feed reads | Played |
|---|---|---|
| `whep` | a WebRTC WHEP endpoint (`http(s)://…/whep`) | first, with the browser's own WebRTC: a receive-only session whose offer is posted as SDP; the session ends at the server when the element stops |
| `hls` | an HLS playlist (`http(s)://…/index.m3u8`) | when WHEP is missing or fails, where the browser plays HLS itself |
| `channel` | the active channel's name | shown on the frame |

An RTSP address is no browser address and is not played. No vendor library is loaded.

A target that reports its addresses per channel and its active channel apart, as a property list (`Name`, `StrValue`) and a status, is read with a placeholder: the `whep` feed's value path `Settings.AdditionalInfo[Name=WhepUri.{channel}].StrValue` takes the element's current `channel`. Until the channel is known, the placeholder matches any text, so the first channel's address plays. When the channel changes, the panel reads the feed's last message again, so the new channel's address plays without waiting for the target to report its settings once more. A value is text, never a pattern. The check, a session the server holds and `bowire control state` read placeholders the same way; the check and the CLI, which read each feed on its own, take the first entry that fits.

- The panel drawing again keeps the stream; a changed address starts it again; an element that leaves the page ends it.
- Without an address the element says so. A stream that is refused, fails or is lost says why, with **Try again**.
- A browser keeps a moved video paused; the element resumes it when it is back on the page.

The video takes input (#1246): a binding on its id with `Choices` switches the camera's channel, one button per choice on the frame. The active channel's button is pressed; the buttons work only while the panel is in control, and a button sends the index of its choice, so the binding sends that channel's name (`ConfigVideoChannel` with `VideoChannelName`). The new channel's address plays once the target reports the channel. Without such a binding the element shows the channel's name only. With a binding whose `ChoicesFeed` is the feed of the element's `channels` value (#1338), the buttons are the channels the camera reports (`Status.AvailableVideoChannels` in a video status report, for example): a camera that reports a third channel shows a third button, without a change to the cockpit. Such a binding has no fixed top: its max is not used, and the server holds the index to the list last reported.

#### Elements over the picture

A camera view is often read with its instruments drawn over the picture (#1290). An element may name a video it lies over, its **overlay**, instead of a group, row and column; the video's kind says it takes elements over it (`HostsOverlays` on `BowireControlElementKind`, `hostsOverlays` in the bundle's registration). The overlay is placed in fractions of the visible picture, not of the frame with its black bars, so it holds when the panel is resized and when the picture's aspect ratio changes:

| Field | Meaning |
|---|---|
| `over` | the video element it lies over |
| `x`, `y` | where its anchor point lies: 0 is the picture's left or top edge, 1 its right or bottom edge |
| `width`, `height` | its size as a fraction of the picture, above 0 up to 1 |
| `anchor` | which point of it lies at `x`, `y`: `top-left` (the default), `top`, `top-right`, `left`, `center`, `right`, `bottom-left`, `bottom`, `bottom-right` |
| `order` | among the elements over one video, a higher order is drawn on top |

A box that would stick out of the picture is moved back inside it. Several elements may lie over the same video. The overlaid element fills its box; an instrument is scaled to it.

- **Designing.** An overlaid element is dragged inside the picture, resized from its corner grip and brought forward or back with its arrows. Dragged out of the picture, it goes back into the layout, where its group, row and column place it. The Elements tab edits the same values in the row under the element: **Over**, then across, down, width, height, anchor and order.
- **Input.** The layer over the picture catches no clicks; an overlaid control does, so it stays usable while the panel is in control, and the video's own status, **Try again** and channel buttons stay reachable around it.
- **Without a picture.** With no address, while connecting or when the stream is lost, the overlays stay where they are, at the last aspect ratio the video reported (16:9 before the first), and keep showing their values.
- **Saving.** The cockpit stores the overlay. A save refuses an overlay over an element the cockpit does not have, over one whose kind takes none, over itself or over an element that lies over another, a place outside 0..1, a size of 0 or above 1, or an unknown anchor, naming the element. Removing the video in the Elements tab puts what lay over it back into the layout; renaming it carries them along.

Any element, overlaid or not, can be drawn **transparently**: without its background, with a dark outline on lines and text so it stays readable over a bright or busy picture, and at an **opacity** above 0 up to 1 (unset is 1). This holds for the panel's own controls and displays, the round instruments and the modern ones; an element that cannot be drawn without a background keeps one, at the chosen opacity (an attitude indicator keeps its sky and ground). A plugin preset sets these through `BowireControlElement.Overlay`, `Transparent` and `Opacity`.

### The vehicle on a map

`Kuestenlogik.Bowire.Map` adds `kuestenlogik.map` (#1195): the vehicle on a MapLibre map, from feeds for `latitude`, `longitude` and, optionally, `heading` in degrees from north (a `course` derived from the same positions will do). The map uses the configured basemap (`Bowire:MapBasemap`) and keeps the offline lockdown: the vehicle is an HTML marker and its track a line, with no glyphs or sprites.

- The first position brings the map close to the vehicle; it follows the vehicle until the user pans, and 'Follow' takes it back.
- The track keeps `Bowire:MapTrackSeconds` of positions. Unset, there is no track.
- Without a position, or when the stream ended or failed, the vehicle is greyed out.
- The panel drawing again keeps the map, its view and its track.

### A route on the map

The map element can hold a route (#1206): its waypoints, in order, drawn as a dashed line through numbered points. While designing, a click on the map sets a waypoint at the end, a point is moved by dragging it, and a list in the map's corner removes one. The waypoints belong to the element (`ControlElement.waypoints`: latitude, longitude and an optional altitude in metres), so the cockpit saves them and a plugin preset can bring them; a latitude outside -90..90 or a longitude outside -180..180 is refused.

### Flying the route

Where the target takes only stick input, as the onboardapi digital twin does, the operation session flies the route (#1207). The element's guidance (`ControlElement.guidance`) names the stick inputs it moves — forward and yaw, and where wanted sideways and climb, each one optionally reversed — and how the vehicle answers them: speed, turn rate and climb rate at full deflection. It also sets how guidance flies: a speed limit, the distance within which a waypoint counts as reached, the distance within which it slows down, and the heading error from which it turns at full rate. While designing, the **Route** tab sets these for each element that holds a route.

Operating, the map shows a bar: **Fly** starts the route on the operation in control (`OperateFly`), with the element's waypoints, its guidance and its latitude and longitude feeds; the altitude comes from the element's own altitude feed or the panel's altitude feed on the same call. The server follows the position feed through the invocation pipeline and, at every position, turns towards the active waypoint and flies forward when facing it, slower when close, never faster than the limit; it climbs or sinks to a waypoint's altitude, or keeps the vehicle's where a waypoint names none. A target that reports no heading is no obstacle: the heading is the course over ground while flying straight, carried on by the commanded turn rate in between, and a short slow probe finds it at the start.

The route reports its progress as `OperateRoute`: flying (with the active waypoint and the distance to it), paused, done, stopped, lost, or refused with the reason. The map marks the waypoint being flown to. **Pause** puts the guided inputs to neutral and keeps the active waypoint; **Resume** flies on from there; **Abort** stops. Every end puts the guided inputs to neutral: the last waypoint reached, abort, no position for `RouteFixTimeoutMs`, the dead man, the operation closing or lost, and the panel moving a guided input itself, which takes over by hand. A release of the panel's other controls leaves the guided inputs to guidance.

### A route the target flies itself

Where the target flies a route on its own, the element names a mission instead (`ControlElement.mission`, #1208), and **Fly** hands the route over rather than guiding it. Every method and shape comes from the preset; Bowire fixes none:

| Field | |
|---|---|
| `store` | The unary call that stores the route: service, method and request template. |
| `waypoints_path` | Where the waypoint list goes in the store template; a list there. |
| `waypoint_template` | One waypoint as a JSON object; `latitude_path`, `longitude_path` and `altitude_path` say where its coordinates go. An empty altitude path, or a waypoint without an altitude, keeps the template's value. |
| `perform`, `abort` | The unary calls that start and stop the stored mission. |
| `status` | A streaming feed whose messages give the active waypoint (from 0) at its value path; `state_path` names the target's state in them. |
| `done_states`, `stopped_states` | The target's states that end the mission as done, or as stopped with that state as the reason. |
| `continues_without_operator` | The device flies the mission on when the ground link goes: a capability of the device, which its plugin declares. |

The operation stores the route, performs it and reports the status as `OperateRoute`, as a flown route does. A mission is not paused; the map offers only **Abort**. Abort, the dead man, and the operation closing or lost call the mission's abort, so nobody is left watching a mission the panel let go of — unless the mission declares `continues_without_operator`. Then only an abort stops it: releasing control, the dead man and a closed or lost operation hand it to the device, and the route reads *autonomous*. Aborting it is an intervention in the vehicle, so it belongs to having control: Watch says to take control to abort it and offers no abort, and with control taken the map's **Abort** sends the operation's abort with the element and its mission. The operation calls the mission's abort through the pipeline and reports the route stopped; a refused abort shows the target's message and the mission flies on. One-off calls without a held operation go through the generic invoke (workbench, CLI, MCP) like any other call. Taking control itself sends nothing until a control moves, so a device never reads neutral values as the operator taking over its mission. A store or perform the target refuses ends as refused with its message, and nothing is performed. A cockpit whose mission cannot be built (a call without service or method, a waypoint path that is no list in the store template, a coordinate path not in the waypoint template) is refused when saved.

## Configuration

`Bowire:Control`:

| Key | Default | |
|---|---|---|
| `DeadManMs` | `250` | How long the server waits for a heartbeat before it sends neutral values. |
| `HeartbeatMs` | `80` | How often the panel sends a heartbeat. Must be below `DeadManMs`: a setting that is not is refused with an error naming both keys, because every pause between heartbeats would fire the dead man. |
| `SendIntervalMs` | `50` | The shortest gap between two values the panel sends for one input. |
| `RouteFixTimeoutMs` | `1000` | How long a flown route waits for a position before it stops as lost. |
| `RouteProgressMs` | `250` | How often a flown route reports its progress while its state and active waypoint stay the same. |
| `CheckFeedTimeoutMs` | `3000` | How long Check waits for a feed's first message that it reads. |
| `MaxHoldMs` | `5000` | The longest a server-held session holds a value set on a dead-man binding before it sends neutral. |
| `SessionIdleMs` | `60000` | How long a server-held session waits for a call before it closes, sending neutral. |

Presets come from plugins. A plugin reads its presets from its own configuration; none are fixed in code.
