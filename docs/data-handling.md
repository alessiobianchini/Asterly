# Data handling

What Asterly stores, where, for how long, how to delete it, and what leaves the machine. This page is for an
evaluator and is not legal advice. It does not assess whether any use is lawful in your jurisdiction or under your
contracts. For the evaluation overview, see [enterprise](enterprise.md).

## The short version

- Asterly keeps everything on the Windows machine where it runs, in the signed-in user's profile. The project operates
  no server and receives no data.
- The database is **not encrypted**. Secret values are.
- Chat content leaves the machine whenever a bot talks to the LLM endpoint you configured, and when a plugin you
  enabled calls its service.
- Nothing is deleted automatically from chat history unless you set a retention period.

## What is stored and where

All paths are under `%LocalAppData%\MAFBot` of the user running Asterly (the folder keeps its pre-rename name). The
full table with source lines is in the [administrator guide](admin-guide.md#where-data-lives).

| Data | Location | Encrypted | Kept |
|---|---|---|---|
| Chat messages, including tool output (file contents, terminal output, SQL results) | `mafbot.db` | No | Until deleted, or `Chat:RetentionDays` (default `0`, forever) |
| Room memory summaries derived from chat, room rules, bot prompts, configuration | `mafbot.db` | No | Memory goes with its messages |
| Approval requests and decisions | `mafbot.db` | No | Kept with the database |
| Audit entries (approvals, tool calls, configuration changes) | `mafbot.db` | No | 180 days by default (`Audit:RetentionDays`, `0` keeps all); survive room deletion |
| LLM keys, secret plugin settings, Telegram bot token | `mafbot.db` | Yes, Data Protection with DPAPI for the current Windows user | Until changed or deleted |
| Key ring and access token | `mafbot.db.keys` | Key ring protected by DPAPI; the `access-token` file is plain text with an ACL that admits only the current Windows user (`src/Asterly.Api/Security/AccessGate.cs:126-130`) | Until rotated or deleted |
| Backups | `mafbot.db.backups` | No | Newest 10 per label (manual and scheduled backups are counted per label) |
| Logs | `logs\desktop.log` (1 MiB plus one archive), `api.log` | Not applicable | Capped by size; secrets redacted by pattern |
| Workspace wiki pages | `wiki` | No | Until deleted |
| Browser session cookie | The browser profile | Not applicable | Up to 30 days, or until sign-out or token rotation |

What the files can show: anyone who can read the profile folder can read every conversation. Any process running as
that Windows user can decrypt the stored secrets. Use BitLocker or device encryption, see the
[threat model](threat-model.md#data-at-rest).

Files a bot reads or writes through the file and terminal tools are outside this folder, in the workspaces you
allowed. Their content enters chat as tool output and is stored with the chat.

## Retention and deletion

| What you want | How | What survives |
|---|---|---|
| Delete one room or clear its history | The room's delete and clear dialogs | Audit entries. Backups made before the deletion, unless you tick the opt-in backup removal. `secure_delete` is on and the write-ahead log is checkpointed, so freed pages in the live database are zeroed. |
| Delete old chat automatically | Set `Chat:RetentionDays`. Messages and derived memory older than that are deleted daily; rooms with a run in progress wait. | Backups, audit entries. The timer runs from process start, so an app restarted more than once a day may never purge. |
| Limit audit history | `Audit:RetentionDays` | Nothing else; it is the only deletion path for audit entries |
| Remove old backups | Opt-in in the delete dialog, or delete files in `mafbot.db.backups` | Nothing |
| Remove everything | Uninstall, then `Remove-Item -Recurse -Force "$env:LOCALAPPDATA\MAFBot"` | Copies you made elsewhere, support bundles and exports you saved, and whatever your LLM provider kept |
| Remove one secret | Delete or edit the endpoint or plugin in Settings | Backups from before the change |

Uninstalling does not remove the data folder. On a departing user's machine that history stays until you delete it
([administrator guide: uninstall](admin-guide.md#uninstall)).

To check an erasure, search `mafbot.db` and `mafbot.db-wal` for a phrase you deleted: it must not be found
([administrator guide](admin-guide.md#deleting-chat-content-and-what-survives-it)).

## What leaves the machine

Everything here is initiated by software on the machine. The default install opens no inbound port beyond loopback.

| Destination | What is sent | When | Who chooses it |
|---|---|---|---|
| **LLM endpoint** (OpenAI-compatible, Azure OpenAI, Anthropic, Google Gemini, Ollama, or a local server) | Room context: system prompts, room rules, chat history, tool output, memory summaries, file contents a bot read. Also speaker-selection and memory-compaction prompts. | Every model call | The operator |
| LLM endpoint readiness probe | An unauthenticated `HEAD` request, no content | When the readiness check runs | The operator |
| **Plugin services** you enable: GitHub, Jira, Azure DevOps, notifier webhook, SQL database, MCP servers, CLI agents | The tool arguments the bot supplied (issue text, comments, queries, notification text) and the plugin credentials | When a tool is called, after approval where it applies | The operator |
| **Web search** plugin | The search query the model wrote. Default provider is DuckDuckGo (`https://api.duckduckgo.com`); Tavily and a self-hosted SearXNG are options. | When the tool is called | The operator |
| **`web_fetch`** | An HTTP request to a URL the model chose, with no user credentials. Private and reserved addresses are refused. | When the tool is called; after approval if the run has already used another tool and the bot is `CriticalOnly` | The model, within the guard |
| **Telegram bridge** (off by default) | Final bot replies and selected notifications, to Telegram; incoming commands and messages from allowlisted private chats | While enabled | The operator |
| **Update check** | A request to `api.github.com` for the latest release, which reveals the machine's IP address and the app's user agent to GitHub. No chat data. | 10 seconds after start, every 6 hours, on manual check; not on per-machine installs | Built in |
| **Update download** | The installer and `SHA256SUMS` from GitHub release URLs | Only after a person confirms an update | Built in |
| **OTLP collector** | Metrics and traces, with bounded categories and no message content as labels | Only if `OTEL_EXPORTER_OTLP_ENDPOINT` is set | The operator |
| Support bundle | A zip with version, environment, doctor report, entity counts and redacted log tails. It leaves out the database, keys and messages. Known secret formats are masked, but logs can still name hosts, folders or rooms: check the zip before you send it. | Only if you download it and send it somewhere | The operator |
| Settings export | Configuration bundle. Secrets are excluded unless you ask for them. | Only if you export it | The operator |

Not observed in the code paths reviewed for this page: advertising, analytics, crash-report or usage-statistics
services. The administrator guide lists the outbound hosts for a firewall allowlist
([outbound network endpoints](admin-guide.md#outbound-network-endpoints)).

Proxy behavior: API HTTP clients and the updater use the system proxy or `Network:Proxy:Url`. `web_fetch` connects
directly and fails on proxy-only networks by design ([architecture](architecture-security.md#outbound-fetches)).

## Telemetry and update checks

- No telemetry is uploaded to the project or to any other party by default.
- The local dashboard (**Settings > Observability**) is served from memory and from `api.log`. Nothing is sent.
- OpenTelemetry export exists but is inactive unless you set `OTEL_EXPORTER_OTLP_ENDPOINT`.
- The update check is the only built-in contact with a third party. An administrator turns it off with the machine
  policy `Updates:Enabled` = 0 ([configuration](configuration.md#machine-policy-values)), on any install, and the app
  shows "Updates managed by IT". Without that policy a per-user install checks, and you can block `api.github.com`
  or deploy per machine, which also shows "Updates managed by IT" and does not check. Blocking it leaves the app working.
- An administrator can limit which hosts may be used as LLM endpoints (not plugins or the Telegram bridge) with the machine policy `Llm:AllowedEndpointHosts`
  ([LLM endpoint host policy](configuration.md#llm-endpoint-host-policy)). Without it any endpoint the operator configures is used.

## The operator chooses the LLM provider and carries that responsibility

Asterly does not host or filter a model. The operator decides which endpoints exist, which bots may use which
endpoint, and which tools and folders bots can reach. That makes the operator the party responsible for:

1. **Choosing and approving the provider** for the kinds of data users will put into rooms, including where it is
   processed, who the provider's sub-processors are, and whether it trains on prompts or retains them. Those terms
   come from your agreement with the provider, not from Asterly. A local model (for example Ollama) keeps content on
   the machine or network you choose.
2. **Controlling what the model can read.** Tool output and file contents reach the provider. Restrict allowed
   folders, plugin credentials and Turbo Mode accordingly.
3. **Telling users** what is stored locally and what is sent out, and what they may not enter.
4. **Retention and erasure.** Set `Chat:RetentionDays` and `Audit:RetentionDays` to your policy, handle backups, and
   delete the data folder at offboarding. Requests to a provider or a plugin service must go to that party.
5. **Protecting the machine.** Disk encryption, access to the Windows profile, and who holds the access token.
6. **Lawful basis and records.** Data protection roles, notices, impact assessments and transfer mechanisms are the
   operator's. The project makes no statement on them and is not a processor of your data.

Conversations include tool output and may include personal data and secrets pasted by users. Redaction masks
recognized secret patterns only; it is not a data-loss-prevention filter.

## Related pages

[Enterprise evaluation](enterprise.md), [Security questionnaire](security-questionnaire.md),
[Administrator guide](admin-guide.md), [Threat model](threat-model.md), [Configuration](configuration.md).
