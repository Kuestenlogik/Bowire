---
# The release's `#` heading: a sentence about this delivery, not the version.
title: Explicit protocols and tighter network rules
version: 2.21.0
---

Hosts can now name their protocols and describe SignalR hubs instead of relying on reflection, and every connection Bowire opens follows the same network rules: TLS where the address asks for it, certificates checked, secrets kept at home and size limits on what a peer can make it hold. There is no breaking change.

## Highlights

### `mqtts://` connects over TLS

A broker address with `mqtts://`, `ssl://` or `tls://` now opens a TLS connection and checks the broker's certificate; a broker that only speaks plain text refuses it. Before, these addresses connected in plain text. Without a port they use 8883. See [MQTT](../protocols/mqtt.md#broker-url-formats).

### Secrets stay out of the reports (#584)

The values passed with `--secret` or `--secret-file` were already masked on the terminal and in JUnit, SARIF and annotations. Now the HTML report of a test run or a flow run and the snapshot files a flow writes mask them too, so a report can be shared without leaking a token. A masked snapshot keeps matching, because the response is masked the same way before it is compared.

### `plugin update` finds a version published minutes ago

`bowire plugin update` and an install without a version read the feed's version list from NuGet's shared HTTP cache, which keeps it for 30 minutes. A plugin published after an install stayed invisible for that long and `update` said it was already current. Both now ask the feed every time. A new test suite runs install, update and uninstall against a real NuGet feed in Docker, which found this (#214).

### A plugin's binding can turn its input around

A plugin's control preset can now set `Invert` and `DeadZone` on a binding, as the panel's own bindings already could. A target whose positive direction is the stick's negative one, such as a gimbal that tilts down on a positive rate, gets the stick the right way round.

### A call that failed to run counts as an error in JUnit

The JUnit report of `bowire test` wrote a call that threw (an unreachable service, a missing plugin) as an `<error>`, but counted it under `failures` and always said `errors="0"`. CI reporters that read the counts showed it as a failed assertion. It now counts under `errors`, as the flow report already did.

### Channel buttons from the channels a camera reports (#1338)

A binding can take its choices from a feed: `ChoicesFeed` names a feed whose value is a list of texts. The video element offers a button per channel the camera reports, from its new `channels` value, so a camera with a night or thermal channel shows that button without a change to the cockpit. The server reads the same feed and sends the name the pressed index stands for; fixed `Choices` still work and win where both are set.

### A trimmed host is warned, not broken

`AddBowire`, `AddBowirePlugins`, `MapBowire` and `BowireProtocolRegistry.Discover` carry `RequiresUnreferencedCode` and `RequiresDynamicCode`. A host published trimmed or with Native AOT now gets a build warning where it calls Bowire, instead of a workbench that fails at run time. Ordinary hosts see no change (#997).

### Describe a SignalR hub instead of reflecting over it

`AddBowireSignalRHub<THub>(methods)` lists a hub's methods as the host describes them, without reflecting over the hub class. A trimmed or AOT host keeps SignalR discovery, and a host can show fewer methods than the hub has (#997).

### Socket.IO and AsyncAPI follow the network rules

Socket.IO clients now use Bowire's shared HTTP client for polling and the same proxy and certificate rules for WebSocket, carry the call's headers on the handshake, and are refused before dialling when the host's allowed targets don't include the URL. An AsyncAPI call checks the server named in the document against the allowed targets, whatever the binding, and its HTTP binding and document download use the shared client too. See [Socket.IO](../protocols/socketio.md#connection) and [AsyncAPI](../features/asyncapi.md).

### gRPC channels present the client certificate

A gRPC client-streaming or duplex channel opened from the workbench with mTLS configured connected without the client certificate, so servers that require one refused it. The channel now presents the certificate like unary and server-streaming calls do.

### Freeform and imported REST requests use every auth helper

A REST request without an OpenAPI document, typed in the freeform builder or imported from Postman, Insomnia, Bruno, Yaak or a `.http` file, ignored the mTLS client certificate, AWS Signature v4, the cookie jar and NTLM / Negotiate / Digest. It now connects exactly like a schema-driven call (#445).

### `workspace export` keeps secret overlays at home

`bowire workspace export` bundled each environment with its gitignored `<env>.secrets.json` merged in, so the secret values ended up in a `.bww` meant for sharing. The export now writes environments as committed and leaves the overlays out; the workbench and `bowire run` still read them as before. See [Workspaces](../features/workspace.md#bowire-workspace-export--import).

### A channel's `done` comes last

When a plugin closed a duplex channel because of a message it had just received, the workbench channel (`/api/v1/channel`) could send `done` before the `sent` for that message, or leave the `sent` out. `done` now always follows the acknowledgement. The Python SDK's conformance run against the released CLI found it.

### Workspace colours are checked before they are drawn

A workspace, environment or preset colour from storage or an imported `.bww` now has to be a plain colour value (`#rgb`, `#rrggbb` with optional alpha, a CSS colour keyword, or a `var(--bowire-…)` token) before it reaches the page. Any other value falls back to the default colour.

### Name your protocols instead of scanning for them

`AddBowireProtocol<T>()` registers a protocol plugin explicitly, and `AddBowire(o => o.ScanForProtocols = false)` turns the assembly scan off, so a trimmed or AOT host lists exactly the protocols it ships without reflection over its assemblies. Sidecar plugins and the disabled list work as before (#997).

### `bowire proxy` checks upstream certificates and guards its CA key

The intercepting proxy now validates an HTTPS upstream's certificate and answers `502` when it fails, instead of accepting any certificate. A dev service with a self-signed certificate needs `--allow-self-signed-upstream`, the same flag `bowire interceptor` already has. The CA's private key (`proxy-ca.pfx`) is written readable by its owner only on Linux and macOS, and an existing file with wider permissions is narrowed when the proxy starts. See [Interceptor](../features/interceptor.md#flags).

### Limits on what a peer can make Bowire hold

A Connect frame, a WebSocket message and a server-sent event are capped at 64 MiB, and an OTLP gzip body at 64 MiB once unpacked; a peer that sends more gets an error frame or a refused body instead of being buffered. A seeded `random` data source that asks for more than 100 000 rows is refused before any row is allocated. A flow id of `.` or `..` is filed as `_` / `__` inside `__snapshots__`, and Slack alerts escape `&`, `<` and `>` in probe names so a name can't ping the channel or hide a link. The limits are listed in [SECURITY.md](https://github.com/Kuestenlogik/Bowire/blob/main/SECURITY.md#hardening-notes).

### The container image starts

Every published `kuestenlogik/bowire` image up to 2.20.0 exited at once: the entrypoint read `dotnet /appbowire.dll`, and the multi-arch publish had cut `ASPNETCORE_URLS` down to `http`. The image now starts `/app/bowire.dll` and listens on port 5080 through `ASPNETCORE_HTTP_PORTS`. A new workflow builds the image the way the release does and starts it, and the persistence examples in the Docker and sidecar guides mount a volume the non-root `app` user can write to (#44).

## Acknowledgements

<Optional. Short. Names contributors who exercised the rc series or
reported the bugs that landed as fixes.>
