# Control panel

The control rail drives a target live: named sticks, levers, steppers, switches and buttons send values through method calls, and instruments show what streaming methods report. A drone, a gimbal and a camera zoom are the cases it was built for, but nothing in it knows about them — a plugin preset or a saved cockpit supplies the elements, the bindings and the feeds.

It ships in the `Kuestenlogik.Bowire.Control` package. The contract (`IBowireControlPresets`, `BowireControlPreset` and its records) sits in the core so a protocol plugin can offer presets without depending on the package.

## What a cockpit holds

| Part | What it is |
|---|---|
| **Elements** | The named controls on the deck: `stick_spring`, `stick_hold`, `lever` (one way, or both ways from the centre; optionally springing back), `stepper`, `toggle`, `button`, and the instruments `readout`, `gauge`, `dial`, `lamp`. Each has a layout (horizontal or vertical). |
| **Bindings** | What an input sends. A stick offers `<id>.x` and `<id>.y`, every other control its id. A binding names a method, a JSON template, the value path the value goes into, the range, a neutral value, a dead zone, whether it inverts, and whether the dead man covers it. `TargetKeyPath` names the template field that tells targets apart (`Axis.KeyAxisIndex`). |
| **Feeds** | What an instrument shows: a server-streaming method, its request, the value path read from each message (`PositionList[0].Altitude`, or a list entry picked by a field: `AxisRotations[AxisId=YawAbsolute].Angle[0]`), an optional filter (`IsRemoved=false`) and the range and unit. |
| **Controller mappings** | Which axis or button of a game controller moves which input, numbered as the browser's Gamepad API numbers them. |

Several cockpits can be saved per workspace, by name, and one of them — or a plugin preset — is the default the rail opens with. They live under the workspace: `control/cockpits/cockpit-<name>.json` and `control/default.json`. A save carries the revision it read and is refused with `REVISION_CONFLICT` when another save came first.

Picking a method from discovery fills the binding: the template is built from the method's request schema, the value path is offered from its numeric fields, and a boolean or unsigned field narrows the range.

## The calls

Everything goes through `bowire.control.v1`, transcoded to REST where transcoding carries it:

| rpc | REST |
|---|---|
| `ListPresets` | `GET /api/v1/control/presets` |
| `ListCockpits`, `GetCockpit`, `SaveCockpit`, `DeleteCockpit` | `GET/PUT/DELETE /api/v1/control/cockpits[/{name}]` |
| `GetDefault`, `SetDefault` | `GET/PUT /api/v1/control/default` |
| `Watch` (server streaming) | `POST /api/v1/control:watch` |
| `Drive` (bidirectional) | WebSocket `/api/v1/control/drive` |

Lists are paged with a cursor on the name.

## Driving

The panel opens one `Drive` session. The server opens the bound methods' channels itself, through the invocation pipeline, so a drive call has the same rights, audit and errors as any other call, and the server is the only place that can stop a target when the tab freezes or closes.

The work is split:

- **The client** applies the dead zone, the scaling and the rate limit (`SendIntervalMs` per input).
- **The server** clamps, rejects values that are not numbers, fills the template and sends. It sends the newest value per binding, one after another; reading the panel's stream never waits for the target, so a slow target cannot starve the heartbeat.

Nothing is sent until the panel is armed.

### The dead man

The server sends the neutral value of every binding marked `deadMan` when:

| Cause | When |
|---|---|
| `release` | The last springing element held is let go. The panel stays armed. |
| `dead_man` | No heartbeat for `DeadManMs` — a frozen tab, a tab sent to the background, a lost network. |
| `close` | The panel disarms or closes the session. |
| `stream_lost` | The session's stream ends without a close. |
| `shutdown` | Bowire stops. |

A neutral the target did not take stays owed and is sent again by the next cause, armed or not. After `shutdown` nothing arms again and no new drive starts.

Every cause other than `release` disarms. The session then ignores input until the panel arms again, so a tab that comes back from the background does not resume flying on its own. A binding without `deadMan` keeps its last value: a zoom does not reset because a tab was lost.

One target is driven by one session. A target is the server URL plus service, method and the value of the template's key field; a second session that binds a target already driven is refused with `FAILED_PRECONDITION`, reason `CONTROL_TARGET_BUSY`.

### A game controller

While the panel is armed and the tab visible, the workbench reads the controller once an animation frame and moves the mapped elements as the on-screen ones would move, so dead zone, scaling, rate limit and dead man apply alike. A springing element back at rest lets go. A controller that disconnects, a hidden tab or disarming lets go of everything the controller held. Where each control stands when reading starts is its rest — a trigger reported as an axis rests at −1: arming never sends a control that has not moved.

## Instruments

`Watch` opens every feed's streaming method through the invocation pipeline and carries their messages over one stream, each message once with the ids of the feeds it serves; feeds on the same call share one stream. A stream that ends or fails ends only its own feeds. One stream for all instruments because a browser keeps six HTTP/1.1 connections per host, and a stream per instrument left the third waiting.

The watch runs while the control rail is shown, armed or not. Leaving the rail ends it and disarms the panel. It opens again only when a feed's call changes; the value path, filter, range and unit are read as each message arrives.

## Configuration

`Bowire:Control`:

| Key | Default | |
|---|---|---|
| `DeadManMs` | `250` | How long the server waits for a heartbeat before it sends neutral values. |
| `HeartbeatMs` | `80` | How often the panel sends a heartbeat. Must be below `DeadManMs`: a setting that is not is refused with an error naming both keys, because every pause between heartbeats would fire the dead man. |
| `SendIntervalMs` | `50` | The shortest gap between two values the panel sends for one input. |

Presets come from plugins. A plugin reads its presets from its own configuration; none are fixed in code.
