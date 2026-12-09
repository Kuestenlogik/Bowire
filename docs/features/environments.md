---
title: Environments
summary: 'Named environments with {{var}} placeholder substitution.'
---

# Workspaces

A **workspace** is Bowire's project-folder abstraction. Every URL you discover, every collection, every recording, every benchmark, every flow, every `{{var}}` you reference lives inside one. The workbench always has exactly one active workspace; switching workspaces switches every list, every URL binding, and the variable resolution table all at once.

Workspaces replace the v1.x **Environments** concept. Where v1.x had a separate Environments rail and a separate Workspaces rail, v2.1 folds both into one: env vars are now **workspace-scoped** and ship in the same `Kuestenlogik.Bowire.Workspaces` package as the rail itself ([release notes — Welle 2](../release-notes/v2.1.0.md#welle-2--rail-prefix-dropped-interceptor-consolidated-325)). The `Kuestenlogik.Bowire.Rail.Environments` package was retired in v2.1.

> **ASP.NET environments are unchanged.** This page is about Bowire workspaces. ASP.NET's `Development` / `Staging` / `Production` environments (`appsettings.Development.json`, `IHostEnvironment`, etc.) are a separate concept and are not affected by anything described here.

## The Workspace switcher

The topbar's left cluster shows the active workspace's name, color chip, and a chevron. Click the chevron to open the switcher dropdown.

The dropdown lists every workspace with:

- A color chip (the same swatch shown in the topbar)
- The workspace name
- A last-used timestamp
- Hover-revealed `…` menu — Rename, Duplicate, Export to `.bww`, Delete

Below the list:

- **+ New workspace** — opens the create dialog (name, color picker, optional URL seed)
- **Import workspace…** — accepts a `.bww` file
- **Manage workspaces…** — opens the Workspaces rail full-pane editor

Pick a workspace and the workbench swaps every sidebar list in-place: URLs, collections, recordings, benchmarks, flows, env vars. The change is animation-free so the operator never loses orientation.

## Color picker

Each workspace carries a color from Bowire's tasteful palette (sky / emerald / amber / violet / rose / slate). The color shows up in:

- The topbar workspace chip
- The switcher dropdown
- The browser favicon while the workspace is active (the Bowire mark is tinted with the workspace color)
- Recording / collection / flow row decorations when surfacing cross-workspace lists

Pick a color when creating the workspace; change it later via **Rename… → Color**. Color is purely visual — no behaviour hangs off it.

## URL bindings are per workspace

When you add a source URL in the Discover rail, the binding is stored against the **active workspace**, not against the Bowire install. Switch to another workspace and the URL list switches with it.

This is the v2.1 fix for the v1.x complaint "I added `http://localhost:5001` in my Petstore project and now it shows up in my Acme project too". URLs live in `bowire_ws_<id>_server_urls` in localStorage (or in the workspace's on-disk directory if you're using `Workspace.Git`); the legacy install-wide `bowire_server_urls` key migrates into the first workspace on first boot of v2.1.

## Machine scope vs. workspace scope

Bowire stores two kinds of state:

| Scope | Lives in | Examples |
|---|---|---|
| **Workspace** | `bowire_ws_<id>_*` keys + the workspace's `.bww` / directory | URLs, collections, recordings, benchmarks, flows, env vars, secrets, presets |
| **Machine** | Bowire's app storage (`~/.bowire/app.json`) | The list of workspaces itself, the active workspace id, theme preference, plugin install state, rail enable/disable, settings.json |

The line is deliberately drawn around "things that should travel with a `.bww`" vs. "things that describe this Bowire install". The Workspaces rail (workspace list itself) lives in machine scope — the operator's list of projects describes the operator's machine, not any one project.

## Environment variables (`{{var}}`)

Variable substitution is per-workspace. Anywhere a request needs a value — body JSON, metadata, the URL field — you can use `{{name}}` placeholders. Before the request fires, Bowire substitutes them from the workspace's env-var table.

```json
{
  "userId": "{{userId}}",
  "token": "{{apiKey}}",
  "host": "{{baseUrl}}"
}
```

If a placeholder has no matching variable it is left untouched (`{{userId}}` stays as-is) so typos are visible instead of silently producing empty strings.

To emit a literal `{{name}}` without substitution, double the braces: `{{{{name}}}}`.

### Source prefixes

`{{name}}` resolves through workspace variables and globals by default. Prefixes route the lookup to a specific source:

| Prefix | Example | Source |
|--------|---------|--------|
| `env.` | `{{env.baseUrl}}` | Active workspace + globals (same as bare) |
| `prev.` | `{{prev.token}}` | Last response body (JSON path) |
| `step<N>.` | `{{step1.id}}` | Response of step N in the active recording |
| `runtime.` | `{{runtime.now}}`, `{{runtime.uuid}}` | Built-in system values (see below) |
| `secret.` | `{{secret.apiKey}}` | Workspace-scoped secrets (in-memory) |
| `captured.` | `{{captured.token}}` | Values written by a pre/post script |
| `ai.` | `{{ai.subject}}` | Session-cached AI-suggested values |
| `keyring.` | `{{keyring.github.com/deploy-bot}}` | OS credential store — Windows Credential Manager / macOS Keychain / libsecret (see below) |
| `vault.`, `awssm.`, … | `{{vault.secret/app#token}}` | A secret store — HashiCorp Vault, AWS Secrets Manager (`awssm.`), Azure Key Vault (`akv.`) and, as its package lands, 1Password (`onepassword.`) (see below) |

### OS keyring (`keyring.*`)

`{{keyring.service/account}}` reads a secret straight from the operating system's credential store, so a real credential never has to live in a workspace file, an env-var table, or a shared collection. The reference names a service (mandatory) and an account (optional):

- A **plain** reference is split on the first `/`: `{{keyring.github.com/deploy-bot}}` looks up account `deploy-bot` under service `github.com`; `{{keyring.vault/team/bot}}` looks up account `team/bot` under service `vault`; `{{keyring.stripe-key}}` looks up the bare service `stripe-key`.
- A reference that starts with a **URL scheme** (`<scheme>://`) is split on the last `/` after the host, so the service keeps its path: `{{keyring.https://api.example.com/v1/deploy-bot}}` looks up account `deploy-bot` under service `https://api.example.com/v1`, and `{{keyring.https://api.example.com/deploy-bot}}` account `deploy-bot` under `https://api.example.com`. A host-only URL (`https://api.example.com` or `https://api.example.com/`) is a service without an account.
- `%2F` (any case) writes a `/` that does not split, in either part: `{{keyring.https://api.example.com/v1/team%2Fbot}}` looks up account `team/bot` under `https://api.example.com/v1`. `%25` writes a `%`, so a literal `%2F` is `%252F`. No other escape is decoded.

| Platform | Backend | Store a value with |
|----------|---------|--------------------|
| Windows | Credential Manager (`CredRead`, generic credentials) | PowerShell `CredentialManager` module, node-keytar, or Python `keyring` (blob decoded UTF-16LE) |
| macOS | Keychain | `security add-generic-password -s <service> -a <account> -w <secret>` |
| Linux | libsecret | `secret-tool store --label=<l> service <service> account <account>` |

The read is **local-first and on-demand**: nothing leaves the machine, and the store is only touched for a reference a request actually contains — Bowire never enumerates it. Resolved values are masked in the UI and scrubbed to `***` at every export boundary (recordings, HAR/curl export, collection share), exactly like `{{secret.*}}`.

The source ships in the optional **`Kuestenlogik.Bowire.Keyring`** package (bundled in the standalone CLI; embedded hosts add it explicitly). When the package isn't installed — or an operator switches the **OS Keyring** module off in **Settings → Modules** — `{{keyring.*}}` placeholders are left intact so a missing credential surfaces loudly instead of sending an empty value. A machine-wide kill-switch is `Bowire:Keyring:Enabled=false`.

For CI, the same resolution is available headless: `bowire test <flow.json> --keyring` reads every `{{keyring.*}}` ref the flow touches from the runner's credential store, so pipeline secrets stay out of the flow file and the `--env-file`.

### Secret stores (`vault.*`, …)

A team's credentials often live in a secret store already. A reference names a secret there, and Bowire reads it when a request needs it: `{{vault.secret/harbor/api#token}}` is the field `token` of the secret `harbor/api` in the Vault mount `secret`.

Each store is its own package, so a host that does not use it carries no client for it:

| Prefix | Store | Package | Reference |
|--------|-------|---------|-----------|
| `vault.` | HashiCorp Vault | `Kuestenlogik.Bowire.Secrets.Vault` | `vault.<mount>/<path>#<field>` |
| `awssm.` | AWS Secrets Manager | `Kuestenlogik.Bowire.Secrets.AwsSecretsManager` | `awssm.<secret-id>` or `awssm.<secret-id>#<field>` |
| `akv.` | Azure Key Vault | `Kuestenlogik.Bowire.Secrets.AzureKeyVault` | `akv.<vault>/<name>` or `akv.<vault>/<name>/<version>` |
| `onepassword.` | 1Password | `Kuestenlogik.Bowire.Secrets.OnePassword` (planned, #1159) | `onepassword.Staging/api/credential` |

Install one into the standalone CLI with `bowire plugin install Kuestenlogik.Bowire.Secrets.Vault`; an embedding host adds a package reference. A reference whose package is missing is not sent: the workbench says which package to install, and `bowire test` stops with that message and exit code 2.

**Vault.** The first segment of the reference is the mount, the rest up to `#` the path, and after `#` the field. Without a field, a secret with a single field gives that field. Key/value version 2 is read unless `VAULT_KV_VERSION=1`. Bowire connects as the Vault CLI does, so CI needs no Bowire-specific credentials:

- `VAULT_ADDR`, and `VAULT_NAMESPACE` where one is used;
- a token from `VAULT_TOKEN`, or from `~/.vault-token` after `vault login`;
- or AppRole, with `VAULT_ROLE_ID` and `VAULT_SECRET_ID`.

**AWS Secrets Manager.** The reference is the secret's name or ARN, optionally followed by `#` and a field of a secret stored as a JSON object: `{{awssm.prod/db#password}}`. Without a field the whole secret string is used; a binary secret is given as base64. The current version (`AWSCURRENT`) is read. Bowire builds the client as the AWS CLI does, so CI needs no Bowire-specific credentials:

- credentials from the default chain: `AWS_ACCESS_KEY_ID` and `AWS_SECRET_ACCESS_KEY` (and `AWS_SESSION_TOKEN`), `AWS_PROFILE` and the shared files, SSO, web identity (e.g. GitHub Actions OIDC), or the container or instance role;
- the region from `AWS_REGION` or the profile;
- `AWS_ENDPOINT_URL` where an endpoint other than AWS's is wanted.

**Azure Key Vault.** The reference is the vault, the secret's name and, optionally, a version: `{{akv.my-vault/db-password}}` reads the current version of `db-password` from `https://my-vault.vault.azure.net`, `{{akv.my-vault/db-password/<version>}}` the version named. A vault with a dot in it is a host, for the national clouds: `{{akv.my-vault.vault.azure.cn/db-password}}`. Bowire signs in with `DefaultAzureCredential`, as Azure's CLI and SDKs do, so CI needs no Bowire-specific credentials:

- a service principal from `AZURE_TENANT_ID`, `AZURE_CLIENT_ID` and `AZURE_CLIENT_SECRET` (or a certificate);
- workload identity (e.g. GitHub Actions OIDC with `azure/login`), or a managed identity on Azure;
- or the developer's own sign-in: Visual Studio, `az login`, `Connect-AzAccount` or `azd auth login`.

As Azure's SDK does by default, a token goes only to a server whose challenge names the vault's own domain.

The read is **on demand and read-only**: only a reference a request contains is read, each one once per workbench session or test run, and nothing is ever written to the store. Read values are masked like `{{secret.*}}`: scrubbed to `***` at every export boundary (recordings, HAR/curl export, collection share), held back as references in code, CLI and `.http` exports, and masked in every `bowire test` report (console, JUnit, SARIF, HTML, annotations and the `bowire.test.run` MCP result). An explicit `--env vault.secret/app#token=…` wins over the store.

The workbench reads them through the `SecretSources` gRPC service, also reachable as `GET /api/v1/secret-sources` (the known stores, paged, and whether each is installed) and `POST /api/v1/secrets:resolve`. Like the keyring endpoint, it hands a value to whoever may use the workbench, and only the workbench calls it; no MCP tool returns a secret value.

### AI-suggested values (`ai.*`)

`{{ai.subject}}` asks the configured AI provider for one plausible value for a variable named `subject` and caches it for the session (requires the **AI Assistant** module). The value is fetched once, just before the first send that references it, so the same request body stays stable across retries.

**Re-roll.** Put the caret inside an `{{ai.…}}` reference and a small preview popover shows the current value with a **↻** button. Click it to discard the cached value and regenerate — useful when the first suggestion doesn't fit. The fresh value replaces the cached one, so the next send uses it.

**Deterministic seed for CI.** The CLI has no AI provider, so `bowire test <flow.json> --ai-seed <seed>` resolves every `{{ai.*}}` ref to a stable value derived from the seed + the ref name (`name-<hash>`) instead of calling a model. The same `(seed, ref)` always produces the same value, so a flow's requests are byte-reproducible across runs and machines — pin your assertions against the seeded value.

### System variables (`runtime.*`)

These don't need to be defined anywhere — they resolve at substitution time. Useful for JWT claims (iat/exp), correlation IDs, and any time-bound or random values in test requests.

| Placeholder | Value |
|-------------|-------|
| `{{runtime.now}}` | Current Unix timestamp in seconds |
| `{{runtime.now+N}}` / `{{runtime.now-N}}` | `runtime.now` + / - N seconds (e.g. `{{runtime.now+3600}}`) |
| `{{runtime.nowMs}}` | Current Unix timestamp in milliseconds |
| `{{runtime.timestamp}}` | Current ISO 8601 timestamp |
| `{{runtime.uuid}}` | Random RFC 4122 v4 UUID |
| `{{runtime.random}}` | Random integer in [0, 2^32) |

### Legacy `${name}` syntax

Bowire's original Bash-style placeholders (`${name}`, escape `$${name}`) still resolve through the same dispatch table for backwards compatibility, but they are **deprecated** ([#145](https://github.com/Kuestenlogik/Bowire/issues/145)). Every new surface (autocomplete, AI prompts, empty-state copy, examples in this doc) emits the canonical `{{name}}` form only.

To convert a workspace in one go, open **Settings → Data → Migrate ${name} → {{name}}**. The migration walks every recording, collection, freeform request, flow, env var and global, rewrites in place, and persists the change immediately. It is idempotent: re-running on already-migrated data does nothing.

A one-time toast surfaces on workspace load when legacy placeholders are detected; **Migrate now** runs the same conversion the Settings action does, **Snooze** dismisses it for this workspace.

## Where variables are substituted

Substitution happens client-side, just before the request is sent. It applies to:

| Location | Example |
|----------|---------|
| Request body JSON | `{ "user": "{{userId}}" }` |
| Metadata values | `Authorization: Bearer {{token}}` |
| Server URL field | `https://{{baseUrl}}` |
| Channel send messages (duplex / client streaming) | Same as request body |
| Compose rail URL / body / headers | Same dispatch table |

Metadata **keys** are not substituted — only values.

**Per-frame resolution in streaming sends.** For duplex / client-streaming channels (WebSocket, gRPC), substitution runs on **every** outbound frame, not just the initial connect. So `{{runtime.now}}` / `{{runtime.uuid}}` produce a fresh value per frame, and the async sources (`{{ai.*}}` / `{{keyring.*}}` / the secret stores) are prefetched per frame before substitution — a frame that references one resolves it live instead of sending a stale or empty value.

## The `.bww` file format

A workspace is portable. The Workspaces rail's per-row **Export to `.bww`** action writes a single JSON file containing the full workspace state: URLs, collections, recordings, benchmarks, flows, env vars, globals, presets. Import via the switcher's **Import workspace…** entry or by passing a `.bww` path to the create dialog.

The full schema reference lives at [docs/features/workspace.md](workspace.md) — same canonical v2 envelope produced by both the workbench's Save-as flow and the `bowire workspace export` CLI.

## The Workspaces rail

Open the Workspaces rail from the rail strip for the full-pane editor. It surfaces:

- The workspace list with manual ordering (drag-handle on each row) and a sort dropdown (last-used / created / alphabetical / manual) (#279)
- A workspace detail pane showing URLs, collections, recordings, env vars, secrets
- Per-row trash icon (soft delete; restorable from the topbar's aggregated Trash drawer)

Operator-saved sort preference + manual ordering persist in `bowire_workspaces_sort` and survive a rebuild of the underlying workspace list.

## Persistence

Workspace state is stored in two places, kept in sync:

1. **Browser localStorage** (`bowire_ws_<id>_*`, `bowire_workspaces`, `bowire_active_workspace_id`) — instant updates, no server roundtrip.
2. **Disk** at `~/.bowire/` — survives browser changes, profile switches, and CLI runs. The same folder used for plugins.

On startup, Bowire loads from disk first, so opening Bowire in a fresh browser still shows your workspaces. Every change is debounced (400 ms) and pushed back to disk.

## REST API

The disk store is also exposed as a tiny REST API for tooling and CI scenarios:

| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/bowire/api/workspaces` | `GET` | Returns the workspace list |
| `/bowire/api/workspaces/<id>` | `GET` | Returns one workspace's full document |
| `/bowire/api/workspaces/<id>` | `PUT` | Replaces the document (validates JSON) |
| `/bowire/api/workspaces/<id>` | `DELETE` | Soft-deletes the workspace |

The browser uses these endpoints internally; you can call them yourself to seed workspaces from a script.

The legacy `/bowire/api/environments` endpoints stay mounted for one release window so existing CI scripts keep working — they now route to the active workspace's env-var table.

## Tips

- Use a separate workspace per project / customer. Switching is cheap; the topbar chip + favicon tint give you visual confirmation you're in the right one.
- Pick distinctive colors for your most-active workspaces. The favicon tint is the fastest "am I in Prod?" check.
- Combine with [Collections](collections.md) and [Recordings](recording.md) to ship a smoke-test bundle as a single `.bww` export.

## Screenshot

![Workspaces rail — Harbor demo expanded with Sources / Environments / Collections / Recordings sub-tree + Acme staging + Globex prod siblings; detail pane shows color picker](../images/screenshots/workspaces-switcher.png)

<!-- TODO: capture topbar workspace-switcher dropdown specifically (color chips, last-used timestamps, + New / Import buttons) — current capture shows the Workspaces rail, which tells a complementary story. -->


## See also

- [Workspace file format](workspace.md) — the `.bww` schema reference + the `Workspace.Git` per-entity directory layout
- [Collections](collections.md) — managed from the Compose rail; ride along in the workspace's `.bww`
- [Export & import](export-import.md) — `.bww` round-trips, HAR / cURL / Postman interchange
- [Settings](settings.md) — the `Workspaces` rail toggle + the `${name}` → `{{name}}` migration action
