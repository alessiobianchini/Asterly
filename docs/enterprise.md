# Evaluating Asterly for a pilot

This page is for a security reviewer, IT administrator or procurement officer deciding whether to run a pilot. It
states what Asterly is, who it fits today, which controls exist and how to check each one yourself. It links to the
technical pages instead of copying them. It is not a compliance statement and not legal advice.

## Read this first: one trusted local user

**Asterly supports one trusted local user on one Windows machine.** There is no single sign-on, no roles
(RBAC), no multi-user mode and no per-person attribution. The owner access token gives full control of every room and
tool; the owner can also issue one labelled token per device, which gives the same full use, can be revoked alone and
is named in the audit log ([decision 0024](decisions/0024-per-device-access-tokens.md)). A label names a device, not a
verified person. Audit entries made without a device token record the OS account that runs the server process and the
client IP, which does not tell two people apart ([decision 0013](decisions/0013-identity-model-single-local-user.md)). `Access:AllowRemote` means "this install,
reached from another device of the same person", not team sharing.

Also state these up front:

- **No certification or attestation exists.** There is no SOC 2 report, ISO 27001 certificate, HIPAA assessment or
  similar. Asterly makes no claim of compliance with any regulation or framework.
- **No external penetration test is published.** None is known to have happened. The repository has an internal
  [threat model](threat-model.md), a code-scanning workflow (CodeQL, report-only) and dependency advisory gates in CI.
