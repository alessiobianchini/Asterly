# MAFBot

MAFBot is a multi-agent chat platform and Windows desktop tray application built on .NET 11, Microsoft Agents AI, AG-UI Server-Sent Events (SSE) streaming, SQLite, and React 19.

It supports multi-bot rooms with `@mention` routing, inter-bot delegation, multi-provider LLM endpoints, and an extensible plugin runtime.

## Architecture

| Component | Path | Responsibility |
| --- | --- | --- |
| Backend API | `src/MAFBot.Api` | Minimal API endpoints (`/api/rooms`, `/api/bots`, `/api/plugins`, `/api/endpoints`, `/api/wiki`, `/api/settings/export`, `/api/settings/import`, `/api/health/ready`), AG-UI SSE streaming, EF Core SQLite persistence, and plugin execution. |
| Desktop Host | `src/MAFBot.Desktop` | Windows system-tray host that embeds the API and static frontend assets into a self-contained single-file executable (`MAFBot.exe`). |
| Web Client | `src/mafbot-web` | React 19 + TypeScript + Vite + Tailwind CSS v4 frontend with Markdown rendering, live per-agent activity status, tool-call trace inspection, chat search/export, and Bots/Rooms/Endpoints/Plugins settings. |
| Orchestration | `src/MAFBot.AppHost` | .NET Aspire host wiring `mafbot-api` and `mafbot-web` for local development. |
| Service Defaults | `src/MAFBot.ServiceDefaults` | Shared OpenTelemetry, health check, and resilience defaults. |
| Test Suite | `tests/MAFBot.Api.Tests` | Backend integration and unit tests covering AG-UI streaming, room/bot persistence, plugin providers, and cancellation. |
| Packaging | `installer/` | PowerShell build script (`build-standalone.ps1`) and Inno Setup script (`MAFBot.iss`) for Windows distribution. |

### Supported LLM Providers

Configured per endpoint under `/api/endpoints` (or **Settings > LLM Endpoints**), with model discovery and streaming tool-call support:

- `OpenAiCompatible` (OpenAI, `freellmapi`, OpenRouter, Groq, vLLM, LM Studio)
- `AzureOpenAI` (deployments with `api-key` and `api-version`)
- `Anthropic` (Claude Messages API `/v1/messages`)
- `GoogleGemini` (Gemini `v1beta` `generateContent` / `streamGenerateContent`)
- `Ollama` (native `/api/chat` and `/api/tags`)

### Built-in Plugin Providers

Plugin providers live under `src/MAFBot.Api/Plugins`:

- `AzureDevOpsPluginProvider`
- `CliAgentPluginProvider`
- `GitHubPluginProvider`
- `JiraPluginProvider`
- `McpPluginProvider` (Model Context Protocol client)
- `NotifierPluginProvider`
- `SqlReadOnlyPluginProvider`
- `WebSearchPluginProvider`

### Workspace Wiki

Open **Wiki** from the chat header to browse and edit Markdown pages. Pages are stored as ordinary `.md` files with YAML front matter so they can be reviewed and versioned with Git. The desktop app defaults to `%LocalAppData%\\MAFBot\\wiki`; other hosts default to `wiki` beneath the API content root. Set `Wiki:RootPath` in configuration (or the `Wiki__RootPath` environment variable) to choose another relative or absolute directory. Wiki page paths are validated and confined to that configured root.

Use `[[Page]]` or `[[Page|display text]]` to link pages. The editor offers link suggestions, previews Markdown as you type, reports backlinks, supports page moves/renames, and warns about orphaned backlinks before deletion. `Ctrl+P` opens the wiki quick switcher. In chat, include `@wiki` followed by a topic or question to add relevant local wiki pages to the bots' context.

### Turbo Mode

Turbo Mode is a room-level preference, off by default. Toggle it in the chat header or with `Ctrl+Shift+T`. In Turbo Mode, tool calls pass through a deterministic supervisor: routine calls can proceed automatically, while destructive commands, secret paths, non-allowlisted external mutations, unknown operations, repeated calls, and excessive tool volume pause for the existing approval flow. `api.github.com` is allowlisted by default; adjust `AllowedExternalHosts` if external mutations should always require approval. Every decision is recorded in the room's **Turbo Log**; approvals remain available from the chat timeline.

Supervisor limits and deny lists are configurable under `TurboMode:Supervisor` in `appsettings.json`. Numeric limits must be between 1 and 100000; defaults include 50 tool calls per run and escalation on the fourth identical call within 60 seconds. Room preferences are included in settings export/import bundles.

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/)
- [Node.js 24+](https://nodejs.org/)
- [pnpm 11+](https://pnpm.io/)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) (optional, only required to compile `installer/MAFBot.iss`)

## Getting Started

### Development (Aspire AppHost)

Run the distributed application host to start both the API and the Vite development server:

```powershell
dotnet run --project src/MAFBot.AppHost
```

### Standalone Windows Build

Build the frontend, sync static assets into `src/MAFBot.Desktop/wwwroot`, and publish a self-contained `MAFBot.exe` under `publish/MAFBot-win-x64/`:

```powershell
.\installer\build-standalone.ps1
```

## Verification

Run the backend and frontend checks from the repository root:

```powershell
dotnet build MAFBot.sln
dotnet test MAFBot.sln --no-build

pnpm --dir src/mafbot-web install --frozen-lockfile
pnpm --dir src/mafbot-web lint
pnpm --dir src/mafbot-web test
pnpm --dir src/mafbot-web build
```

## CI and Releases

- **CI (`.github/workflows/ci.yml`)**: Runs on pushes to `main` / `feat/**` and pull requests targeting `main`. Executes `oxlint`, `vitest`, `vite build`, `dotnet build`, and `dotnet test`.
- **Desktop Release (`.github/workflows/release-desktop.yml`)**: Runs on `v*.*.*` tag pushes (or `workflow_dispatch`). Builds `publish/MAFBot-win-x64.zip`, uploads the workflow artifact, and publishes a GitHub Release on tag pushes.

To cut a release:

```powershell
git tag -a v1.0.0 -m "Release v1.0.0"
git push origin v1.0.0
```

## License

Licensed under the [MIT License](LICENSE).
