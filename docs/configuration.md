# Configuration

Asterly reads standard ASP.NET Core configuration sources. Values in `appsettings.json` can be overridden with
environment variables using double underscores, for example `Limits__MaxTokensPerRun=2000000`.

## NuGet lock files

After an intentional package or SDK update, install the exact SDK in `global.json` and refresh every project lock
from the repository root:

```powershell
dotnet restore Asterly.sln --force-evaluate --source https://api.nuget.org/v3/index.json
```

Commit the changed `packages.lock.json` files with the update. CI and standalone publishing restore in locked mode;
if that fails with a lock mismatch, check the intended package or SDK change, run the command above and review the
lock-file diff. Ordinary restores of the Desktop project and its API dependencies include the SDK's single-file
analyzer (`Microsoft.NET.ILLink.Tasks`). Its version follows the SDK, so update `global.json` and the lock files
together when bumping the SDK. The committed release runtime graph is `win-x64`.

Dependabot scans NuGet projects under `/src/*` and `/tests/*`; its grouped updates combine the same package across
project directories. The `/.config` dotnet-tool manifest is intentionally excluded: `aspire.cli` is protected by a
separate SHA-256 and signature record in `.github/aspire-cli-integrity.json`, so a tool bump needs a coordinated
integrity-record update. If a Dependabot project update omits a changed lock file, run the restore command above and
commit the generated lock files in that PR. The repository cannot run Dependabot's updater locally; the first
post-merge project update is needed to confirm that its NuGet updater refreshes these lock files. If it does not, a
small follow-up can add a repository-owned lock-refresh script and wire it into a Dependabot-only CI path; workflow
changes are outside the approved scope of this change.

## Application settings

