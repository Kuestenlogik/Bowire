# Control panel: prepare, watch, operate — and a workbench focus mode

## Intent

Operating a cockpit is where the time goes. The server field, the cockpit picker, Design and Arm are preparation,
yet today they stay in the rail's header all through a flight, taking room from the deck. The owner wants
preparation on its own page, the deck alone once armed, and a read-only way to watch the vehicle without steering
it. Beyond the control panel, a focus mode (as in Terracle) gives any stage the whole window.

## Goals

- Three states of the control rail, each with only what it needs:
  - **Prepare**: server, cockpit, Design, **Watch**, **Arm**. Nothing else.
  - **Watch**: the cockpit's deck with live feeds (instruments, map, vehicle, route progress); the controls are
    shown but inert. A slim bar: state, **Arm**, **Back**.
  - **Operate** (armed): the same deck, controls live. A slim bar: ARMED, **Disarm**, the route's state.
- Arm sets every on-screen element to its configured neutral, latching ones included (today only dead-man
  elements are reset). A hardware axis is ignored after Arm until it has passed through neutral once; the deck says
  which stick to centre. Arm is never refused for a deflected stick.
- Watch previews the controls: on-screen and gamepad deflection show live, nothing is sent; it doubles as the
  pre-flight check of the controller.
- Prepare is a short checklist: connection to the target, feeds with data (a position?), a controller found; a
  blocked Arm says why.
- A global emergency key disarms in Operate wherever the focus is: **Esc**. Space keeps letting go of a focused
  stick. In focus mode Esc disarms first; a second Esc (now in Watch) leaves focus.
- Operate holds a screen wake lock. A reload opens the last cockpit in Watch, never armed.
- State changes are announced (aria-live) with text and symbol, not colour alone.
- Arm from Prepare or Watch. Disarm, the dead man, a lost drive or an ended session go to **Watch**, not to Prepare,
  with the reason in the bar: the vehicle stays in view.
- Designing starts from Prepare only; Done returns there.
- A workbench-wide **focus mode** (separate ticket): ⛶ in the header and a shortcut give the active rail's stage the
  whole window, a small floating rail keeps the navigation, Esc leaves. In Control it shows the deck and its slim
  bar only.

## Non-goals

- No change to the drive protocol, the dead man or what arming means.
- No second window for the deck (Terracle's "move into new window" stays out).

## Anti-goals

- Disarm must never be hidden: in Operate and in focus mode it is always one click or one key (Esc) away.
- Watch must never send: no channel opened for inputs, nothing armed, the controls visibly inert.

## Approaches

- **A — prepare page, deck alone once armed** (chosen, with a read-only Watch state per the owner).
- **B — focus mode only, workbench-wide**: useful beyond Control but only helps when switched on each time.
- **C — A now, B as its own ticket** — chosen by the owner (2026-12-12).

## Decided

- Watch is a state of its own, entered from Prepare; feeds run as today without arming.
- Leaving Operate in any way lands in Watch with the reason.
- The rail opens in Prepare with the default cockpit selected, except after a reload of a page that was in Watch
  or Operate: then it opens that cockpit in Watch.

## Follow-up tickets (decided 2026-12-12)

- **A mission that outlives the drive.** Whether a mission flies on when the ground link goes is the device's
  capability, declared by the plugin in its preset (`ControlMission.continues_without_drive`); the core decides
  nothing. Declared: disarm, the dead man and a closed drive leave it running, Watch follows its status feed and
  offers Abort. Not declared: disarm aborts it, as today.
- **One operator per target on a host.** Watch shows when another session on the same Bowire host operates the
  target, and a second Arm there is refused. This is no lock at the target: a pub/sub target takes inputs from
  anyone allowed to publish; a real lock would be a plugin capability (a control lease).
- **Workbench focus mode** as above.

## Left to the builder

- Exact look of the slim bars, the inert controls' styling, keyboard shortcuts for Watch/Back, the focus rail's
  contents beyond the rails and Esc.
