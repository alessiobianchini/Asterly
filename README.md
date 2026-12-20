# Asterly

![Asterly logo](src/asterly-web/public/brand-mark.svg)

Asterly is a multi-agent chat platform and Windows desktop tray application built on .NET 11, Microsoft Agents AI, AG-UI Server-Sent Events (SSE) streaming, SQLite, and React 19.

It supports multi-bot rooms with `@mention` routing, inter-bot delegation, multi-provider LLM endpoints, and an extensible plugin runtime.

## Documentation

The documentation index is [docs/README.md](docs/README.md). Start with [Quick start](docs/quick-start.md) to get a
first room answering, [How it works](docs/how-it-works.md) for what happens inside a turn, and
[Architecture and security](docs/architecture-security.md) for the security model and approvals. Operators want the
[Administrator guide](docs/admin-guide.md); contributors want [Room rules](docs/room-rules.md).

## Architecture

| Component | Path | Responsibility |
| --- | --- | --- |
| Backend API | `src/Asterly.Api` | Minimal API endpoints (`/api/rooms`, `/api/bots`, `/api/plugins`, `/api/endpoints`, `/api/wiki`, `/api/settings/export`, `/api/settings/import`, `/api/health/ready`), AG-UI SSE streaming, EF Core SQLite persistence, and plugin execution. |
| Desktop Host | `src/Asterly.Desktop` | Windows system-tray host that embeds the API and static frontend assets into a self-contained single-file executable (`MAFBot.exe`). |
| Web Client | `src/asterly-web` | React 19 + TypeScript + Vite + Tailwind CSS v4 frontend with Markdown rendering, live per-agent activity status, tool-call trace inspection, chat search/export, and Bots/Rooms/Endpoints/Plugins settings. |
| Orchestration | `src/Asterly.AppHost` | .NET Aspire host wiring `asterly-api` and `asterly-web` for local development. |
| Service Defaults | `src/Asterly.ServiceDefaults` | Shared OpenTelemetry, health check, and resilience defaults. |
| Test Suite | `tests/Asterly.Api.Tests` | Backend integration and unit tests covering AG-UI streaming, room/bot persistence, plugin providers, and cancellation. |
| Packaging | `installer/` | PowerShell build script (`build-standalone.ps1`) and Inno Setup script (`Asterly.iss`) for Windows distribution. |

See [Architecture and security](docs/architecture-security.md) for the application flow, approval behavior,
terminal safety checks, and audit log.

### Supported LLM Providers

Configured per endpoint under `/api/endpoints` (or **Settings > LLM Endpoints**), with model discovery and streaming tool-call support:

- `OpenAiCompatible` (OpenAI, `freellmapi`, OpenRouter, Groq, vLLM, LM Studio)
- `AzureOpenAI` (deployments with `api-key` and `api-version`)
- `Anthropic` (Claude Messages API `/v1/messages`)
- `GoogleGemini` (Gemini `v1beta` `generateContent` / `streamGenerateContent`)
- `Ollama` (native `/api/chat` and `/api/tags`)

### Observability and Health

Every request receives an `X-Correlation-Id` response header and a matching structured-log scope. A valid incoming ID is preserved; invalid or missing IDs are replaced with a generated ID.