| Key | Default | Description |
| --- | --- | --- |
| `ConnectionStrings:DefaultConnection` | `Data Source=mafbot.db` | SQLite connection string. |
| `DataProtection:KeysPath` | `<database file>.keys` beside the database | Optional Data Protection key-ring directory. |
| `Audit:EventLog:Enabled` | `false` | Forward saved audit metadata to the Windows Application Event Log. See [Windows audit forwarding](#windows-audit-forwarding). Machine policy can force it on ([machine policy values](#machine-policy-values)). |
| `Audit:EventLog:Source` | `Asterly` | Pre-registered Application Event Log source; changing it requires a restart. |
| `Approvals:TimeoutMinutes` | `120` | Minutes before an unanswered approval expires; must be positive. Fractional values are allowed. When the key is missing or not positive the code falls back to `30` minutes, so an invalid value silently shortens the window. |
| `Approvals:ApprovalOverrides` | `{}` | Per-tool tier overrides; see [approval classification](../APPROVAL_CLASSIFICATION.md). Invalid tiers fail application startup. |
| `Limits:MaxTurnsPerRun` | `50` | Global maximum bot turns per run. A room may set a lower cap. |
| `Limits:MaxTokensPerRun` | `5000000` | Fallback per-run token budget across model calls (`0` = unlimited). An LLM endpoint and a room can override it, see "Token budget" below. Provider usage is used when available; otherwise Asterly estimates at four characters per token. |
| (fixed) chat message length | `100000` characters | `POST /api/rooms/{id}/chat` returns 400 "Message is too long" above this and stores nothing. Not configurable yet. |
| `TurboMode:Allowed` | `true` | Administrator policy for Turbo Mode. `false` forbids it everywhere: enabling it in a room returns 403 and writes a `turbo.policy_denied` audit entry, every room reports it off, and a run started under the policy uses normal approvals even where the room's stored flag is still on. Read-only at runtime - not in the database and not writable through the settings API, so it cannot be lifted from a browser session or with the access token alone. It is not, however, enforced against the Windows account that owns the install: see [what configuration can enforce](#what-configuration-can-enforce). A value that is present but cannot be read as a boolean (`"TurboMode": null`, `"TurboMode": false` written where the object belongs, an empty environment variable) also forbids it, so a mistake fails closed. Set it in `appsettings.json` or as `TurboMode__Allowed=false`; `appsettings.user.json` sits beside the database and is user-writable, so it cannot raise this key: when the other sources forbid it - including forbidding it only in a form that cannot be read as a boolean - that verdict is pinned after the file is read. The same pin rule applies to `Approval:MinimumPolicy` below. Startup logs the resolved policy verdict and whether an administrator pin was applied. A malformed or unreadable `appsettings.user.json` is skipped, not fatal, and startup warns once with the file path (without logging its contents); it applies none of its settings. The file can still restrict Turbo Mode on itself. |
| `Approval:MinimumPolicy` | unset (no floor) | Administrator floor for each bot's approval policy: `CriticalOnly` or `Always`. A write below it returns 403 naming this key and records a `bot.policy_denied` audit entry instead of a row; a bot already stored below it runs and reads as the floor while the stored value stays untouched, so removing the floor restores the user's own choice. Present but unreadable (typo, `null`, empty environment variable) applies `CriticalOnly` and logs a startup warning, so a mistake fails closed, and `appsettings.user.json` cannot lift it - same pin rule as `TurboMode:Allowed`. Unset means no floor, i.e. the pre-829 behaviour. It restricts misconfiguration and a leaked access token, not the account that owns the install: see [what configuration can enforce](#what-configuration-can-enforce). Turbo Mode is unaffected by it. |
| `Plugins:Mcp:AllowedCommands` | unset | Administrator allowlist for configured MCP stdio executables. Unset preserves existing behavior; an empty or malformed list denies all commands. See "MCP command policy" below. While it is set, an http or https endpoint is allowed unless its address is loopback or private, see `Plugins:Mcp:AllowPrivateUrlEndpoints` below. |
| `Plugins:Mcp:AllowPrivateUrlEndpoints` | unset (false) | Opt-out for the MCP endpoint address rule (#942), consulted only where `Plugins:Mcp:AllowedCommands` is set. `true` allows endpoints on loopback or private addresses again; anything that cannot be read as a boolean is false, so a mistake fails closed. Like the allowlist it relaxes it is read-only at runtime, and `appsettings.user.json` cannot lift it: what holds is the answer the administrator's own sources gave, pinned before the file is read. See "MCP command policy" below. |
| `TurboMode:Tier3Supervisor:Enabled` | `false` | **Security warning.** When on, an LLM (the default endpoint) reviews escalated Tier 3 calls and can *allow* one without a human; when it is unsure it escalates. A model's verdict is not a deterministic check and can be wrong or manipulated through tool arguments, so enabling it weakens the human-approval guarantee. The room rules are not part of its prompt (decision 0007). Only reachable in a gated Turbo mode: in Turbo Mode as it is today (full permissions, decision 0008) nothing reaches it. |
| `TurboMode:Tier3Supervisor:TimeoutSeconds` | `30` | How long that review may take before the call is escalated to a human. |
| `TurboMode:Supervisor:MaxToolCallsPerRun` | `250` | Tool calls allowed before further calls require approval, in a gated Turbo mode. Not consulted when Turbo Mode is on, which is full permissions; see [decision 0008](decisions/0008-turbo-mode-full-permissions.md). |
| `TurboMode:Supervisor:MaxRepeatedCalls` | `3` | Repeated identical calls allowed before the next call is escalated. |
| `TurboMode:Supervisor:RepeatedCallWindowSeconds` | `60` | Time window used to count repeated calls. |
| `TurboMode:Supervisor:BlockedCommands` | `rm -rf`, `git reset --hard`, `git push --force`, `sudo`, `drop table`, `delete from`, `truncate table` | Additional command patterns to block from automatic approval. Configured values are added to the defaults. |
| `TurboMode:Supervisor:BlockedPaths` | `.env`, `*.secret`, `*.pem`, `id_rsa` | Additional protected path patterns. Configured values are added to the defaults. |
| `TurboMode:Supervisor:AllowedExternalHosts` | `localhost`, `127.0.0.1`, `::1`, `api.github.com` | Legacy setting retained for compatibility; external mutations require approval regardless of this list. |
| `Resilience:ConnectTimeoutSeconds` | `10` | LLM connection timeout. |
| `Resilience:ResponseTimeoutSeconds` | `120` | Maximum wait for the first LLM response update. |
| `Resilience:MaxAttempts` | `5` (`appsettings.json`); `3` when the key is unset | Maximum attempts for retryable LLM failures; capped at 10. |
| `Resilience:BaseDelayMilliseconds` | `1000` | Base delay for exponential retry backoff. |
| `Resilience:MaxRetryDelaySeconds` | `30` | Maximum retry delay, including a provider's `Retry-After`. |
| `Resilience:StreamIdleTimeoutSeconds` | `300` | Maximum idle wait between streamed response updates. |
| `Resilience:OutageRecovery:Enabled` | `true` | Whether a run that failed because the endpoint stayed down is probed and resumed automatically. |
| `Resilience:OutageRecovery:ProbeIntervalSeconds` | `60` | How often a pending outage is probed. |
| `Resilience:OutageRecovery:MaxWaitMinutes` | `360` | How long an outage may last before the room is left stopped instead of resumed. A note in the room says so. |
| `Resilience:OutageRecovery:MaxResumes` | `3` | Outage resumes allowed for one pending outage before giving up. A note in the room says so. |
| `Watchdog:MaxResumes` | `2` | Stalls one run may auto-resume through the in-run watchdog; `0` disables it. Distinct from the `AsterlyWatchdog` scheduled task controlled by `Resilience:AutoRestart:*`. |
| `Resilience:AutoRestart:Enabled` | `true` | Whether a run may start again after an exit the user did not ask for. `false` also removes the `AsterlyWatchdog` scheduled task. See [unexpected exits](resilience.md#unexpected-exits). |
| `Resilience:AutoRestart:MaxRestarts` | `3` | Restarts allowed inside the window before the app stays stopped; `0` turns them off, keeps the exit logging and removes the `AsterlyWatchdog` scheduled task. |
| `Resilience:AutoRestart:WindowMinutes` | `10` | Sliding window that counts those restarts, so a crash loop stops spinning without blocking a later run. |
| `Support:LogsDirectory` | `<database folder>/logs` | Folder whose `*.log` files the support bundle includes. |
| `Access:AllowRemote` | `false` | Allow non-loopback API access. Requires HTTPS, see "Remote access" below, and the [security model](architecture-security.md#security-model) before enabling. Machine policy can pin it off ([machine policy values](#machine-policy-values)). |
| (Settings) Telegram chat bridge | `disabled`; room-run access `off` | Outbound Telegram polling, bot token, pairing code, private-chat allowlist, bound room, allowed `/room` IDs, last processed update ID and the separate write-access toggle are stored in the existing `AppSettings` key/value table. Groups are ignored; an empty allowed-room list disables `/room`. Updates older than five minutes are acknowledged without execution. Runs, `/stop`, `/room` and successful pairing are audited with source and chat ID, with refused commands and failed pairs limited to one entry per chat per hour. The token is Data Protection encrypted and never returned in Settings responses. When write access is enabled, an allowlisted chat can drive the bound room's bots with their configured tools, including under Turbo Mode; prefer a room whose bots have read-only tools. Replies and notifications leave the machine for Telegram, and redaction covers known secrets only. The token travels in the Telegram API URL path; request URL logging is disabled. See [Telegram chat bridge](chat-bridge.md). |
| `RateLimiting:ChatPermitsPerMinute` | `60` | Chat requests per client IP per minute. |
| `RateLimiting:ApiPermitsPerMinute` | `300` | Protected API requests per client IP per minute. |
| `RateLimiting:HealthPermitsPerMinute` | `30` | `GET /api/health/ready` requests per client IP per minute. The route is public and each cached-miss probe reaches the configured LLM endpoint, so it has its own budget; `GET /api/health` is never throttled. |
| `Cors:AllowedOrigins` | `http://localhost:5173` | Browser origins allowed by the API. |
| `ForwardedHeaders:KnownProxies` | unset | Proxy IP addresses permitted to supply forwarded headers. |
| `ForwardedHeaders:KnownNetworks` | unset | Proxy networks permitted to supply forwarded headers. |
| `Network:Proxy:UseDefaultCredentials` | `true` on Windows; `false` elsewhere | Use the current Windows identity to authenticate to the outbound proxy. Credentials are sent to the proxy only, never as origin-server credentials. |
| `Network:Proxy:Url` | unset | Optional explicit HTTP or HTTPS outbound proxy URL. When unset, use the system proxy configuration, including its PAC settings where supported. |
| `Logging:LogLevel:Default` | `Information` | Default .NET logging level. |
| `Logging:LogLevel:Microsoft.AspNetCore` | `Warning` | ASP.NET Core logging level. |
| `Logging:Console:FormatterName` | `json` | Console log formatter. |
| `Logging:Console:FormatterOptions:IncludeScopes` | `true` | Include logging scopes in console output. |
| `Logging:Console:FormatterOptions:TimestampFormat` | `yyyy-MM-ddTHH:mm:ss.fffZ` | Console timestamp format. |
| `Logging:Console:FormatterOptions:UseUtcTimestamp` | `true` | Emit console timestamps in UTC. |
| `AllowedHosts` | `*` | ASP.NET Core host filtering. With remote access disabled, Asterly separately enforces a loopback `Host`. |

All three numeric Turbo supervisor settings must be integers from 1 through 100,000. They are read when a
Turbo-enabled room starts a run, and invalid values fail that run explicitly when the settings are read. They do not
gate anything in Turbo Mode: Turbo runs every tool call without approval, so these settings and the two lists below
apply only to the gated mode that is currently unreachable, and changing them cannot weaken or strengthen a Turbo
room. See [decision 0008](decisions/0008-turbo-mode-full-permissions.md).
For Limits, missing, invalid, or non-positive values use the defaults above (`Limits:MaxTokensPerRun` accepts `0`, which
means "no global budget"). Room turn caps can lower, but not raise, the global turn limit.
The token budget has its own rule, below. `Resilience:MaxAttempts` is capped at 10, so a larger configured value runs as 10.

The API can also be bound through the standard `urls` or `Kestrel:Endpoints` settings. With remote access disabled,
configure loopback addresses only. Provider credentials and plugin settings are managed in the application and
stored in SQLite; secret-valued fields are encrypted at rest.

### What configuration can enforce

The installer defaults to a per-user install: `PrivilegesRequired=lowest`, `DefaultDirName={autopf}\Asterly` and
`PrivilegesRequiredOverridesAllowed=commandline` (the `[Setup]` section of `installer/Asterly.iss`, cited by key because
its line numbers move). Under that default the same Windows
account owns the install folder's `appsettings.json`, the user-scope environment variables ASP.NET Core layers in, and
`appsettings.user.json`; an elevated `/ALLUSERS` install moves the program files under `%ProgramFiles%`, where a
standard user cannot edit them, while the user-scope sources stay writable either way. Configuration marked
"administrator" below restricts
*other* accounts and misconfiguration — it protects against a leaked access token or a browser session, not against a
person who can edit the files and environment of the account Asterly runs as. The server-side policy layer landed in
[issue 584](https://github.com/alessiobianchini/Asterly/issues/584) for Turbo Mode and in
[issue 829](https://github.com/alessiobianchini/Asterly/issues/829) for `Approval:MinimumPolicy`: those two keys are
enforced by the server on the write and run paths rather than merely stored, so a browser session or a leaked access
token cannot get around them. The per-machine install option in
[issue 603](https://github.com/alessiobianchini/Asterly/issues/603) only moves the install folder out of that account's
writable path; it makes nothing here enforceable against a person who can edit the user-scope sources.

**Machine policy holds in both install modes** through the registry policy key
`HKLM\SOFTWARE\Policies\Asterly` ([issue 584](https://github.com/alessiobianchini/Asterly/issues/584)), which is
protected by HKLM permissions. Sources are layered in one order, later winning over earlier except where a pin is
re-applied: `appsettings.json`, the environment and the command line, then the registry key, then
`appsettings.user.json`, then the pins. The host captures the effective values before reading the user file, so a user
setting cannot raise a restriction — which is what makes the deny-only ratchet hold against the account Asterly runs
as. The proposed `%ProgramData%\Asterly\policy.json` source in
[issue 898](https://github.com/alessiobianchini/Asterly/issues/898) is not loaded because its owner and DACL are not
validated.

#### Machine policy values

The registry key accepts only the values below, named after the configuration keys (case-insensitively). Anything else
(an unknown name, a wrong type, a value outside the accepted set) **rejects the whole registry source and fails closed on
every supported value**, whichever one was wrong. Startup logs name the unsupported values without logging their content.
A missing registry key changes nothing.

| Value | Type | Accepted | Effect | "Fail closed" means |
| --- | --- | --- | --- | --- |
| `TurboMode:Allowed` | `REG_DWORD` | 0 or 1 | 0 forbids Turbo Mode on every room. | Turbo Mode is forbidden. |
| `Approval:MinimumPolicy` | `REG_SZ` | `None`, `CriticalOnly`, `Always` | Lowest approval policy any bot runs with. | The floor is `CriticalOnly`. |
| `Plugins:Mcp:AllowedCommands` | `REG_MULTI_SZ` | commands, or an empty list | Which MCP commands may run; an empty list allows none. | No MCP command is allowed. |
| `Plugins:Mcp:AllowPrivateUrlEndpoints` | `REG_DWORD` | 0 or 1 | 1 relaxes the MCP loopback and private-address rule (not a restriction). | The rule keeps applying. |
| `Llm:AllowedEndpointHosts` | `REG_MULTI_SZ` | hosts, or an empty list | Which hosts an LLM endpoint may use; an empty list allows none. See [LLM endpoint host policy](#llm-endpoint-host-policy). | No host is allowed. |
| `Updates:Enabled` | `REG_DWORD` | 0 or 1 | 0 turns the automatic and manual update check off and the tray shows "Updates managed by IT". 1 is accepted and changes nothing. | The update check is off. |
| `Access:AllowRemote` | `REG_DWORD` | **0 only** | 0 pins remote access off against every other source. | Remote access is off. |
| `Audit:EventLog:Enabled` | `REG_DWORD` | **1 only** | 1 forces forwarding to the Windows event log on. | Forwarding is on. |

`Access:AllowRemote` = 1 and `Audit:EventLog:Enabled` = 0 are malformed on purpose. A policy may close remote access and
may require audit forwarding, but it is never a way to open the machine to the network or to stop a record, so the
opposite value is not honoured and rejects the source instead. "Fail closed" is therefore chosen per value as the
answer that exposes less and keeps more evidence, not as "everything off": for audit that is forwarding **on**, and for
updates it is **no check**. Each value is pinned against `appsettings.user.json` (the user file cannot reverse it, and a
source added later cannot either) and appears under **Administrator-managed settings** in the application. The desktop
process reads `Updates:Enabled` straight from the registry, so it holds even when the API host did not start.

Group Policy templates for all eight values are in `installer/policy` (`Asterly.admx` and `en-US/Asterly.adml`); see
[Group Policy templates](admin-guide.md#group-policy-templates). A test pins them to this table.

#### LLM endpoint host policy

`Llm:AllowedEndpointHosts` decides which hosts may be used as LLM endpoints. Unset, nothing changes. Set, an LLM endpoint (or a
bot's own base URL) may be used only if the **host of its URL** equals an entry, ignoring case. An entry is a host name
(`api.example.com`), an IPv4 address, an IPv6 address in brackets (`[::1]`), or `*.example.com`, which matches
subdomains at any depth and never `example.com` itself. An entry with a scheme, port, path, user name, a lone `*` or a
blank line is malformed, and **a malformed or empty list allows no host**. Hosts are compared after parsing the URL, so
`https://api.example.com@evil.example/` is `evil.example`, a trailing dot, upper case, `bücher.example` versus its
punycode form and equivalent IP spellings all compare equal, and the port and path never matter.

It is enforced on creating and updating endpoints and bot base URLs, on settings import (including the dry run), on model
discovery (every redirect hop must also be allowed), in the readiness and doctor probes (which then do not contact the
host, so the API key is not sent), and at call time for every model call, memory compaction, speaker selection and
outage probe, including endpoints saved before the policy was set. A save returns 400 naming the key and the allowed
hosts and writes an `llm.endpoint_policy_denied` audit entry (address reduced to scheme, host and path, no credentials).
A call-time refusal fails the run with the same readable message, sends nothing, and is audited at most once per host
every 15 minutes. Existing rows are never deleted: fix them in **Settings > LLM Endpoints**. The seeded default endpoint
points at a local address, so on a machine with this policy either list that host or replace the endpoint.

**Scope.** The list covers LLM endpoints only. Plugins, `web_fetch`, CLI agents, MCP servers and the Telegram bridge can
still send content elsewhere and are governed by their own settings ([MCP command policy](#mcp-command-policy),
the plugin and web fetch settings). A redirect from an allowed host to an unlisted one is refused too, and is audited
like any other refusal. A refusal is final: it is not retried and does not put the room into outage recovery.

The same key is read from `appsettings.json`, the environment (indexed keys) or the command line
like the MCP allowlist, and is pinned the same way; the registry is what holds against the account Asterly runs as.

Two properties do hold regardless of who edits the files:

- **Fail closed.** `TurboMode:Allowed` present but not readable as a boolean forbids Turbo Mode, exactly like `false`.
- **Deny-only ratchet.** `appsettings.user.json` can restrict `TurboMode:Allowed` on itself but cannot raise a verdict
  that another source already forbade; the pin is applied after the file is read.

### MCP command policy

Set `Plugins:Mcp:AllowedCommands` in `appsettings.json`, the environment, or the command line, then restart Asterly.
These are the channels described under [what configuration can enforce](#what-configuration-can-enforce): on the
shipped per-user install they are writable by the account Asterly runs as. For example:

```json
{ "Plugins": { "Mcp": { "AllowedCommands": ["npx", "C:\\Program Files\\Trusted\\server.exe"] } } }
```

Environment entries use indexed keys, for example:

```text
Plugins__Mcp__AllowedCommands__0=npx
```

The policy is read-only at runtime: the database, settings API, imports and `appsettings.user.json` cannot change it.
Before enabling it, inventory the MCP plugins in Settings or `GET /api/plugins`; existing unlisted commands remain
stored but cannot start. Creating,
updating or importing an unlisted command returns 400, and refusals write `plugin.mcp_policy_denied` audit entries.
Each entry names what was attempted, reduced the same way a successful save reduces it: the executable for a command
line, host and path for a URL, so credentials in arguments or query strings stay out of the audit table.

Entries match the executable token exactly, ignoring case only on Windows. A bare name does not authorize a full path,
or vice versa. A bare name is resolved using the process environment; prefer an administrator-controlled full path.
The list does not constrain arguments or child processes: executables such as shells and `npx` can run arbitrary code.
It is not a sandbox, and anyone able to edit administrator configuration can change the policy.

Set `Network:Proxy:Url` to override the system proxy for API HTTP clients and the Windows updater. If it is unset,
the platform's default proxy configuration is used. On Windows, default proxy credentials are enabled unless
`Network:Proxy:UseDefaultCredentials=false` is set. The updater reads the same effective configuration as the API.

Bot-level `skillProfile`, `defaultSkillsEnabled`, and `skillOverridesJson` settings are managed under
**Settings > Bots > Default skills**, persisted in SQLite, and included in settings export/import. They affect
prompt guidance only, not tool permissions. See [default skills](default-skills.md) for profiles, customization,
source adoption evidence, and licensing.

## Windows audit forwarding

Forwarding is off by default. To enable it, first have an administrator register the source once in an elevated
**Windows PowerShell** session (replace `Asterly` if using a different `Audit:EventLog:Source`):

```powershell
New-EventLog -LogName Application -Source Asterly
```

Set `Audit:EventLog:Enabled` to `true` in the application configuration and restart Asterly, or require it
machine-wide with the `Audit:EventLog:Enabled` = 1 [machine policy value](#machine-policy-values), which the user file
cannot switch off. Configure Windows Event
Forwarding or the organization's SIEM agent to collect the Application log for that source. Asterly never elevates
or creates a source. If the source is missing or not registered in Application, it warns once and disables the sink
until restart. On non-Windows systems it warns and disables the sink. Other write failures warn once per outage and
are retried on subsequent audit entries; they do not prevent the database write.

Events contain the timestamp, action, restricted target, outcome, bot, actor, room ID and run ID. If an entry has no
explicit actor, `os:` identifies the Asterly process's OS user, not necessarily the human who made the request.
Approval titles, audit detail, message text and tool arguments are not forwarded; error outcomes are reduced to a
status. String fields pass through `SecretRedactor`, which masks recognized patterns and known secrets but cannot
identify every possible secret. Do not put credentials in names or other audit metadata.

Forwarding is best effort, not a transactional outbox: a crash after a database commit or an Event Log outage can
lose the forwarded copy. A user who controls the application configuration can disable forwarding. Protect the
remote collector and its retention separately; administrators can clear the local Event Log.

## Room automation

Keeps rooms moving without a human: a scheduled prompt (for example a repository check) and a watchdog for rooms that
went quiet between runs. The loop is on unless `Automation:Enabled` is explicitly `false`; an empty `Automation:Rooms` just means the loop ticks and finds nothing to do, so a per-room switch turned on in the room settings (issue 559) works without listing the room here. Put the settings in
`appsettings.user.json` next to the database; it is read last and survives upgrades.

```json
{
  "Automation": {
    "Rooms": [
      { "Name": "MAFBot", "HeartbeatMinutes": 30, "StallMinutes": 10 }
    ]
  }
}
```

| Key | Default | Description |
| --- | --- | --- |
| `Automation:Enabled` | `true` | Master switch, independent of the room list: `false` stops the loop, an empty `Automation:Rooms` does not. |
| `Automation:TickSeconds` | `60` | How often rooms are checked. |
| `Automation:Rooms:N:Name` | required | Room name (case-insensitive). Archived and direct rooms are skipped. |
| `Automation:Rooms:N:HeartbeatMinutes` | `0` (off) | Post the heartbeat prompt this often while the room is idle. |
| `Automation:Rooms:N:HeartbeatPrompt` | repository check | Text sent as `[heartbeat] <prompt>`. |
| `Automation:Rooms:N:StallMinutes` | `10` (`0` = off) | Nudge a room idle this long with unfinished work (`[watchdog] ...`). |
| `Automation:Rooms:N:WatchdogMessage` | the built-in nudge | Text sent as `[watchdog] <message>`; `{idle}` is replaced with the minutes waited. |
| `Automation:Rooms:N:MaxNudgesPerWindow` | `6` | Nudges allowed inside the window before the room is flagged for the human. |
| `Automation:Rooms:N:WindowHours` | `6` | Length of that window. |

Both texts can also be set per room from **Settings > Rooms > Edit** (issue 581), which stores them beside the
automation switches in the same override row and applies on the next tick, with no restart. A setting there wins over
the key above; clearing the field stores nothing, so the room follows `appsettings` (or the built-in text) again. The
`[heartbeat]` and `[watchdog]` prefixes are always added by the app and cannot be edited, and a text is refused if it
drops a marker the conventions below depend on (`IDLE:` for the heartbeat, `IDLE:` and `NEEDS-USER:` for the watchdog)
or exceeds 4000 characters.

Bots follow two conventions: a reply starting with `IDLE:` means nothing is left to do (no more nudges until the next
heartbeat), and one containing `NEEDS-USER:` means only the human can unblock the work: the heartbeat and the watchdog
stay silent until someone writes in the room, and the request is shown as a tray notification, and on Telegram if the
bridge is bound to the room. Nothing is added to the database: the state is derived from the room's messages.

## Scheduled backups

Automatic online backups next to the manual `POST /api/system/backup` (#601). Each run writes a consistent copy with
SQLite `VACUUM INTO` labelled `scheduled`, in `<database>.backups`, readable only by the current user. The newest
copy's own write time is the schedule, so a machine that was switched off past the interval backs up on start instead
of waiting another interval. Only `scheduled` copies are pruned; manual and pre-encryption backups are untouched.

| Key | Default | Description |
| --- | --- | --- |
| `Backup:Scheduled:Enabled` | `false` | Runs a backup every `Backup:Scheduled:IntervalHours`. Off by default because it means new disk usage on every install. |
| `Backup:Scheduled:IntervalHours` | `24` | Hours between scheduled copies; `0` or an invalid value turns the schedule off even when it is enabled. |
| `Backup:Scheduled:Keep` | `7` | Scheduled copies kept before the oldest is deleted; a value below 1 falls back to 7 so a mistake cannot delete every backup. |

The doctor (`/api/system/doctor`) reports the last scheduled backup and warns when none has ever been written or the
newest is older than twice the interval. See [backup and restore](architecture-security.md#backup-and-restore).

## System doctor

| Key | Default | Description |
| --- | --- | --- |
| `SystemDoctor:LowDiskSpaceThresholdBytes` | `1073741824` | Warns when the database drive has less than this many bytes available. Set to `0` to disable the check. |

## Chat retention

Conversations store tool output - file contents, terminal output, SQL results - so they are personal data like any
other. Nothing is deleted until `Chat:RetentionDays` is set.

| Key | Default | Description |
| --- | --- | --- |
| `Chat:RetentionDays` | `0` (keep forever) | Chat messages and the room memory chunks derived from them older than this many days are deleted once a day. **Deletion is permanent**: the rows go, they are not archived anywhere by this setting, and copies already in `VACUUM INTO` backups stay until those age out (see [backup and restore](architecture-security.md#backup-and-restore)). Rooms with a run in progress are skipped entirely and wait for the next day, so a bot never loses transcript mid-run. A room left with no messages also loses its memory summary, which is derived from them. Counts are written to the audit log, never message content. |

The timer counts from process start, so an app restarted more often than once a day may never purge.

## Room memory compaction

Every run folds old room messages into the room memory summary through the room's default LLM endpoint. Reasoning models can need well over a minute for it, so it is configurable:

| Key | Default | Meaning |
| --- | --- | --- |
| `Compaction:TimeoutSeconds` | `180` | Time one compaction may take before it is abandoned. |
| `Compaction:DisableThinkingForEndpoints` | empty | Names of OpenAI-compatible endpoints (vLLM, llama.cpp) for which compaction asks the server not to reason (`chat_template_kwargs.enable_thinking=false`). List only servers that accept the field: api.openai.com rejects it. On the internal vLLM this cut a summary from 24.5 s to 10.3 s. |

After a failed compaction the room is left alone for 10 minutes, so runs are not delayed by repeated doomed attempts; the previous summary stays in use. The doctor (`/api/system/doctor`) warns when a room memory is older than 6 hours while more than 30 messages are waiting.

Example (`appsettings.user.json`):

```json
{ "Compaction": { "TimeoutSeconds": 240, "DisableThinkingForEndpoints": ["vllm-internal"] } }
```

## GitHub plugin tools

The GitHub plugin (`owner`, `repo`, `token`) gives bots these tools, all limited to the configured repository:

| Tool | Kind | Purpose |
| --- | --- | --- |
| `github_list_issues`, `github_get_repo_info` | read | Issues and repository metadata. |
| `github_list_pull_requests` | read | Pull requests with head branch and head SHA (state: `open`, `closed`, `all`). |
| `github_get_pull_request` | read | One pull request: state, mergeability, head SHA, size. |
| `github_get_checks` | read | CI checks of a commit or branch. `state` is `success` only when every check finished green, `failure` if any failed, `pending` while some run, `none` when there are no checks. |
| `github_comment` | write | Comment on an issue or pull request (for example to claim an issue). Subject to the bot's approval policy. |
| `github_create_issue` | write | Create an issue. Always approval-gated. |

There is no tool to merge, push, approve, delete a branch or change repository content: merging stays with the owner. The new tools do not accept a `repo` override, so the token cannot be pointed at another repository through them. Note that a comment can carry any text the bot has seen; like a command run through the terminal, it is not covered by the outbound-data guard that applies to `web_fetch`/`web_search`.

## CLI agent plugin

The CLI-agent plugin (`builtin:cli-agent`, tool `cli_run_agent`) runs one allowlisted desktop CLI (`claude`, `agy`,
`codex`, `gh`) inside a configured workspace. Settings in the plugin `configJson`:

| Key | Default | Purpose |
| --- | --- | --- |
| `command` / `EndpointOrCommand` | `claude` | Which allowlisted executable to run. |
| `allowedWorkspaces` | none (required) | `;`-separated roots; the working directory must be inside one. |
| `timeoutSeconds` | `120` (max `600`) | Wall-clock limit; exceeding it fails the tool call. Accepted quoted or unquoted (`"300"` and `300` behave the same); anything else keeps the default. |
| `skipPermissions` | `false` | Adds `--dangerously-skip-permissions` to an `agy` print call. Off by default and never settable by the model: without it `agy -p` keeps its own approval prompts. Ignored whenever an `Approval:MinimumPolicy` floor is above `None`: the stricter setting wins and a warning names the plugin. |

Two protections always apply, whatever the settings: output (stdout, stderr and the detail of a non-zero exit) goes
through `SecretRedactor` before it reaches the model or the transcript, and a `gh` call that prints a live credential
(`auth token`, or `auth status` with `-t`/`--show-token`, at any position in the arguments) is refused.

Behavior change in 1.17.23 (issue 458): `--dangerously-skip-permissions` used to be added automatically to every `agy`
print call. It is now opt-in, so an existing `agy` plugin that relied on it starts showing `agy`'s own approval prompts
and the tool call waits instead of running unattended. Set `skipPermissions` to `true` in that plugin's config to keep
the previous behaviour, after deciding the bot may run `agy` without a human in the loop.

## Token budget

The budget of a run is resolved from the most specific setting that is present:

1. the room's **Max tokens per run**, if set;
2. else the **Max tokens per run** of the LLM endpoint the speaking bot uses, if set;
3. else `Limits:MaxTokensPerRun`.

At every level `0` means unlimited and an empty value means "inherit" (through the API, `-1` resets a stored value to
inherit; omitting the field keeps it). A room or endpoint value can be higher or lower than the global one.

Metering: when only the endpoint or global budget applies, tokens are counted per endpoint, and a turn is stopped when
the budget of its **own** endpoint is reached ("Token limit reached on endpoint 'X' (used/limit)"). Speaker selection,
memory compaction and supervisor calls count towards the endpoint they use. When the room sets a value it caps the
**whole run** (all endpoints together). The turn limit (`Limits:MaxTurnsPerRun`) and loop supervision are not affected
by an unlimited token budget.

## Remote access

`Access:AllowRemote=true` lets other machines reach the API, and the access token gives full control of every
room and tool (there are no roles: do not share it, see [decision 0013](decisions/0013-identity-model-single-local-user.md)).
It means "this install, reached from another device of yours", not team sharing. So it is only accepted over HTTPS:

- Startup refuses a non-loopback `http://` binding unless a trusted TLS-terminating proxy is listed in
  `ForwardedHeaders:KnownProxies` or `ForwardedHeaders:KnownNetworks` (the proxy must send `X-Forwarded-Proto: https`).
  Loopback HTTP stays allowed.
- Use an `https://` binding with a Kestrel certificate (`Kestrel:Endpoints:Https:Url` and `...:Certificate`), or a reverse
  proxy such as Caddy or nginx that terminates TLS and forwards to `http://127.0.0.1:5288`.
- A sign-in POST that reaches `/auth/login` over plain HTTP from another machine is rejected, the cookie is `Secure`
  on HTTPS, and HTTPS responses carry `Strict-Transport-Security`.

For another device of yours, create a **device token** for it in Settings > General > Devices instead of copying the owner
token: it gives the same full use, but you can revoke that device alone and the audit log names it
([decision 0024](decisions/0024-per-device-access-tokens.md)). A label names a device, not a verified person. There is no
configuration key for device tokens; they live in the `AccessTokens` table.

Machine policy can only close remote access: the `Access:AllowRemote` = 0 [policy value](#machine-policy-values) pins remote access
off against the user file, the environment and the command line, and a non-loopback binding then stops startup. The
value 1 is not accepted from policy.
