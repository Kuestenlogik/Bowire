---
# The release's `#` heading: a sentence about this delivery, not the version.
title: Instruments over the camera, and one pipeline for every run
version: 2.20.0
---

2.20 lays the cockpit's instruments over the camera picture and adds the modern flight instruments a pilot reads there. Underneath, every runner that calls a plugin on its own, benchmarks, flows, monitoring and the scanner, now goes through the same invocation pipeline as the workbench, so the host's target policy holds for all of them. A host locked to its targets now stays locked through redirects and on every endpoint that dials. Scheduled benchmarks gain metrics and a price profile, the scanner reads an MQTT broker's version, and a winget submission that Microsoft's validator refuses no longer goes unnoticed.

## Highlights

### Elements over the camera picture (#1290)

An element can lie over a video instead of taking a place in the layout. It is placed in fractions of the visible picture, without the black bars, so it holds when the panel is resized: across, down, width, height, an anchor point and an order among the other elements over the same video. While designing, an overlay is dragged inside the picture, resized from its corner grip and brought forward or back; dragged out of the picture it goes back into the layout. Any element, overlaid or not, can be drawn transparently, without its background and with an outline that keeps it readable over a busy picture, and at an opacity. A save refuses an overlay that is not valid and names the element. See *Elements over the picture* in the control panel docs.

### Tapes, a horizon and camera dials (#1289)

The flight instruments gain the modern kinds: a speed tape, an altitude tape, a vertical speed scale, a horizon, a heading tape that can pin a bearing, and the camera's azimuth and elevation. Every element now has **settings** of its own, declared by its kind and edited in the row under it in the Elements tab: a tape's step and scale, the horizon's field of view, a dial's range. Plugin presets set them through `BowireControlElement.Settings`.

### One invocation pipeline for every runner (#1168)

Benchmark runs, connection holds, scheduled benchmarks, flow replays and stream watches, monitoring probes and the scanner's protocol probes called plugins directly, each with its own subset of the rules. They now call through `BowireInvocationPipeline`. A target the host's policy refuses runs nothing, and a refusal ends a run before discovery or the first call. `POST /api/security/owasp-scan` refuses a target the policy refuses with `403 urn:bowire:target-not-allowed`, and a candidate URL the policy refuses is reported as a skipped probe instead of being scanned.

### Scheduled benchmarks: metrics and a price profile (#1123)

`bowire bench schedule add` takes `--metric` and `--price-profile`, as `bench run` does. Each scheduled run evaluates the metrics at the profile's rates, records their aggregates beside p95, pins the rates it used, and evaluates metric thresholds. The schedule API and the rail show the last run's metric sums and profile. A profile that is gone from the configuration skips the run with a log line.

### The MQTT broker's version against the CVE database (#1122)

For an MQTT target, `bowire scan` subscribes to the broker's version topic (`$SYS/broker/version` for Mosquitto), reads the version and matches it against the `--cve-db` corpus. A version in range reports the CVE and says the affected feature may be off; no version within the wait is inconclusive, never clean. Further brokers are configured under `Bowire:Security:BrokerVersions`.

### Refused winget submissions are reported (#1047)

`Publish: Winget` checks that every URL in the rendered manifests answers before it opens the pull request, and `Publish: Chocolatey` does the same for the nuspec before the push. A daily `Watch: Winget submissions` reads the microsoft/winget-pkgs pull requests for `KuestenLogik.Bowire` and files the winget tracking issue when the validator refuses one, once per pull request and label. That is how 2.9.1 and 2.10.0 never reached winget while every publish run was green.

### A locked host stays locked (security fixes)

A host locked to its targets (`LockServerUrl`, `ServerUrls`, `AllowedServerUrls`) could still be pointed elsewhere, and a few endpoints trusted what a caller named. These are closed:

- **Redirects.** The HTTP clients followed redirects on their own, so an allowed target could send a locked host on to cloud metadata or an internal service. A redirect is now followed only when its `Location` passes the target policy of the running request. Without a lock nothing changes.
- **Spider, AI scan and reverse proxy.** `/api/security/spider`, `/api/ai/security-scan` and `/api/tools/reverse-proxy/start` dialed a caller-named URL without asking the target policy. They now refuse a target outside the lock with `403`, like the other dialing endpoints.
- **Per-user storage.** With tenancy on, a signed-in user could name another user's slot through `storageRoot`. A tenant that names a storage root is refused with `400`.
- **OAST.** Re-registering a live correlation id replaced it, so anyone who knew the id could read its interactions with a key of their own. Only the caller holding its secret may re-register it; anyone else gets `409 Conflict`.
- **Mock.** A recording's `responseBodyFile` could name any file on the mock host. It is resolved against the recording's directory and refused when it leaves it; the step then answers with its inline response.

### Fixes

- **CLI: plugin ids.** `bowire plugin uninstall ..` resolved to the plugin directory's parent and deleted it, with the default layout the whole `~/.bowire` directory. Install, update, inspect, uninstall and a sidecar manifest's `packageId` now accept only package ids and stay inside the plugin directory.
- **CLI: `jwt tamper`.** A segment that is not base64url reports an undecodable token instead of crashing. The hints name the real option, `--alg-none`, and the docs list the real flags.
- **OAuth sign-in.** The callback page may run its one script, so the popup flow completes again.
- **REST.** A body goes out with the `Content-Type` its headers declare; a form, XML, plain text or a merge patch was sent labelled as JSON.
- **Workbench shortcuts.** Single-key shortcuts leave Ctrl, Cmd and Alt combinations to the browser, and Ctrl+Enter in a request editor sends the request once instead of twice.

## Breaking changes

### A locked host follows a redirect only to an allowed target

A host that locks its targets now follows an HTTP redirect only when the redirect's target is in `ServerUrl`, `ServerUrls` or `AllowedServerUrls`. A call whose allowed target redirects to another host, for example a sign-in or a CDN, now fails at the redirect. Add the redirect's target to `AllowedServerUrls` if it should be reached. A host without a lock follows redirects as before.

### A tenant can no longer name a storage root

With per-user storage on, a request that sets `storageRoot` is refused with `400`. Each user keeps their own slot; a host without tenancy still takes `storageRoot`.