- `GET /api/health` is the lightweight liveness response.
- `GET /api/health/ready` checks SQLite connectivity, the data-protection keyring, and the configured default LLM endpoint. The endpoint probe sends an unauthenticated `HEAD` request with a two-second timeout; any HTTP response means the endpoint is reachable. The response exposes only coarse component statuses, never endpoint URLs or credentials. Readiness returns `503` if a dependency is unavailable or no endpoint is configured.
- `GET /api/system/support-bundle` (also **Settings → Diagnostics → Download support bundle**) returns a zip for support requests: version and environment, the doctor report, entity counts and the last ~200 KB of each log file with secrets redacted. It never contains the database, keys, chat messages or secrets.
- **Settings → Observability** shows a local dashboard backed by `GET /api/observability/metrics` (run, turn, token, tool-call, approval and LLM retry totals since the app started), `/api/observability/traces` (the last 200 API requests: method, path without query, status, duration; the dashboard's own requests are left out) and `/api/observability/logs` (filtered tail of `api.log`, secrets redacted). Everything is in memory or read from the log file; nothing is stored or sent anywhere. It is not a replacement for OpenTelemetry export to a real backend.
- The `Asterly` OpenTelemetry meter exports `asterly.runs.started`, `asterly.runs.finished`, `asterly.run.duration`, `asterly.turns.completed`, `asterly.errors`, `asterly.approvals`, and `asterly.llm.tokens`, alongside tool-call and LLM resilience counters. Metric dimensions are limited to bounded outcome/source categories; identifiers and message content are not labels.

### Built-in Plugin Providers

Plugin providers live under `src/Asterly.Api/Plugins`:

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

For project-specific code workflows, configure **Settings > Rooms > Project context** and assign the room only the tools it needs. Context stays scoped to that room; workspace access and approvals remain governed by plugin and bot settings. See [software-development rooms](docs/room-rules.md#software-development-rooms).

### Role-based Default Skills

Bots receive a small bundled set of reusable prompt skills selected for their role. Open **Settings > Bots > Edit >
Default skills** to disable them, browse their instructions and pinned sources/licenses, choose a role profile,
customize individual instructions, or restore bundled text. Custom and renamed bots can select an explicit profile;
unknown names fall back to general evidence guidance. Skills never enable plugins or grant tool permissions.
See [default skills and source research](docs/default-skills.md) for role mappings, adoption/license evidence, and API settings.

### Turbo Mode

Turbo Mode is a room-level preference, off by default. Toggle it in the chat header or with `Ctrl+Shift+T`. **Turbo Mode is full permissions: in a Turbo room every tool call runs immediately, with no approval prompt and no supervisor in the path, whatever the tool's tier or the bot's `ApprovalPolicy`.** The tier matrix in [`APPROVAL_CLASSIFICATION.md`](APPROVAL_CLASSIFICATION.md) describes normal mode only. Two gates survive Turbo: a bot whose policy is `Always` still needs a human to approve its *reply*, and the tools keep their own internal checks — the local terminal refuses a command that references paths outside the room's allowed folders. The model is additionally instructed to refuse irreversible operations, which is a prompt, not an enforced gate. The room's **Turbo Log** records when Turbo Mode was switched on or off; it is not a record of per-call approvals, because in Turbo there are none. See [decision 0008](docs/decisions/0008-turbo-mode-full-permissions.md).

The `TurboMode:Supervisor:*` settings and the supervisor code path are **not consulted in Turbo Mode** and have no effect on it; they are retained for a future gated mode and documented as such in [configuration](docs/configuration.md). Room preferences are included in settings export/import bundles.

Approval risk tiers and supported tools are listed in [`APPROVAL_CLASSIFICATION.md`](APPROVAL_CLASSIFICATION.md). Optional per-tool tier overrides are configured under `Approvals:ApprovalOverrides` (for example `"write_file": "Tier0"`). Values must be `Tier0` through `Tier3`; known tier 2/3 tools and unsafe call contexts cannot be demoted. Normal mode prompts for tier 1+ for bots using the existing `CriticalOnly` policy; explicitly configured `None` continues to opt out of normal prompts. In Turbo Mode no tier is prompted: every call runs without a human decision.

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/)
- [Node.js 24+](https://nodejs.org/)
- [pnpm 11+](https://pnpm.io/)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) (optional, only required to compile `installer/Asterly.iss`)

## Getting Started

### Development (Aspire AppHost)

Run the distributed application host to start both the API and the Vite development server:

```powershell
dotnet run --project src/Asterly.AppHost
```

Rooms can be renamed, archived, restored, and deleted from the sidebar's room-actions menu or **Settings > Rooms**.
Archived rooms keep their messages and configuration, remain available in the sidebar's **Archived** section, and
are included in settings exports. Room names are case-insensitively unique.

### Standalone Windows Build

Build the frontend, sync static assets into `src/Asterly.Desktop/wwwroot`, and publish a self-contained `Asterly.exe` under `publish/Asterly-win-x64/`:

```powershell
.\installer\build-standalone.ps1
```

The installed app is branded Asterly; legacy executable and installer artifact filenames remain unchanged for update compatibility.

For deploying, configuring, upgrading or removing an installed copy, see the [administrator guide](docs/admin-guide.md).

## Verification

Run the backend and frontend checks from the repository root:

```powershell
dotnet build Asterly.sln
dotnet test Asterly.sln --no-build
# Asterly.sln includes the Desktop projects, so the line above also runs their tests (Windows)

pnpm --dir src/asterly-web install --frozen-lockfile
pnpm --dir src/asterly-web lint
pnpm --dir src/asterly-web test
pnpm --dir src/asterly-web build

dotnet build src/Asterly.Api/Asterly.Api.csproj --configuration Release
pnpm --dir src/asterly-web exec playwright install chromium
pnpm --dir src/asterly-web test:e2e
```

The browser tests start an isolated API, SQLite database, frontend, and deterministic local LLM stub; they do not require a live model.

## CI and Releases

- **CI (`.github/workflows/ci.yml`)**: Runs on pushes to `main`, `feat/**`, `fix/**`, `test/**` and `chore/**`, and on pull requests targeting `main`, so every PR head gets its checks from two independent events. Before merge, read the checks of the pull request's current head SHA, not of the branch or of `main`: at least 4 completed checks must be listed, including `.NET 11 Build & Test` (plus `Desktop Build` when the change touches desktop or installer paths), every one reporting `success`, and the pull request must be `mergeable` with `mergeStateStatus: clean`. A check still pending or in progress is not a pass, and a run that shows only GitGuardian means CI never started and proves nothing. It selects backend, web, end-to-end, and UI accessibility/visual suites from changed paths; shared configuration, lockfiles, workflow changes, packaging changes, and unknown paths run every CI suite. Existing required jobs remain active and report skipped suites as successful, with the selection and skip reasons in the job summary. The path-selection rules, the push-trigger branch list and the release gate's fail-closed rules have PowerShell regression tests in `.github/scripts/Test-CiSuiteSelection.ps1`, `.github/scripts/Test-CiWorkflowTriggers.ps1` and `.github/scripts/Test-ReleaseChecksGate.ps1`, the action-pinning rules by `.github/scripts/Test-ActionPins.ps1`, and the release signing rules by `.github/scripts/Test-ReleaseSigning.ps1`. Every third-party action must be resolved by a full commit SHA with a `# vX.Y.Z` comment — `.github/scripts/Assert-ActionPins.ps1` enforces that in each job, so a reintroduced mutable tag fails CI whatever the path selection decides; `.github/dependabot.yml` keeps the SHA pins current. Tools installed with `dotnet tool install` are outside that guard (it reads `uses:` lines), so the backend job gets its Aspire CLI through `.github/scripts/Install-AspireCli.ps1`: it downloads the exact version recorded in `.github/aspire-cli-integrity.json`, requires a matching SHA-256 and a clean `dotnet nuget verify --all`, exports `ASPIRE_HOME` before `aspire setup`, and installs only from those verified local files with no network source; `.github/scripts/Test-AspireCliIntegrity.ps1` fails closed if the bare install returns or if the record drifts from `.config/dotnet-tools.json`. The backend job fails on High or Critical NuGet advisories (`.github/scripts/Assert-NoVulnerablePackages.ps1`, direct and transitive) and the frontend job on High or Critical `pnpm audit` findings; a weekly scheduled run catches new advisories on `main`, and `.github/dependabot.yml` opens weekly grouped updates for NuGet projects under `/src/*` and `/tests/*`, npm and GitHub Actions. The Aspire CLI tool manifest is managed separately with its integrity record; see [NuGet lock files](docs/configuration.md#nuget-lock-files) for lock-file recovery.
- **Code scanning (`.github/workflows/codeql.yml`)**: Report-only CodeQL analysis of C# and JavaScript/TypeScript on pull requests targeting `main` and weekly on `main`, in no-build mode so it does not depend on the .NET or pnpm toolchain. It uploads alerts to Security > Code scanning and is deliberately **not** a required status check, so it never blocks a merge; the first-party `github/codeql-action` ref is pinned to a commit SHA like every other action, so Dependabot owns its upgrades.
- **Desktop Release (`.github/workflows/release-desktop.yml`)**: Runs on `v*.*.*` tag pushes or `workflow_dispatch`. Before the signing certificate is touched, the gate in `.github/scripts/Assert-ReleaseChecksGreen.ps1` reads the check runs of the tagged commit with `gh api` and fails unless all four required CI checks — `.NET 11 Build & Test`, `Desktop Build`, `React Lint, Test & Build` and `UI Accessibility & Visual Regression` — are `completed` with conclusion `success`. It fails closed: a missing, queued, in-progress, skipped, cancelled or failed check blocks the release. When one commit carries several runs of a job (a re-run, or a second workflow run such as the weekly schedule), the newest one decides and it is identified from the run data itself — attempt number, then start time, then check-run id — because the commits endpoint may report no attempt number at all, so payload order alone must never pick the run; a newest run that has not finished still blocks and says to re-run the release job once CI is green. The gate is skipped on `workflow_dispatch`, which publishes nothing. Its parsing and fail-closed rules are covered without any API call by `.github/scripts/Test-ReleaseChecksGate.ps1`, which also asserts the four required names are exactly the job names in `ci.yml`, so a new CI job must be added to the gate rather than ship un-gated. Builds the Windows setup installer and standalone ZIP and uploads both as workflow artifacts; a separate `publish-release` job then downloads them with the preinstalled `gh` CLI and publishes the GitHub Release with generated notes on tag pushes. That job maps no `WINDOWS_SIGNING_*` secret and holds only `contents: write` and `actions: read`, so one leaked workflow token cannot reach both the signing key and the public release, and `.github/scripts/Test-ReleaseSigning.ps1` fails CI if the publisher ever moves back. Manual dispatch builds artifacts but does not publish a release. Release tags must point to `main`; their version overrides the shared version in `Directory.Build.props`, which is used for manual and local builds.

CI path mapping: API, service-defaults, and AppHost source changes run backend, end-to-end, and Desktop build checks; API test changes run backend checks; Desktop test changes run the Desktop build and its updater-verification tests; web source changes run web, end-to-end, and UI audit checks; web unit tests, Playwright flows, and visual baselines run their corresponding suites. Installer and desktop changes run all CI suites (including the `Desktop Build` job, which compiles `src/Asterly.Desktop`) and are additionally validated by the full Windows packaging workflow on every manual or tag-triggered release.

To build locally, use a Windows machine with the prerequisites above. The script builds the web client, publishes
the self-contained executable under `publish/Asterly-win-x64/`, and compiles `publish/Asterly-Setup.exe` (and a byte-identical `publish/MAFBot-Setup.exe` for builds from before the rename) when Inno
Setup 6 is installed:

```powershell
.\installer\build-standalone.ps1 -Version 1.0.0
```

To publish a release, verify the changes on `main`, create an annotated `vX.Y.Z` tag, and push it. The tag must match
that format; the workflow takes its version from the tag and publishes the ZIP and installer to GitHub Releases.

```powershell
git tag -a v1.0.0 -m "Release v1.0.0"
git push origin v1.0.0
```

### Release signing and update verification

Every release publishes a `SHA256SUMS` asset next to the installer and ZIP. Before running a downloaded
`Asterly-Setup.exe`, the in-app updater checks that its SHA-256 is listed there and refuses it otherwise.

To Authenticode-sign `Asterly.exe` and `Asterly-Setup.exe`, the maintainer adds two repository secrets
(Settings > Secrets and variables > Actions):

| Secret | Value |
|---|---|
| `WINDOWS_SIGNING_CERT_BASE64` | The code-signing certificate as a password-protected PFX, base64-encoded (`[Convert]::ToBase64String([IO.File]::ReadAllBytes('cert.pfx'))`). |
| `WINDOWS_SIGNING_CERT_PASSWORD` | The PFX password. |

A `v*` tag run **fails** if either secret is missing: it refuses to publish binaries that clients would
trust with only a checksum (issue #588). An unsigned build is allowed only for a manually triggered
`workflow_dispatch` run, which logs an "Unsigned test build" warning and must not be published. With both
secrets set, the workflow signs (SHA-256 digest, RFC 3161 timestamp) and pins the certificate subject into `Asterly.exe`: from
then on the updater also requires a valid Authenticode signature from that exact subject, so a renewed certificate
must keep the same subject. When any check fails the updater deletes the download, installs nothing and points the
user to the release page. Users can check a manual download with `Get-FileHash Asterly-Setup.exe` against `SHA256SUMS`.

Until a publicly trusted certificate is available, releases are signed with a self-signed certificate
(`CN=Asterly Release (self-signed)`). Windows does not trust it by default, so SmartScreen still shows an unknown
publisher and the in-app updater refuses a downloaded installer on a machine where the certificate is not installed as
trusted (it deletes the download and points to the release page). To use auto-update, export the certificate from the
signature of `Asterly-Setup.exe` (Properties > Digital Signatures > Details > View Certificate > Details > Copy to file)
and add it to *Trusted Publishers* and *Trusted Root Certification Authorities*, for example through Group Policy.
Otherwise install manually after checking `SHA256SUMS`. Switching to another certificate changes the pinned subject, so
the first release after that must be installed manually.

## License

Licensed under the [MIT License](LICENSE).
