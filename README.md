<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/logo-wordmark-dark.svg">
    <img alt="Asterly" src="docs/assets/logo-wordmark-light.svg" width="320">
  </picture>
</p>

<p align="center"><strong>Run a team of AI agents in chat rooms on your own Windows PC, and approve what they do before they do it.</strong></p>

<p align="center">
  <a href="https://github.com/alessiobianchini/Asterly/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/alessiobianchini/Asterly/actions/workflows/ci.yml/badge.svg?branch=main"></a>
  <a href="https://github.com/alessiobianchini/Asterly/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/alessiobianchini/Asterly"></a>
  <a href="LICENSE"><img alt="License: MIT" src="https://img.shields.io/github/license/alessiobianchini/Asterly"></a>
</p>

![A multi-agent chat room in Asterly](docs/assets/screenshot-chat.png)

Asterly is a self-hosted desktop app for Windows. It lives in the system tray and opens a chat UI in your browser on
`127.0.0.1`. You create bots, give each one a role and a set of tools, put them in a room, and talk to them. The bots
can talk to each other too. Your chats, settings and audit log stay in a local SQLite database. Chat content leaves the
machine only through what you set up: the LLM endpoint, the plugins and the optional Telegram bridge. The app also checks
GitHub for new releases, and it sends no telemetry unless you configure a collector.

It is free and open source under the MIT license.

## What it does

- **Rooms with several bots.** Each bot has a role, a model and a list of tools. Address a bot with `@name`, or let
  the room route the message. Bots can hand work to each other.
- **Your own model endpoint.** Use OpenAI-compatible servers, Azure OpenAI, Anthropic, Google Gemini or Ollama. Mix
  providers in one room. You bring the endpoint and the key.
- **Tools through plugins.** Bots can use GitHub, Jira, Azure DevOps, a read-only SQL connection, web search, a
  local terminal, command-line coding agents and any MCP server.
- **Human approval for risky calls.** Tool calls are sorted into four risk tiers. With the policy new bots get,
  everything above read-only waits for you to approve it in the chat.
- **A record of what happened.** Approvals, tool calls and configuration changes go to an append-only audit log that
  you can export as CSV or JSON.
- **Long-running work.** Queue a message while a bot is working, set per-endpoint token budgets, schedule
  backups, and let a watchdog restart the app after a crash.
- **Project knowledge.** Keep notes in a Markdown wiki and pull them into a chat with `@wiki`. Load Agent Skills
  from folders.
- **Telegram (optional).** Talk to a room from a private Telegram chat. It is off by default and outbound only.

![Settings: endpoints, bots and plugins](docs/assets/screenshot-settings.png)

## Why teams evaluating agents look at it

- **Approval tiers.** Reads run on their own. File writes, deletes, shell commands and external calls need a human
  decision. Unknown and MCP tools are treated as the highest tier. See
  [approval classification](APPROVAL_CLASSIFICATION.md).
  **Turbo Mode turns all of this off for a room.** In a Turbo room every tool call runs with no prompt. It is off by
  default and an administrator can forbid it.
