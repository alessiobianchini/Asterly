# Architecture and security

## Architecture

Asterly is a single-user Windows desktop application with an embedded ASP.NET Core API and React client:

1. The desktop tray host (`src/Asterly.Desktop`) starts the API and serves the built web client from its embedded
   static assets.
2. The React client (`src/asterly-web`) calls the API for configuration and room data, and consumes chat runs as
   AG-UI server-sent events.
3. The API (`src/Asterly.Api`) orchestrates room turns, calls the configured LLM provider, and invokes tools exposed
   by enabled plugins. EF Core persists endpoints, bots, rooms, chat history, pending approvals, and audit entries
   in SQLite.
4. The Aspire AppHost (`src/Asterly.AppHost`) runs the API and Vite development server together during development.

## Security model

Asterly is designed for one trusted local user; it does not have user roles or per-room authorization
([decision 0013](decisions/0013-identity-model-single-local-user.md)).

- **Network boundary:** The API binds to and accepts connections only from loopback by default. It checks both the
  socket peer and the `Host` header. Set `Access:AllowRemote` to `true` to permit remote access; this disables those
  loopback checks, so only do so on a network you control, and only over HTTPS (startup refuses a non-loopback
  `http://` binding without a trusted proxy, see "Remote access" in `configuration.md`). Forwarded headers are ignored unless their proxy or
  network is explicitly listed in `ForwardedHeaders:KnownProxies` or `ForwardedHeaders:KnownNetworks`.
- **Authentication:** Each installation creates a random access token in the keys folder beside the database. Protected
  `/api` routes require the token as a bearer token, or a cookie carrying a random session id issued at sign-in; health
  endpoints are exempt. Sessions live in memory, so an API restart signs browsers out and rotating the token revokes
  every session and invalidates every bearer of the old token. Signing out revokes only that browser's session, not
  bearers or other sessions. The desktop sign-in uses a short-lived, single-use code; the cookie is HTTP-only and same-site strict.
  State-changing cookie requests must pass an origin check; anyone with the token or a live session has full access.
- **Device tokens:** The key-file token is the owner token. The owner can also create a labelled **device token** per
  phone, laptop or browser (Settings > General > Devices, `/api/system/access-tokens`; [decision 0024](decisions/0024-per-device-access-tokens.md)).
  A device token is `asterly_dt_` plus 256 random bits, shown once; only its SHA-256 is stored. It signs in like the owner
  token and gives full use of the app, except that only the owner credential can create, list or revoke device tokens or
  rotate the owner token (the server answers 403 to a device, whatever the endpoint). Every session remembers which
  credential made it. Revoking or expiring a device ends its bearer access and its browser sessions at once and cancels
  its open requests, streams included; other devices and the owner are untouched. Rotating the owner token revokes every
  device token as well. The active tokens are loaded into memory at startup, so validating a request never reads the
  database: a database failure cannot admit a token, and the owner token (a file) keeps working, including in recovery
  mode, where device tokens are refused. A restart does not bring back a revoked token. A run that is already going
  continues in the background after its device is revoked. A label names a device, not a verified person, and a device
  token is not isolation: bots with a terminal run as the owner's Windows account and can read the owner token file.
- **Browser and request protections:** The API applies a restrictive Content Security Policy and other security
  headers, same-origin checks for cookie-authenticated writes, and per-client-IP rate limits. These controls do not
  make an intentionally remote deployment a multi-user service.
- **Secrets at rest:** LLM keys and secret-valued plugin settings are protected with ASP.NET Core Data Protection, including the webhook URL of `builtin:notifier` plugins (the URL is the credential) and the connection string of `builtin:sql-readonly` plugins. Other plugin kinds keep their endpoint in plain text, so do not put a password in their endpoint.
  The key ring is stored in the restricted keys folder; on Windows, the key ring is protected with DPAPI. Keep that
  folder with the database when backing up or moving an installation, or saved secrets may become unreadable.

### MCP trust model

