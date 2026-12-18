# One operator per target on a host (#1211)

## Intent

Watch lets a second person look on from another browser. Nothing must let them take control of what the first
person steers, and both must see who operates a target. This is a host-side rule: it is no lock at the target. A
pub/sub target takes inputs from anyone allowed to publish; a real lock would be a plugin capability (a control
lease), out of scope.

## Decided by the owner (ticket, 2026-12-12 and 2026-12-13)

- `Bowire:Control:TakePolicy` (the ticket's `ArmPolicy`, named after #1213 renamed Arm to Take control):
  - `OnePerTarget` (default): a take on a target another session of this host operates is refused; other targets
    stay free.
  - `Shared`: any number of sessions may take control, the same target included; Watch still shows the others.
  - An unknown value is refused at start, naming the key and the allowed values.
- **What a target is:** per axis, as today (2026-12-13): server URL, service, method and the binding's target key
  value. A pilot on axes 0–3 and a payload operator on axes 4–6 share one vehicle; a shared zoom collides.
- An operate session belongs to the signed-in user; two tabs of one user are two sessions. `OnePerTarget` holds
  across all users of the host.
- Watch names the operating user only where that crosses no workspace boundary; otherwise "another session".
- An administrator may take over a running session: the old session gets its neutral values as with the dead man,
  and its rail lands in Watch with "taken over by <name>". Other users cannot.
- Take, release, refusal and takeover go to the audit log with user, target and cockpit. Under impersonation, both
  identities are recorded.
- Every signed-in user may take control; there is no separate permission.

## Design

**The claim moves from open to take.** Today `OperateRpc` claims the targets when the stream opens. From now on,
`OperateSession.TakeAsync` claims them after the reachability check. A busy target answers `take_refused` with the
reason, naming who operates it as Watch would. The claim is released by:

- every neutralise that ends control: dead man, `stream_lost`, `shutdown`, `taken_over`;
- release;
- close.

Opening a session no longer claims anything. Opening channels sends nothing, so a second panel can prepare and
watch freely. This also makes "take again after the dead man" and takeover consistent: control and claim are the
same thing.

**The registry (`OperateSessions`)** keeps, per session:

- its targets;
- its owner: subject, display name, impersonating actor;
- its cockpit name.

It also reports changes per server URL. Under `Shared`, a claim always succeeds but is still recorded, so Watch
still sees it.

**Watch shows the operators.**

- `OperateOpened` carries a `session_id`.
- `WatchEvent` gains `operators`: the sessions in control of this server URL, each with:
  - `session_id`;
  - `who`: the display name when it is the same user (another tab), otherwise empty, and the rail says "another
    session";
  - whether it drives axes this panel binds.
- The rail leaves out its own session. Prepare and the state bar show "Operated by another session" or "You operate
  this target in another tab".
- Take stays enabled: under `Shared`, or with disjoint axes, a take is allowed, and a refusal says why.

The workspace boundary: the host has no shared workspaces (each user has their own storage slot, and there is no
member model). So the only case where a name crosses no boundary is the user's own other tab. If shared workspaces
arrive later, naming members is a follow-up.

**Administrator takeover.**

- `OperateTake.take_over`: honoured only for an administrator (`BowireAdminGate`, passed in by the endpoint as a
  predicate, because `OperateRpc` has no `HttpContext`).
- Every session holding a conflicting target is neutralised with cause `taken_over`, and `OperateNeutralised.by`
  carries the administrator's display name. Their claims are freed, then the new session claims.
- A non-administrator's `take_over` is refused like a busy take.
- The rail offers "Take over" next to a busy refusal when `/api/me` says `canAdminister`.

**Audit.**

- `BowireAuditLog.Record(action, actor, actingAs, detail)` with these actions:
  - `control.take`;
  - `control.release`, also for dead man, close and lost: detail names the cause;
  - `control.take_refused`;
  - `control.taken_over`.
- `actor` is the real caller and `actingAs` the impersonated identity, or the same user.
- The detail is the target (server URL, the services), the cockpit name and the reason.
- `OperateOpen` gains `cockpit`, the panel's cockpit or preset name.
- Single-user installs log with the local user name. This is the same log, so a laptop has the record too.

**Docs.** `docs/architecture/control-panel.md` gets a section "One operator per target":

- the policy;
- that this is no lock at the target;
- the audit lines.

The release note covers the policy setting and the claim moving to take, which is breaking for API clients that
expected `CONTROL_TARGET_BUSY` on open.

## Slices (each shippable and tested on its own)

1. **Claim at take, the policy.** `TakePolicy` option with start-up validation; claim in `TakeAsync`, free on the
   neutralise causes, release and close; `take_refused` for a busy target.
   - Tests: two sessions on one host, under both policies. The second take is refused, and is free again after the
     first releases, closes or is dead-manned. Disjoint axes stay free.
2. **Operators in Watch.** `session_id`, the registry change feed, `WatchEvent.operators`, the rail notice.
   - Tests: Watch reports another session's take and release; the rail shows the notice and hides its own session.
3. **Owner and audit.** Subject and impersonation captured at open; `cockpit` on open; the audit lines.
   - Tests: an audit line per take, refusal and release, with both identities under impersonation.
4. **Administrator takeover.** `take_over`, `by`, the rail's Take over button and the "taken over by" note.
   - Tests: an administrator takes over, and the old session sends neutral and lands in Watch. A non-administrator
     is refused.
5. **Docs and release note.**

## Left to the builder

The wording of the notices (en and de, idiomatic) and the exact proto field numbers.