- **Audit log.** Append-only table with no edit or delete API. Secrets in tool arguments are redacted. Optional
  forwarding of audit metadata to the Windows Application Event Log. Details in
  [architecture and security](docs/architecture-security.md#turbo-mode-and-audit-log).
- **Local data.** The database, keys and logs are under `%LocalAppData%\MAFBot`. Credentials are encrypted at rest.
  The API listens on loopback only unless you turn remote access on. The
  [administrator guide](docs/admin-guide.md#outbound-network-endpoints) lists every outbound connection.
- **Administrator policy.** Machine-wide settings under `HKLM\SOFTWARE\Policies\Asterly` can forbid Turbo Mode, set
  a minimum approval policy, restrict which MCP commands may run and which hosts LLM endpoints may use, switch off
  the update check, pin remote access off and require audit forwarding. Group Policy templates are in
  [`installer/policy`](installer/policy). Users cannot override them. See
  [decision 0020](docs/decisions/0020-hklm-machine-policy.md) and
  [decision 0022](docs/decisions/0022-machine-policy-endpoints-updates-access-audit.md).
- **Supply chain.** Each recent release ships a CycloneDX SBOM, a `SHA256SUMS` file and GitHub build-provenance
  attestations. See [release integrity](docs/admin-guide.md#release-integrity-and-provenance).
- **Threat model.** The trust boundaries and the controls for each are written down in the
  [threat model](docs/threat-model.md).

Planning a pilot? Start with [Evaluating Asterly](docs/enterprise.md): who it fits, how to test each control, and the
known gaps. The [security questionnaire](docs/security-questionnaire.md) and [data handling](docs/data-handling.md)
pages answer the usual review questions.

## Install in 5 minutes

You need a 64-bit Windows PC and an LLM endpoint.

1. Download `Asterly-Setup.exe` and `SHA256SUMS` from the [latest release](https://github.com/alessiobianchini/Asterly/releases/latest).
2. Check the installer against the list:
   ```powershell
   (Get-FileHash .\Asterly-Setup.exe -Algorithm SHA256).Hash
   Select-String Asterly-Setup.exe .\SHA256SUMS
   ```
   The two hashes must match. To also verify provenance, see the [administrator guide](docs/admin-guide.md#release-integrity-and-provenance).
3. Run the installer. It installs for the current user and needs no administrator rights.
   **Windows SmartScreen will warn that the publisher is unknown.** See [Release signing](#release-signing).
4. Open Asterly from the tray icon. The chat UI opens in your browser and signs you in automatically.
5. In **Settings > LLM Endpoints**, add your endpoint: provider, base URL, model and key.
6. In **Settings > Bots**, create a bot. In **Settings > Rooms**, create a room and assign the bot.
7. Open the room and send a message, for example `@YourBot introduce yourself`.

The [quick start](docs/quick-start.md) walks through the same steps with more detail.

### Release signing

Who may sign a release, and how: [Code signing policy](docs/code-signing-policy.md).

Releases are signed with a self-signed certificate, not one from a public authority. In practice:

- SmartScreen shows an unknown-publisher warning when you run the installer.
- Auto-update only works on machines where that certificate is trusted. Elsewhere the updater deletes the download and
  points you to the release page. Install the new version by hand after checking `SHA256SUMS`.

How to trust the certificate for a fleet, and how the updater verifies a download, is in
[Releasing](docs/releasing.md#release-signing-and-update-verification).

## Supported LLM providers

Configured per endpoint in **Settings > LLM Endpoints**, with model discovery and streaming tool calls:

- `OpenAiCompatible`: OpenAI, OpenRouter, Groq, vLLM, LM Studio and similar servers
- `AzureOpenAI`: deployments with `api-key` and `api-version`
- `Anthropic`: Claude Messages API
- `GoogleGemini`: Gemini `generateContent` and `streamGenerateContent`
- `Ollama`: native `/api/chat` and `/api/tags`

Authenticated corporate proxies are supported. Asterly does not bundle or host a model.

## Built-in plugins

| Plugin | What bots can do with it |
| --- | --- |
| GitHub | List and read issues, pull requests and checks; create issues and comments |
| Jira | Search and read issues; create issues |
| Azure DevOps | Query and read work items; create work items |
| SQL (read-only) | Run read-only queries against a configured database |
| Web search | Search the web and fetch pages |
| Local terminal | Run commands inside the room's allowed folders, with a command classifier |
| CLI agent | Start a command-line coding agent |
| Notifier | Send a webhook notification |
| MCP | Use the tools of any Model Context Protocol server |

Each bot only gets the plugins you enable for it. Plugin settings are in [configuration](docs/configuration.md).

## Current limits

Read these before you choose Asterly.

- **One trusted local user per install.** There is no SSO, no role-based access control, no multi-user support and
  no per-person attribution. Anyone who reaches the app with the access token has full access, and the audit log
  records the OS account running the server, not a person. See
  [decision 0013](docs/decisions/0013-identity-model-single-local-user.md).
  Remote access exists to reach your own install from your own devices. It is not team sharing and is off by default.
- **Turbo Mode removes approvals.** In a Turbo room every tool call runs unattended, whatever its tier. Use it only
  in rooms whose bots cannot reach anything you care about. See [decision 0008](docs/decisions/0008-turbo-mode-full-permissions.md).
- **Approvals are a safety net, not a guarantee.** Tiers come from tool names and command patterns. A model can still
  be misled by text it reads. Review what you approve. See the [threat model](docs/threat-model.md).
- **Windows only.** The desktop app is a 64-bit Windows build. There is no macOS, Linux or hosted version.
- **Self-signed releases.** SmartScreen warns, and auto-update needs the certificate to be trusted on the machine.
- **Telegram runs real tools.** If you allow Telegram messages to start runs, that chat can drive the room's bots with
  every tool they have. There is no Telegram command to approve a tool call.
- **Local observability only.** The built-in dashboard is in memory and is not a replacement for OpenTelemetry export
  to a monitoring backend.
- **Older releases.** SBOM and provenance attestations exist only for newer releases.

## Documentation

- [Documentation index](docs/README.md)
- [Quick start](docs/quick-start.md) and [How it works](docs/how-it-works.md)
- [Concepts](docs/concepts.md), [Configuration](docs/configuration.md) and [Troubleshooting](docs/troubleshooting.md)
- [Evaluating Asterly](docs/enterprise.md), [Security questionnaire](docs/security-questionnaire.md) and [Data handling](docs/data-handling.md)
- [Administrator guide](docs/admin-guide.md) and [Operations](docs/operations.md)
- [Architecture and security](docs/architecture-security.md) and [Threat model](docs/threat-model.md)
- [Development](docs/development.md) and [Releasing](docs/releasing.md)
- [Code signing policy](docs/code-signing-policy.md)
- [Changelog](CHANGELOG.md)

## Build from source

You need the .NET 11 SDK, Node.js 24+ and pnpm 11+. Inno Setup 6 is optional and only needed for the installer.

```powershell
dotnet run --project src/Asterly.AppHost      # API and Vite dev server
.\installer\build-standalone.ps1              # self-contained Asterly.exe under publish/
```

Prerequisites, the verification commands and the repository layout are in [Development](docs/development.md).

### CI

Every pull request runs the .NET build and tests, the desktop build, web lint, tests and build, and accessibility
and visual checks, plus dependency and code scanning. Details of what runs and when are in
[Development](docs/development.md#ci).

## Contributing, support and security

- Contributions are welcome. Start with [CONTRIBUTING.md](CONTRIBUTING.md).
- For help, see [SUPPORT.md](SUPPORT.md).
- To report a vulnerability, read [SECURITY.md](SECURITY.md). Do not open a public issue for it.

## License

Asterly is released under the [MIT License](LICENSE). Third-party notices are in
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