An MCP stdio server starts as the Asterly user, before individual tool approvals. The optional administrator-only
`Plugins:Mcp:AllowedCommands` policy checks the configured executable on save, import and connection, and audits
refusals. Where it is set, an http or https endpoint is also checked, but only by the *shape of its address*: loopback
and private addresses are refused, every other address is allowed, and no name is resolved to find out what it
addresses (#942, #947), so `http://internal.corp` passes while `http://10.0.0.5` does not — see
[configuration](configuration.md#mcp-command-policy). It is not a sandbox or a binary-integrity check: arguments, child processes,
PATH resolution and users who can edit administrator configuration remain outside its protection — on the shipped
per-user install that is the account Asterly runs as, see
[what configuration can enforce](configuration.md#what-configuration-can-enforce). See
[configuration](configuration.md#mcp-command-policy) before enabling it.

### Human approval

Each bot has an approval policy, defaulting to `CriticalOnly`:

| Policy | Behavior |
| --- | --- |
| `None` | In normal mode, bot replies and tool calls proceed without human approval. Plugin-specific validation still applies. Turbo Mode runs without approval for every policy, `Always` included. |
| `CriticalOnly` | Replies proceed without approval; tools are approval-gated according to their classification and provider rules. For the local terminal, allowlisted read-only commands use `terminal_exec`, while other commands use `terminal_exec_critical`. |
| `Always` | Each bot reply and tool call is approval-gated. |

Approval requests wait up to `Approvals:TimeoutMinutes` (120 minutes by default); an unanswered request expires
without executing the operation. Stopping a run cancels its pending approval. In Turbo Mode no tool call is ever
approval-gated; bot replies under `Always` remain approval-gated. Tool
exposure and approval policy are computed by the application, not by room instructions or model output.

#### Outbound tools after a private read

`web_fetch` and `web_search` are Tier 0, but for `CriticalOnly` bots outside Turbo Mode they need approval once the run has called any other tool (file, terminal, SQL, MCP and so on; unknown tools count too). This blocks the read-then-exfiltrate pattern: a prompt-injected page cannot make a bot read `.env` and send it in a URL without a human seeing it. A run that only searches or fetches pages is not prompted. The state is per run and is shared by every bot in that run. Each escalation writes an `approval.taint` audit entry. `Always` bots already approve every call; `None` bots and Turbo Mode keep their existing opt-out behaviour.

### Outbound fetches

`web_fetch` reads a URL the model chose, so its guard is connect-time: the host is resolved, any private, reserved or
link-local answer refuses the request, and the socket connects to that vetted address (DNS rebinding cannot slip a
different one in). A system proxy would break that guarantee, because `SocketsHttpHandler` then hands
`ConnectCallback` the *proxy's* endpoint: the check runs against a host the operator configured while the target is
resolved by the proxy instead. `web_fetch` therefore sets `UseProxy = false` (#595) and connects directly. The
consequence is deliberate: on a network that allows outbound traffic only through a proxy, `web_fetch` fails rather
than fetching unvetted. `web_search` and the plugin providers address operator-configured endpoints and go through
`SafeEndpointClient`, where a proxy is still honoured. That assurance differs in kind rather than in strength:
`SafeEndpointClient` vets the host string of every redirect it follows through a local name lookup and never pins
the address it connects to, so with a system proxy the proxy chooses the destination while the check still names the
intended host. Those endpoints are configured by the operator rather than chosen by the model, and their redirects
are refused across origins and on any downgrade to plain HTTP, which is why they stay in scope for a proxy and out
of scope here.

What counts as non-public is decided by prefix rather than by reachability (#625), because
whether a tunnel can actually deliver a packet depends on adapters on the machine that this check
cannot see. An IPv6 answer is fetched only from global unicast `2000::/3`, and inside that range
the mechanisms that carry an IPv4 address within themselves are refused anyway: 6to4 `2002::/16`
(so `2002:7f00:1::` embeds the loopback address `127.0.0.1`), the whole `2001::/23` block — Teredo
`2001:0000::/32`, ORCHIDv2 `2001:0010::/28` and the 6to4 site prefix `2001:0020::/28` — and the
documentation block `2001:db8::/32`. The `/23` is refused as a block rather than mechanism
by mechanism, so a future IETF assignment inside it is already refused instead of needing
another issue (#627). The same prefix rule also guards the operator-configured endpoints:
`IsPrivateOrReservedAddress` is shared with `IsPrivateOrLoopbackHost`, which vets every
redirect hop that `SafeEndpointClient` and `EndpointRedirectPolicy` follow. A private answer
is therefore refused on the model-chosen path and on the operator path alike. NAT64
`64:ff9b::/96` is still unwrapped and its embedded
IPv4 vetted, while the local-traversal prefix `64:ff9b:1::/48` is refused by the `2000::/3` gate,
since unlike `/96` it does not carry a destination address in its low bytes at all. The non-routable
IPv4 blocks are refused too: the TEST-NET ranges `192.0.2.0/24`, `198.51.100.0/24` and
`203.0.113.0/24`, the benchmarking range `198.18.0.0/15`, `192.0.0.0/24`, and the deprecated 6to4
relay anycast `192.88.99.0/24`. A model-chosen URL therefore fails immediately instead of spending
the 30-second timeout on a destination that can never answer.

### Local terminal

The terminal plugin supports PowerShell, `pwsh`, `cmd`, `bash`, and `sh`. Its read-only classifier is a conservative
command allowlist: every command in a pipeline or sequence must start with a recognized inspection command (for
example `ls`, `cat`, `grep`, `git status`, or `git diff`). It rejects redirection, shell substitution, script blocks,
unknown commands, and known write options. A command that is not classified as read-only is not allowed through
`terminal_exec`; use of `terminal_exec_critical` requires approval when the bot policy is `CriticalOnly`.

The plugin requires configured `allowedWorkspaces` and checks its working directory and, for read-only commands,
referenced paths against those roots, including symlinks. This is **not an operating-system sandbox**: an approved
critical command runs as the Asterly process user and can have that user's permissions. Treat workspace and shell
configuration accordingly.

### CLI agent

The CLI-agent plugin runs an allowlisted executable (`claude`, `agy`, `codex`, `gh`) with the same workspace check as
the terminal plugin, and it adds no shell. Two differences matter for the threat model (#458):

- **Output is redacted, not just bounded.** stdout, stderr and the detail of a non-zero exit pass through
  `SecretRedactor` *before* truncation, so a token printed by a subprocess cannot reach the model, the transcript or
  the compaction prompt. A secret split by the truncation limit stays masked because redaction runs first.
- **`--dangerously-skip-permissions` is configuration, not behaviour.** `agy` in print mode used to get the flag
  automatically, which let an internal agent run an external CLI with approvals off. It is now gated behind the
  plugin's `skipPermissions` setting (default `false`) and is never taken from model-supplied arguments: the final
  argument seam drops any model-supplied copy (quotes stripped, so a split token cannot hide it) and re-adds the flag
  only from that setting (#858). The match is on the flag *name*, so `--flag`, `--flag=true` and `--flag:true` all
  count, and a longer name such as `--flag-later` does not (#860). Dropping a model-supplied copy logs a warning
  naming the plugin, so a blocked attempt is distinguishable from one that never happened. The same predicate also
  guards the terminal channel, whose allowlisted shells can start these binaries directly: `FindPrivilegeBypass`
  refuses such a command before it runs, and the refusal names the flag that fired (#860). **Assumption to re-check
  when the vendored CLI changes:** no *other* spelling of the flag is recognised (an `--flag value` form, for
  instance, would not match); if the CLI ever accepts one, add it to `IsSkipPermissionFlag` — both channels read it
  from there.
- **Credential dumps are refused.** `gh auth token` and `gh auth status -t` return a refusal instead of running,
  because `gh` is allowlisted and its arguments pass through. `gh` is kept in the allowlist: `pr view`, `issue list`
  and the connection test still need it.

### Turbo Mode and audit log

Turbo Mode is a room-level opt-in, and it is **full permissions**: in a Turbo room every tool call runs immediately,
with no approval prompt and no supervisor in its path. The tier matrix and the approval gates above are normal-mode
mechanics only. See [decision 0008](decisions/0008-turbo-mode-full-permissions.md).

Toggle it in the chat header or with `Ctrl+Shift+T`; it is off by default. The room's **Turbo Log** records when it was switched on or off. It is not a record of per-call approvals, because in Turbo there are none. Room preferences are included in settings export/import bundles.

Two gates survive Turbo:

- a reply from a bot whose `ApprovalPolicy` is `Always` is still approval-gated;
- the local terminal still refuses commands that reference paths outside the room's allowed folders.

Everything else runs unattended, including destructive commands and external mutations. Enabling Turbo on a room is
itself a security-relevant change, so do not enable it in a room whose bots can reach files, credentials or networks
you are not willing to expose.

**Not active in Turbo Mode.** The deterministic supervisor described in earlier drafts, and the optional
`TurboMode:Tier3Supervisor` (off by default) that would let an LLM review approve a Tier 3 call, are not reachable
from a Turbo run: no approval request is ever produced, so the code that would consult them never executes. The
`TurboMode:Supervisor:*` settings and their deny lists are read by nothing that can act on them and are kept only for
a future gated mode; changing them cannot weaken or strengthen a Turbo room. See
[configuration](configuration.md) for those settings and [approval classification](../APPROVAL_CLASSIFICATION.md)
for the normal-mode tier matrix and limitations.

Asterly writes approval outcomes, executed tool calls, Turbo Mode on/off changes, run-limit events, and room
security-relevant changes to the append-only `AuditEntries` table. The Turbo entries are `turbo.mode_changed`,
recorded when the mode is switched on or off, and `turbo.policy_denied`, recorded when an enable is refused because
`TurboMode:Allowed` is off (issue 680) - the denial is a separate action so it can never be read as a change that
happened, and the room's stored flag is still untouched. In a Turbo room there are no supervisor decisions to record.
There is no API to edit or delete audit entries.
Configuration changes are audited too: `bot.created`, `bot.updated` and `bot.deleted` for bot definitions,
`plugin.created`, `plugin.updated` and `plugin.deleted` for plugins, `endpoint.created`, `endpoint.updated` and
`endpoint.deleted` for LLM endpoints (a `demoted_default` outcome also records an endpoint that lost the default flag
because another one took it), `appsettings.updated` for the app settings page, `settings.imported` for a bundle
restored through the settings import and `settings.exported` for a bundle read through the settings export (issue 1063:
the read hands back decrypted credentials when `includeSecrets` is on, so the entry names that flag and the counts of
rows exported, never a name or a value from the bundle). Each successful mutating request records one entry naming
the fields that changed with their old and new values. Key fields are named but never valued (`apikeyoverride: changed`, not the key),
and a URL or command line is reduced to scheme, host and path, because either can carry a credential.
Tool arguments are redacted using secret-like key names and audit details are truncated at 4,000 characters;
approval comments are not necessarily secret-redacted. Entries include timestamps and may include the room/run, bot,
actor, OS user, or client IP. The table has no room foreign key, so entries survive room deletion and chat-history
clearing. The authenticated, read-only `GET /api/audit` endpoint accepts optional `roomId`, `runId`, and `limit`
filters (default 200, maximum 1,000).
Entries older than `Audit:RetentionDays` (default 180; `0` keeps everything) are deleted once a day, the only
deletion path.

Optional Windows Event Log forwarding copies restricted audit metadata to the Application log for collection via
WEF or a SIEM agent. It is off by default and best effort; a crash or outage may lose the copy. A local user can
still edit the SQLite file or disable forwarding, and administrators can clear the local Event Log. Independently
protected remote collection can provide stronger evidence, not a tamper-proof guarantee. See
[Windows audit forwarding](configuration.md#windows-audit-forwarding) for setup, fields and redaction limits.

### Backup and restore

`POST /api/system/backup` (authenticated) writes a consistent copy of the live database with SQLite `VACUUM INTO`,
which is safe while Asterly is running in WAL mode, unlike copying the file. Backups go to `<database>.backups/`,
readable only by the current OS user, as `mafbot-backup-<UTC time>.db`; the newest 10 are kept. The response returns
the backup `path` and `sizeBytes`. A backup contains everything in the database, including encrypted secrets that only
the original keyring can read: store it as you store the keyring.

The same routine can run on a clock: with `Backup:Scheduled:Enabled` the app writes a copy labelled `scheduled` every
`Backup:Scheduled:IntervalHours` (default 24) and keeps the newest `Backup:Scheduled:Keep` (default 7) of them, so a
machine left running unattended still has a restorable point. Pruning is per label, so `scheduled` copies never delete
manual or `pre-encryption` ones. See [configuration](configuration.md#scheduled-backups).

To restore: stop Asterly, delete the `-wal` and `-shm` files next to the database, replace the database file with the
backup, and start Asterly again.

Before schema upgrades, startup opens an existing database read-only and runs SQLite `PRAGMA quick_check`. If SQLite
reports corruption, Asterly skips database writes and starts in recovery mode; `/api/system/recovery` names the newest
available backup and provides the manual restore guidance. It never restores automatically. The check is linear in
database size: a 94,404,608-byte synthetic SQLite database took 122 ms on this Windows/.NET 11 development machine
(2026-12-18); actual startup cost depends on the database and storage device.
