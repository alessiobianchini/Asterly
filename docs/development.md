# Development

How the repository is laid out, how to run it from source and how CI checks it. For releases and signing, see
[Releasing](releasing.md). For the contribution workflow, see [CONTRIBUTING.md](../CONTRIBUTING.md).

## Architecture

| Component | Path | Responsibility |
| --- | --- | --- |
| Backend API | `src/Asterly.Api` | Minimal API endpoints (`/api/rooms`, `/api/bots`, `/api/plugins`, `/api/endpoints`, `/api/wiki`, `/api/settings/export`, `/api/settings/import`, `/api/health/ready`), AG-UI SSE streaming, EF Core SQLite persistence, and plugin execution. |
| Desktop Host | `src/Asterly.Desktop` | Windows system-tray host that embeds the API and static frontend assets into a self-contained single-file executable (`Asterly.exe`). |
| Web Client | `src/asterly-web` | React 19 + TypeScript + Vite + Tailwind CSS v4 frontend with Markdown rendering, live per-agent activity status, tool-call trace inspection, chat search/export, and Bots/Rooms/Endpoints/Plugins settings. |
| Orchestration | `src/Asterly.AppHost` | .NET Aspire host wiring `asterly-api` and `asterly-web` for local development. |
| Service Defaults | `src/Asterly.ServiceDefaults` | Shared OpenTelemetry, health check, and resilience defaults. |
| Test Suite | `tests/Asterly.Api.Tests` | Backend integration and unit tests covering AG-UI streaming, room/bot persistence, plugin providers, and cancellation. |
| Packaging | `installer/` | PowerShell build script (`build-standalone.ps1`) and Inno Setup script (`Asterly.iss`) for Windows distribution. |

See [Architecture and security](architecture-security.md) for the application flow, approval behavior,
terminal safety checks, and audit log.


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

### Standalone Windows Build

Build the frontend, sync static assets into `src/Asterly.Desktop/wwwroot`, and publish a self-contained `Asterly.exe` under `publish/Asterly-win-x64/`:

```powershell
.\installer\build-standalone.ps1
```

The installed app is branded Asterly; legacy executable and installer artifact filenames remain unchanged for update compatibility.

For deploying, configuring, upgrading or removing an installed copy, see the [administrator guide](admin-guide.md).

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

## CI

- **CI (`.github/workflows/ci.yml`)**: Runs on pushes to `main`, `feat/**`, `fix/**`, `test/**` and `chore/**`, and on pull requests targeting `main`, so every PR head gets its checks from two independent events. Before merge, read the checks of the pull request's current head SHA, not of the branch or of `main`: at least 4 completed checks must be listed, including `.NET 11 Build & Test` (plus `Desktop Build` when the change touches desktop or installer paths), every one reporting `success`, and the pull request must be `mergeable` with `mergeStateStatus: clean`. A check still pending or in progress is not a pass, and a run that shows only GitGuardian means CI never started and proves nothing. It selects backend, web, end-to-end, and UI accessibility/visual suites from changed paths; shared configuration, lockfiles, workflow changes, packaging changes, and unknown paths run every CI suite. Existing required jobs remain active and report skipped suites as successful, with the selection and skip reasons in the job summary. The path-selection rules, the push-trigger branch list and the release gate's fail-closed rules have PowerShell regression tests in `.github/scripts/Test-CiSuiteSelection.ps1`, `.github/scripts/Test-CiWorkflowTriggers.ps1` and `.github/scripts/Test-ReleaseChecksGate.ps1` (which also checks that `release-desktop.yml` still runs the gate on tags, before signing), the action-pinning rules by `.github/scripts/Test-ActionPins.ps1`, and the release signing rules by `.github/scripts/Test-ReleaseSigning.ps1`. Every third-party action must be resolved by a full commit SHA with a `# vX.Y.Z` comment — `.github/scripts/Assert-ActionPins.ps1` enforces that in each job, so a reintroduced mutable tag fails CI whatever the path selection decides; `.github/dependabot.yml` keeps the SHA pins current. Tools installed with `dotnet tool install` are outside that guard (it reads `uses:` lines), so the backend job gets its Aspire CLI through `.github/scripts/Install-AspireCli.ps1`: it downloads the exact version recorded in `.github/aspire-cli-integrity.json`, requires a matching SHA-256 and a clean `dotnet nuget verify --all`, exports `ASPIRE_HOME` before `aspire setup`, and installs only from those verified local files with no network source; `.github/scripts/Test-AspireCliIntegrity.ps1` fails closed if the bare install returns or if the record drifts from `.config/dotnet-tools.json`. The backend job fails on High or Critical NuGet advisories (`.github/scripts/Assert-NoVulnerablePackages.ps1`, direct and transitive) and the frontend job on High or Critical `pnpm audit` findings; a weekly scheduled run catches new advisories on `main`, and `.github/dependabot.yml` opens weekly grouped updates for NuGet projects under `/src/*` and `/tests/*`, npm and GitHub Actions. The Aspire CLI tool manifest is managed separately with its integrity record; see [NuGet lock files](configuration.md#nuget-lock-files) for lock-file recovery.
- **Code scanning (`.github/workflows/codeql.yml`)**: Report-only CodeQL analysis of C# and JavaScript/TypeScript on pull requests targeting `main` and weekly on `main`, in no-build mode so it does not depend on the .NET or pnpm toolchain. It uploads alerts to Security > Code scanning and is deliberately **not** a required status check, so it never blocks a merge; the first-party `github/codeql-action` ref is pinned to a commit SHA like every other action, so Dependabot owns its upgrades.

CI path mapping: API, service-defaults, and AppHost source changes run backend, end-to-end, and Desktop build checks; API test changes run backend checks; Desktop test changes run the Desktop build and its updater-verification tests; web source changes run web, end-to-end, and UI audit checks; web unit tests, Playwright flows, and visual baselines run their corresponding suites. Installer and desktop changes run all CI suites (including the `Desktop Build` job, which compiles `src/Asterly.Desktop`) and are additionally validated by the full Windows packaging workflow on every manual or tag-triggered release. Changes to the files that decide how the installer is built (`installer/**`, `src/Asterly.Desktop/Asterly.Desktop.csproj`, `ci.yml`, `release-desktop.yml` and `Install-InnoSetup.ps1`) also run `installer/build-standalone.ps1` unsigned in the `Desktop Build` job, as does the weekly full run.