- **Releases are self-signed.** Windows SmartScreen warns, WDAC or AppLocker publisher rules need the certificate
  added by hand, and the built-in updater fails closed on a machine that does not trust it
  ([issue 589](https://github.com/alessiobianchini/Asterly/issues/589), open).
- **Turbo Mode removes approvals.** In a Turbo room every tool call runs without a prompt. An administrator can forbid
  it by machine policy (see the controls table).
- **The database is not encrypted.** Chat history, prompts and audit entries are plain SQLite. Only secret values
  (LLM keys, secret plugin settings) are encrypted. Use BitLocker.
- **Room content goes to the LLM endpoint you configure.** You choose that provider and are responsible for it, see
  [data handling](data-handling.md).

## Who it fits today

Fits:

- An individual developer, analyst or engineer who wants a local multi-agent chat room on their own Windows machine,
  with their own or their organisation's approved LLM endpoint.
- A small pilot of such individuals, each with their own install, their own data folder and their own access token,
  deployed by IT with the silent installer.
- Teams that already control the LLM endpoint (for example an internal gateway or a local model) and want the data to
  stay on the workstation apart from model calls.

Does not fit:

- Anything that needs a shared server, several people in the same rooms, login with the company identity provider,
  roles, or an audit trail naming individual people.
- Environments that require a publicly trusted code-signing certificate, or a vendor with a certification, an SLA or
  a contractual security commitment. There is none.
- Non-Windows machines. The shipped product is a Windows desktop app.
- Regulated data without the operator's own assessment of the LLM provider, the disk encryption and the retention
  settings. Asterly does not make that assessment for you.

## Deployment model

- A Windows tray application (`Asterly.exe`, self-contained, no .NET or Node install) starts an embedded ASP.NET Core
  API and serves the React client on `127.0.0.1:5288`. The API accepts loopback connections only by default.
- Data is SQLite plus a key folder under `%LocalAppData%\MAFBot` of the signed-in user. There is no vendor-hosted
  service, no account with the project and no usage upload.
- Installer: per-user by default, or per-machine with `/ALLUSERS`. Per-machine changes where the program files live;
  data, startup entry and watchdog stay per user ([administrator guide](admin-guide.md#install)).
- Outbound traffic: your LLM and plugin endpoints, and a GitHub release check on per-user installs. Full list in
  [data handling](data-handling.md#what-leaves-the-machine).
- Architecture and trust boundaries: [architecture and security](architecture-security.md),
  [threat model](threat-model.md).

## Controls

"Verify yourself" gives a test you can run in a pilot. Pages and files are the evidence.

| Control | What it does | Verify it yourself | Page or file |
|---|---|---|---|
| Approvals and tiers | Every tool call is classified into Tier 0 to 3. In normal mode, calls above Tier 0 need a human approval, subject to the bot's policy (`None`, `CriticalOnly`, `Always`). Unknown and MCP tools are Tier 3. Unanswered requests expire (`Approvals:TimeoutMinutes`, 120). | Create a bot with `CriticalOnly`, ask it to write a file or run a non-read-only command, and confirm an approval card appears and the call waits. | [Approval classification](../APPROVAL_CLASSIFICATION.md), [architecture](architecture-security.md#human-approval), `src/Asterly.Api/Orchestration/ApprovalClassificationRegistry.cs` |
| Approval floor by policy | `Approval:MinimumPolicy` (`CriticalOnly` or `Always`) sets a minimum for every bot. A bot stored below it runs at the floor. | Set the value, try to save a bot with `None`: expect HTTP 403 and a `bot.policy_denied` audit entry. | [Configuration](configuration.md#application-settings), [decision 0014](decisions/0014-approval-policy-floor.md) |
| HKLM machine policy | Key `HKLM\SOFTWARE\Policies\Asterly` accepts exactly eight values: `TurboMode:Allowed` (DWORD 0/1), `Approval:MinimumPolicy` (string), `Plugins:Mcp:AllowedCommands` (multi-string), `Plugins:Mcp:AllowPrivateUrlEndpoints` (DWORD, relaxes the MCP address rule), `Llm:AllowedEndpointHosts` (multi-string, only these hosts may be used as LLM endpoints), `Updates:Enabled` (DWORD, 0 turns the update check off), `Access:AllowRemote` (DWORD, only 0 is accepted, it pins remote access off) and `Audit:EventLog:Enabled` (DWORD, only 1 is accepted, it forces event log forwarding on). They are layered before the user file and pinned, so `appsettings.user.json` cannot loosen them. Unknown values, wrong types and the opposite of a one-way value reject the source and fail closed. ADMX and ADML templates are in `installer/policy`. | Create the key as an administrator with `TurboMode:Allowed` = 0, restart, and try to enable Turbo on a room: expect 403 and a `turbo.policy_denied` audit entry. Set `Llm:AllowedEndpointHosts` and try to save an endpoint on another host: expect 400 and an `llm.endpoint_policy_denied` entry. Tests inject typed values; a live GPO deployment has not been verified by the project. | [Configuration: machine policy values](configuration.md#machine-policy-values), [administrator guide: Group Policy templates](admin-guide.md#group-policy-templates), [decision 0020](decisions/0020-hklm-machine-policy.md), [decision 0022](decisions/0022-machine-policy-endpoints-updates-access-audit.md), `src/Asterly.Api/Orchestration/MachinePolicy.cs` |
| Turbo Mode switch | Turbo is full permissions: no approval prompts, even for `Always` bots (an `Always` bot's own reply still needs approval, and the terminal still refuses paths outside allowed folders). Turn it off fleet-wide with the HKLM value above or `TurboMode:Allowed=false`. | Same test as above. | [Decision 0008](decisions/0008-turbo-mode-full-permissions.md), [architecture](architecture-security.md#turbo-mode-and-audit-log) |
| Plugin and MCP allowlist | `Plugins:Mcp:AllowedCommands` limits which stdio executables an MCP plugin may start; refusals are audited as `plugin.mcp_policy_denied`. While set, http(s) MCP endpoints on loopback or private addresses are refused. It matches the executable only, not arguments or child processes, and is not a sandbox. | Set the list, try to save an MCP plugin with another command: expect HTTP 400 and an audit entry. | [Configuration: MCP command policy](configuration.md#mcp-command-policy), `src/Asterly.Api/Plugins/McpCommandPolicy.cs` |
| Audit log and export | Append-only `AuditEntries` table: approvals, tool calls, Turbo changes, bot, plugin, endpoint and settings changes, token rotation. No API edits or deletes entries. `GET /api/audit/export` returns CSV or JSON, filtered by date, actor and room. Default retention 180 days (`Audit:RetentionDays`, `0` keeps all). Optional forwarding to the Windows Application event log (`Audit:EventLog:Enabled`). | Change a bot, then open **Settings > Audit** or call `/api/audit/export?format=json` and find `bot.updated`. Open Event Viewer after enabling forwarding. | [Architecture](architecture-security.md#turbo-mode-and-audit-log), [Windows audit forwarding](configuration.md#windows-audit-forwarding), `src/Asterly.Api/Endpoints/AuditEndpoints.cs` |
| Secrets at rest | LLM keys and secret plugin settings are encrypted with ASP.NET Core Data Protection (DPAPI, current user). Everything else in the database is plain text. | Open `mafbot.db` with any SQLite tool: `ApiKey` values are not readable, message bodies are. | [Threat model: data at rest](threat-model.md#data-at-rest), `src/Asterly.Api/Data/SecretProtectionInterceptor.cs` |
| Access token and sessions | Random per-install owner token; browser sessions last up to 30 days; `POST /api/system/rotate-token` revokes every session, every bearer of the old token and every device token, and writes an audit entry. Per-device tokens (Settings > General > Devices) are revocable one by one, expire optionally, and are named in the audit log and its export. | Rotate the token and confirm an open browser is signed out; create a device token, use it, revoke it and confirm only that device is refused. | [Architecture](architecture-security.md#security-model), `src/Asterly.Api/Security/AccessControl.cs` |
| Retention and erasure | `Chat:RetentionDays` deletes old messages and derived memory daily (default `0`, keep forever). Deleting a room or clearing history removes rows and memory; SQLite `secure_delete` is on and the WAL is checkpointed. Backups taken earlier keep the text unless you opt in to removing them. | Delete a phrase's room, then search `mafbot.db` and `mafbot.db-wal` for the phrase. | [Administrator guide: deleting chat content](admin-guide.md#deleting-chat-content-and-what-survives-it), [Configuration: chat retention](configuration.md#chat-retention), [data handling](data-handling.md) |
| Backup and restore | `VACUUM INTO` backups on demand and on a schedule (`Backup:Scheduled:*`, off by default). Startup runs `PRAGMA quick_check` and enters recovery mode on corruption; it never restores by itself. | Call `POST /api/system/backup`, then restore into a spare profile. | [Architecture: backup and restore](architecture-security.md#backup-and-restore), [Configuration: scheduled backups](configuration.md#scheduled-backups) |
| Proxy support | System proxy (including PAC) or `Network:Proxy:Url`; Windows integrated authentication to the proxy by default. `web_fetch` deliberately does not use a proxy, so it fails on proxy-only networks rather than fetching unvetted. | Put the machine behind your proxy and run a model call and a connection test. | [Configuration](configuration.md#application-settings), [architecture: outbound fetches](architecture-security.md#outbound-fetches) |
| Silent and per-machine install | Inno Setup installer: `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART`, `/ALLUSERS` for Program Files, `/TASKS`, `/DIR`. A per-machine install shows "Updates managed by IT" and does not self-update. | Deploy to a test machine with your tool and check **Settings > Apps**. | [Administrator guide: install](admin-guide.md#install), `installer/Asterly.iss` |
| Update verification | The updater needs the installer's SHA-256 listed in the release's `SHA256SUMS`. For signed builds it also requires a valid Authenticode signature, the pinned public key and the pinned subject; any failure deletes the download. `Updates:Enabled` = 0 in the machine policy turns the check off on every install; otherwise block `api.github.com` to stop it. | `Get-AuthenticodeSignature Asterly-Setup.exe`; `Get-FileHash` against `SHA256SUMS`. | [Administrator guide: upgrades](admin-guide.md#upgrades), `src/Asterly.Desktop/UpdateVerifier.cs`, [threat model: B7](threat-model.md#stride-by-boundary) |
| SBOM and provenance | New releases include a CycloneDX SBOM (`asterly-sbom.cdx.json`), `SHA256SUMS` and GitHub build provenance attestations. Older releases have none. | `gh attestation verify .\Asterly-Setup.exe --repo alessiobianchini/Asterly` | [Administrator guide: release integrity](admin-guide.md#release-integrity-and-provenance), [decision 0016](decisions/0016-release-sbom-provenance.md) |
| Third-party notices | `THIRD-PARTY-NOTICES.txt` is installed beside `Asterly.exe`, attached to the release and attested. Entries marked `NEEDS REVIEW` are open licensing items, not approvals. | Open the file and search for `NEEDS REVIEW`. | [Administrator guide: third-party notices](admin-guide.md#third-party-notices), [decision 0017](decisions/0017-release-third-party-notices.md) |
| Watchdog and resilience | A per-user scheduled task restarts the app after an unexpected exit, within a cap; LLM and plugin calls have timeouts and bounded retries. | Kill `Asterly.exe` and watch `desktop.log`. | [Resilience](resilience.md) |

## Known gaps

| Gap | Detail | Tracking |
|---|---|---|
| No identity model | One owner token plus per-device tokens (full use, labelled, revocable one by one); no SSO, RBAC or per-person audit. A label is not a verified person. | [Decision 0013](decisions/0013-identity-model-single-local-user.md) (settled; reopen on a customer need) |
| Self-signed releases | SmartScreen warning, manual certificate trust for WDAC, AppLocker and auto-update. | [Issue 589](https://github.com/alessiobianchini/Asterly/issues/589), open |
| Database not encrypted at rest | No SQLCipher or similar; rely on BitLocker. No open issue tracks encryption. | [Threat model](threat-model.md#residual-risks) |
| Machine policy limits | Only eight HKLM values exist. Other settings in `appsettings.user.json` or the user environment are writable by the account Asterly runs as. The host list limits where the application sends LLM requests; it does not control what a permitted provider does with the data, and it does not cover plugin endpoints, web fetches or MCP servers. No live GPO deployment of the templates was tested. | [Configuration](configuration.md#what-configuration-can-enforce) |
| Update check switch is policy only | `Updates:Enabled` = 0 in the machine policy turns the check off; there is no setting in the application. Without the policy a per-user install queries GitHub every 6 hours and only a firewall rule or a per-machine install stops it. | [Administrator guide](admin-guide.md#upgrades) |
| MCP and terminal are not sandboxed | An approved command runs with the user's permissions. | [Architecture](architecture-security.md#local-terminal) |
| Prompt injection is mitigated, not solved | Approvals, a read-then-send guard and tagged untrusted content reduce the risk. | [Threat model](threat-model.md), [room rules](room-rules.md#prompt-injection) |
| No external penetration test | None is published. | none |

## Pilot checklist

**Before**

1. Decide the LLM endpoint and read its data terms. Approve that provider for the data you expect in chats.
2. Confirm BitLocker or device encryption on every pilot machine.
3. Decide the policy: write the HKLM key (`TurboMode:Allowed` = 0, `Approval:MinimumPolicy`, `Llm:AllowedEndpointHosts`,
   `Updates:Enabled` = 0 if IT owns updates, and the MCP allowlist if you use MCP), directly or with the
   [Group Policy templates](admin-guide.md#group-policy-templates). Test it on one machine.
4. Choose the install mode (per-user or `/ALLUSERS`), the `/TASKS` set and who updates (users, or IT with
   `/ALLUSERS`).
5. Decide how to handle the self-signed certificate (trust it on pilot machines, or accept manual updates) and
   whether SmartScreen or WDAC will block it.
6. Verify the release you will deploy: checksum, `gh attestation verify`, SBOM, third-party notices.
7. Set `Chat:RetentionDays`, `Audit:RetentionDays`, scheduled backups and audit forwarding to match your policy.
8. Allow-list outbound hosts: your LLM host, plugin hosts, `api.github.com` and `github.com`.

**During**

1. Check **Settings > Diagnostics** (the doctor) after install and weekly.
2. Review the audit export for `approval.*`, `turbo.*`, `plugin.*` and `bot.*` entries.
3. Rotate the access token if a browser profile is shared or lost.
4. Test one restore from a backup and one uninstall that removes `%LocalAppData%\MAFBot`.
5. Record which rooms use which tools, and keep Turbo off.

**Exit criteria (write yours before the pilot starts; examples)**

- Every policy test above behaved as documented on your machines.
- No unapproved tool call occurred outside a Turbo room.
- Update and uninstall worked with your deployment tool.
- Your security team accepted the gaps in the table above, or listed which ones block adoption.
- Data left on pilot machines was deleted according to your policy.

## Support model

Asterly is an MIT-licensed open-source project. Support is community and best effort through GitHub issues. There is
no SLA, no response-time commitment, no commercial support contract and no named security contact beyond the
repository's [security policy](https://github.com/alessiobianchini/Asterly/security/policy). Fixes ship in new
releases; there is no stated patch policy for older versions. Anything not written here is not established.

## Related pages

[Security questionnaire](security-questionnaire.md), [Data handling](data-handling.md),
[Administrator guide](admin-guide.md), [Threat model](threat-model.md), [Decision notes](decisions/README.md).
