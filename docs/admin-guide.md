# Administrator guide

Deploying, configuring, upgrading and removing Asterly on Windows. Each statement names the file it comes from. For
what a setting *does*, see [configuration](configuration.md); for retries and the watchdog, see
[resilience](resilience.md); for the trust model, see [architecture and security](architecture-security.md).

## System requirements

- 64-bit Windows. The published build is a self-contained `win-x64` executable
  ([Development](development.md#standalone-windows-build)). The installer defaults to per-user with no administrator rights;
  an elevated `/ALLUSERS` install is available for managed fleets (`installer/Asterly.iss:11-14`).
- No .NET or Node.js install: the app ships as a self-contained single-file executable
  ([Development](development.md#architecture)). The .NET 11 SDK, Node 24+ and pnpm 11+ in
  [Development > Prerequisites](development.md#prerequisites) are for *building*, not for running.
- Edge or Chrome for the app window, with the default browser as fallback (`src/Asterly.Desktop/Program.cs:250-271`).

## Install

`Asterly-Setup.exe` is an Inno Setup 6 installer (`installer/Asterly.iss:15`), compiled by
`installer/build-standalone.ps1:84-86,106`.

| Item | Value | Source |
| --- | --- | --- |
| Install folder | `%LocalAppData%\Programs\Asterly` by default; `Program Files\Asterly` with `/ALLUSERS` | `installer/Asterly.iss:11` |
| Executable | `Asterly.exe` | `installer/Asterly.iss:4` |
| Scope | per-user by default; machine-wide with `/ALLUSERS` | `installer/Asterly.iss:13-14` |
| Start with Windows | optional task `startup`, creates `HKCU\...\CurrentVersion\Run` value `Asterly` | `installer/Asterly.iss:28,31` |
| Desktop icon | optional task `desktopicon`, **off by default** | `installer/Asterly.iss:27,45` |
| Launch after install | yes, also in silent mode, as the current user | `installer/Asterly.iss:47-52` |

Silent install (standard Inno Setup switches; `/VERYSILENT` is what the built-in updater already uses, see the comment
at `installer/Asterly.iss:48-51`):

```powershell
.\Asterly-Setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
.\Asterly-Setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /TASKS="startup"
.\Asterly-Setup.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR="D:\Apps\Asterly"
# Machine-wide install; run elevated or from an elevated deployment tool.
.\Asterly-Setup.exe /ALLUSERS /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
```

`/ALLUSERS` selects Inno Setup's administrative install mode; `PrivilegesRequiredOverridesAllowed=commandline` enables
it while keeping the ordinary double-click install per-user. `/VERYSILENT`, `/SUPPRESSMSGBOXES`, `/NORESTART`,
`/TASKS` and `/DIR` are standard Inno Setup switches, not Asterly-specific. Leaving `startup` out of `/TASKS` installs
no Run entry; `/TASKS=""` installs neither optional task. The startup entry remains under `HKCU`, not machine-wide.
A silent run still launches the app at the end as the original user, by design (`installer/Asterly.iss:48-53`). `/DIR`
moves only the program files: the data folder stays in the signed-in user's profile
(`src/Asterly.Desktop/Program.cs:26-28`), so a custom install path does not give you a portable or shared data dir.
Use the default destination for `/ALLUSERS`; do not combine it with a custom `/DIR`.
Inno Setup registers a machine-wide uninstall entry for `/ALLUSERS` installations in **Settings > Apps**.
Per-machine Setup does not launch Asterly from the elevated installer; after deployment, start it from the standard
user's Start menu so it runs in that user's session.
If the deployment tool runs as `SYSTEM`, append `/TASKS=""` so the optional `HKCU` startup task is not created in the
`SYSTEM` profile; the standard user can enable startup from Asterly's tray menu.

For a per-machine install, Asterly's database, keys, logs and other data remain in the current user's
`%LocalAppData%\MAFBot`; the `AsterlyWatchdog` remains the existing per-user scheduled task and is not a Windows
service (`src/Asterly.Desktop/WatchdogTask.cs`). Start-up via the optional `startup` task is also per-user. The
per-machine install only changes where the program files are installed.

## Device access tokens

Besides the owner token in the keys folder, the owner can issue one token per device in **Settings > General > Devices**
(`/api/system/access-tokens`, [decision 0024](decisions/0024-per-device-access-tokens.md)). The token is shown once and
only its hash is stored in the `AccessTokens` table, so a lost token is replaced, not recovered. Give each device a label
that names the device ("Office laptop"), with an optional expiry.

Another machine can reach Asterly only when remote access is on (`Access:AllowRemote`, off by default and possibly forbidden by policy); see [remote access](configuration.md#remote-access).

- **Revoke** a device when it is lost or retired: its bearer access, browser sessions and open streams end at once, and
  other devices are not affected. A restart does not bring a revoked token back. Rotating the owner token revokes every
  device token as well.
- A device token gives **full use of the app**, including bots with a terminal that run as the Windows account that owns
  the install and can read the owner token file. It is not isolation, and a label names a device, not a verified person.
- Only a session or bearer made with the owner token can create, list or revoke device tokens or rotate the owner token;
  a device gets 403. Sign in with the owner token (tray icon) to manage them.
- The audit log, its CSV and JSON export and the Windows event forwarding show the device label of entries made with a
  device token (`deviceLabel`; empty means the owner token, background work, or an entry from before the feature).
  Using a revoked or expired token is audited as `auth.device_token_rejected`, at most once a minute per token, never
  with the token or its hash. A working device token refused by one of the owner-only calls above is audited as
  `auth.owner_only_denied`, with the same limit.
- In database recovery mode device tokens are refused; the owner token still signs in. A run keeps going in the
  background after its device is revoked. Two Asterly hosts sharing one database file do not see each other's revocations
  until restart.

## Third-party notices

The installer places `THIRD-PARTY-NOTICES.txt` beside `Asterly.exe`. It lists the bundled NuGet and production npm
dependencies, their license identifiers or license files, copyright notices, included license texts, and the .NET
runtime notices. Entries under `NEEDS REVIEW` are unresolved licensing items, not approvals; review them before
changing the dependency set.

The standalone build runs the generator after its self-contained `win-x64` publish restores the runtime package
metadata. After a deliberate dependency change, run the same build command from the repository root to regenerate the
file:

```powershell
powershell -NoProfile -File installer\build-standalone.ps1
```

After a successful standalone publish, check direct dependency coverage without rewriting the file:

```powershell
powershell -NoProfile -File installer\Generate-ThirdPartyNotices.ps1 -Check
```

## Release integrity and provenance

New releases include `asterly-sbom.cdx.json`, a CycloneDX inventory generated from the repository's .NET and npm
dependency manifests, and `SHA256SUMS`, which includes the SBOM. GitHub Actions also publishes build provenance
attestations for `Asterly-Setup.exe`, `Asterly-win-x64.zip` and the SBOM. Older releases do not have these attestations.

New releases also publish and attest `THIRD-PARTY-NOTICES.txt` as a separate asset, include it inside
`Asterly-win-x64.zip`, and list its SHA-256 in `SHA256SUMS`. The release build checks direct dependency coverage after
the self-contained publish; `NEEDS REVIEW` entries remain visible for owner review and do not block a release.

After downloading an asset, first compare its SHA-256 with the matching entry in `SHA256SUMS`. Then use the GitHub CLI
to verify its attestation against this repository:

```powershell
gh attestation verify .\Asterly-Setup.exe --repo alessiobianchini/Asterly
gh attestation verify .\Asterly-win-x64.zip --repo alessiobianchini/Asterly
gh attestation verify .\asterly-sbom.cdx.json --repo alessiobianchini/Asterly
gh attestation verify .\THIRD-PARTY-NOTICES.txt --repo alessiobianchini/Asterly
```

Verification requires a recent `gh` version with `attestation verify` support and an online connection to GitHub.
Do not install an artifact if the checksum or provenance verification fails.

## Where settings live

Three sources, read in this order (last one wins):

1. `appsettings.json` next to `Asterly.exe` in the install folder — shipped defaults
   (`src/Asterly.Api/appsettings.json`). **Overwritten by every upgrade.**
2. Environment variables, using the standard ASP.NET Core double-underscore syntax, for example
   `Limits__MaxTokensPerRun=2000000` ([configuration](configuration.md#application-settings)).
3. `appsettings.user.json` **next to the database**, read last so it overrides the other two and survives reinstalls
   (`src/Asterly.Api/AsterlyHost.cs:48`, implementation at `:622`). Put anything site-specific here:
   `Automation`, `Resilience`, `Support:LogsDirectory`, `Access:AllowRemote`.

The in-memory override in the desktop host (`src/Asterly.Desktop/TrayApplicationContext.cs:181-183`) sets the database
path last of all, so the connection string in `appsettings.json` does not move the desktop app's data.

On the default per-user install, all three live in folders and environment scopes the signed-in user owns
(`installer/Asterly.iss:11-14`). In `/ALLUSERS` mode, Program Files protects `appsettings.json`, but the user-scope
environment and `appsettings.user.json` remain writable by the account running Asterly. So configuration here is an
administrator's channel against *other* accounts and against a leaked access token, not against the account Asterly
runs as. HKLM and the machine-scope environment are genuinely not writable by a standard user, but a same-named
user-scope variable shadows a machine-scope one in the process environment block ASP.NET Core reads, so neither is
enforceable on its own. What an administrator can enforce is the machine policy under `HKLM\SOFTWARE\Policies\Asterly`:
it can forbid Turbo Mode, set a minimum approval policy, restrict MCP commands and LLM endpoint hosts, switch off the
update check, pin remote access off and require audit forwarding, and the user file cannot loosen it
([decision 0020](decisions/0020-hklm-machine-policy.md)). A per-machine install does not by itself make any setting
enforceable. See [what configuration can enforce](configuration.md#what-configuration-can-enforce).

## Group Policy templates

`installer/policy/Asterly.admx` and `installer/policy/en-US/Asterly.adml` describe every machine policy value
(`HKLM\SOFTWARE\Policies\Asterly`, [the table](configuration.md#machine-policy-values)). They are in the repository,
not in the installer. To use them:

1. Copy `Asterly.admx` to `%SystemRoot%\PolicyDefinitions` (or your domain's central store,
   `\\<domain>\SYSVOL\<domain>\Policies\PolicyDefinitions`) and `Asterly.adml` to its `en-US` subfolder.
2. In the Group Policy editor open **Computer Configuration > Administrative Templates > Asterly**.
3. Set the policies you need. **Not configured** leaves Asterly's own default in force; each policy's help text says
   what that default is.

Two policies only work in one direction on purpose: **Forbid remote access** writes 0 and **Forward audit entries to
the Windows event log** writes 1. Setting either to **Disabled** deletes the value instead of writing the opposite
number, because the application rejects the opposite number as malformed. The templates cannot write a value the
application calls malformed (a test pins this). The two list policies take one entry per line and must not contain
blank lines, schemes, ports or paths; a bad line fails the whole Asterly policy source closed. Restart Asterly after a
change: the policy is read when the application starts (the update switch is read on every check).

Not verified: these templates were checked against the code and as XML, but no live Group Policy deployment was
tested, and the list policies' empty-line handling in the Group Policy editor was not observed. Test on a pilot
machine and look for the `The machine policy registry key ...` lines in `api.log` before rolling out.

## Where data lives

All of it under `%LocalAppData%\MAFBot` — the folder keeps its pre-rename name
([Development](development.md#getting-started), `src/Asterly.Desktop/Program.cs:26-28`).

| Path | Contents | Source |
| --- | --- | --- |
| `%LocalAppData%\MAFBot\mafbot.db` | SQLite database: chat history, bots, rooms, endpoints, plugin settings, approvals, audit entries | `src/Asterly.Desktop/TrayApplicationContext.cs:163` |
| `%LocalAppData%\MAFBot\mafbot.db.keys` | Data Protection key ring, the owner access token, and the API's session state | `src/Asterly.Api/AsterlyHost.cs:459-484` |
| `%LocalAppData%\MAFBot\mafbot.db.backups` | Online `VACUUM INTO` backups, newest 10 per label | `src/Asterly.Api/Data/DatabaseMaintenance.cs:9,12-29,69-79` |
| `%LocalAppData%\MAFBot\logs` | `desktop.log` (capped at 1 MiB plus one `desktop.log.1` generation) and the API's `api.log` | `src/Asterly.Desktop/Program.cs:32-39`, [configuration](configuration.md) `Support:LogsDirectory` |
| `%LocalAppData%\MAFBot\wiki` | Workspace wiki Markdown pages | [Concepts](concepts.md#workspace-wiki), `Wiki:RootPath` |
| `%LocalAppData%\MAFBot\active-url.txt` | The loopback URL the tray process is serving | `src/Asterly.Desktop/Program.cs:30` |
| `%LocalAppData%\MAFBot\preferred-port.txt` | The port the last launch served on, so a machine with 5288 taken keeps the same browser storage origin instead of starting empty ([#960](https://github.com/alessiobianchini/Asterly/issues/960)) | `src/Asterly.Desktop/Program.cs:37`, `WebOriginResolver.cs` |

**Secrets are encrypted at rest but the database is not.** LLM keys and secret-valued plugin settings are protected
with ASP.NET Core Data Protection (DPAPI on Windows, `src/Asterly.Api/AsterlyHost.cs:41-51`); everything else — chat
messages, room configuration, audit entries — is plain SQLite, readable by anyone who can read the file. Treat the
folder as user-profile-protected, not as encrypted. See [architecture and security](architecture-security.md#security-model).

Anyone running as that Windows user can decrypt the saved secrets, and anyone who can read the profile folder can read
the database. `src/Asterly.Api/AsterlyHost.cs:50` calls `ProtectKeysWithDpapi()` without the machine flag, so the key
ring is bound to the current user account rather than to the machine.
The database itself is not encrypted; use BitLocker or device encryption. The
model is documented in [architecture and security](architecture-security.md#security-model). Restrict
the profile folder itself, and note that a non-loopback deployment with `Access:AllowRemote` puts
chat content on the network.

## Deleting chat content and what survives it

Deleting a room or clearing its history removes the rows and the derived memory chunks, and the connection runs with
SQLite `secure_delete=ON` (`src/Asterly.Api/AsterlyHost.cs`), so the freed pages are zeroed instead of keeping the old
text. A `wal_checkpoint(TRUNCATE)` runs afterwards, which moves the not-yet-checkpointed pages out of
`mafbot.db-wal` and into the main file. Verify with a byte search of `mafbot.db` and `mafbot.db-wal` for a phrase you
deleted: it must not be found.

What that does **not** remove is the backup copies. `VACUUM INTO` backups in
`%LocalAppData%\MAFBot\mafbot.db.backups` (`src/Asterly.Api/Data/DatabaseMaintenance.cs`) are snapshots taken at the
time of the backup, so a deleted message stays readable in every backup made before the deletion, until the retention
prune or an explicit removal gets to it. The delete and clear-history dialogs list how many copies exist and offer an
opt-in, audited removal of exactly the files that listing showed (`GET /api/rooms/backups` returns file names inside
the backup folder, never paths or content). The option is off by default: removing backups destroys restore points, and
a copy written after the confirmation was shown is never deleted, because the request carries the listed names back.

## Outbound network endpoints

By default Asterly listens on `http://127.0.0.1:5288` and accepts remote connections only from loopback
(`src/Asterly.Desktop/Program.cs:8`, `Access:AllowRemote=false` in `src/Asterly.Api/appsettings.json:67-69`,
[architecture and security](architecture-security.md#security-model)).

| Destination | When | Source |
| --- | --- | --- |
| `https://api.github.com/repos/alessiobianchini/Asterly/releases/latest` | 10 s after start, then every 6 h, plus the manual "check for updates" | `src/Asterly.Desktop/GitHubUpdateService.cs:22-23`, `src/Asterly.Desktop/TrayApplicationContext.cs:155,367-376` |
| `https://github.com/alessiobianchini/Asterly/releases` | the browser link on the release page | `src/Asterly.Desktop/GitHubUpdateService.cs:24` |
| Release asset URLs (`Asterly-Setup.exe`, `SHA256SUMS`) | only during a download the user starts; the installer is refused unless its SHA-256 is listed in `SHA256SUMS` | `src/Asterly.Desktop/GitHubUpdateService.cs:25-28`, [Releasing](releasing.md#release-signing-and-update-verification) |
| Your configured LLM base URLs | every model call | [configuration](configuration.md), `OpenAiCompatible`/`AzureOpenAI`/`Anthropic`/`GoogleGemini`/`Ollama` ([README](../README.md#supported-llm-providers)) |
| Your configured plugin and webhook targets | tool calls | [configuration](configuration.md) |
| Any OTLP collector you point it at | telemetry, **only** if `OTEL_EXPORTER_OTLP_ENDPOINT` is set; unset means no exporter is registered and nothing leaves | `src/Asterly.ServiceDefaults/Extensions.cs:84-91` |

There is no telemetry upload by default: the OTLP exporter is added only when `OTEL_EXPORTER_OTLP_ENDPOINT` has a value
(`src/Asterly.ServiceDefaults/Extensions.cs:86-91`), and `src/Asterly.Api/appsettings.json` defines no telemetry
endpoint. The in-app dashboard is served from memory and from `api.log`
([Operations](operations.md#health-and-observability-reference)). No crash-reporting or analytics service is contacted from the files
above.

Certificate pinning is **not observed in the files this page cites**, so treat outbound TLS as the system trust store:
if you need MITM protection, control it at the network or machine level. For updates, redirect hops are walked by
Asterly itself rather than by the framework (`installer` download client `AllowAutoRedirect` off, capped at
`MaxRedirectHops = 5`, each hop re-checked against the host allowlist:
`src/Asterly.Desktop/GitHubUpdateService.cs:39-56`, `src/Asterly.Api/AsterlyHost.cs:65-74`).

For a firewall allowlist you need: `api.github.com`, `github.com` and the release-asset redirect host for updates,
plus the LLM and plugin hosts your deployment configures (the GitHub plugin defaults to `https://api.github.com`,
`src/Asterly.Api/Plugins/GitHubPluginProvider.cs:21`). Blocking the GitHub hosts leaves the app fully working; the
update check logs and does nothing else (`src/Asterly.Desktop/TrayApplicationContext.cs:384-406`). A host you leave out
does not produce an admin-facing error: the LLM call or tool call fails inside the run and the message surfaces in that
run's activity or `api.log`, so a silently missing host looks like a model problem, not a firewall problem.

## Upgrades

- **Per-user installs:** update checks run on their own; the update does not. Every 6 h, and once 10 s after start, the tray asks GitHub
  for the latest release and, if one exists, changes its menu text and shows a balloon (`src/Asterly.Desktop/TrayApplicationContext.cs:367-406`).
  Nothing is downloaded at that point, and a failed check only logs (`:402-405`).
- **Per-machine installs:** the updater does not check GitHub or download/start an installer. The tray says **Updates
  managed by IT**; install upgrades with the same `/ALLUSERS` command through your elevated deployment tool. This
  avoids attempting to overwrite protected Program Files or displaying a UAC prompt that a background deployment
  could not answer (`src/Asterly.Desktop/TrayApplicationContext.cs`).
- **Installing takes a person.** Clicking the balloon or the tray item (`src/Asterly.Desktop/TrayApplicationContext.cs:144-147,408-419`)
  opens a Yes/No prompt, then `PromptAndInstallUpdateAsync` (`:460-531`): confirm any active runs are cancelled, download
  the installer, verify its SHA-256 against `SHA256SUMS` and the Authenticode signature (`GitHubUpdateService.cs:172-204`),
  write the clean-exit marker, start the setup with `/VERYSILENT` and exit (`:500-515`). So on a shared or kiosk machine
  the update waits for someone who is logged in.
- **Machine policy turns the check off.** `Updates:Enabled` = 0 under `HKLM\SOFTWARE\Policies\Asterly` (or the
  **Allow Asterly to check for updates** Group Policy set to Disabled) stops the automatic and the manual check on every
  install, and the tray shows **Updates managed by IT**. The desktop process reads it from the registry on each check,
  so the user file cannot turn it back on. A per-machine install keeps its own behaviour whatever the policy says. Not
  verified on a live GPO deployment. Without the policy, a blocked
  `api.github.com` or an unreachable release page has that effect and only logs. If a release publishes no `SHA256SUMS`
  asset the download is refused outright (`src/Asterly.Desktop/GitHubUpdateService.cs:188-191`), and when the release has
  no installer asset the tray just opens the release page in the browser (`TrayApplicationContext.cs:487-491`).
- **Signing depends on how the release was built, not on your machine.** Every release publishes `SHA256SUMS` and the
  updater always requires the installer's SHA-256 to be listed there (`src/Asterly.Desktop/UpdateVerifier.cs:40-56`).
  The Authenticode check is additional and applies only to builds made while both `WINDOWS_SIGNING_CERT_BASE64` and
  `WINDOWS_SIGNING_CERT_PASSWORD` were configured (`.github/workflows/release-desktop.yml:52-68`): with them, the
  certificate subject is pinned into `Asterly.exe` and a later installer must be signed by that exact subject
  (`src/Asterly.Desktop/UpdateVerifier.cs:17-20,58-66`); without them the release is unsigned and only the checksum is
  checked. A renewed certificate must keep the same subject. Whichever way, a failed check deletes the download,
  installs nothing and points at the release page
  ([Releasing > Release signing](releasing.md#release-signing-and-update-verification)). To find out which case your fleet
  is in, run `Get-AuthenticodeSignature Asterly-Setup.exe` on a downloaded installer: `NotSigned` means no pinned
  signer, `Valid` means the updater also checks the subject.
- **Manual.** Run the new `Asterly-Setup.exe`; a per-user install upgrades in place, while a per-machine upgrade must
  use `/ALLUSERS`. Verify with `Get-FileHash Asterly-Setup.exe` against `SHA256SUMS`.
- **What survives an upgrade:** `mafbot.db`, its keys folder, its backups, logs, wiki, and `appsettings.user.json` —
  all outside the install folder. **What is replaced:** `appsettings.json`, so keep site overrides in
  `appsettings.user.json`.

## Uninstall

Uninstall from *Settings > Apps* or:

```powershell
& "$env:LOCALAPPDATA\Programs\Asterly\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
# For a per-machine install, run the elevated uninstaller from Program Files.
& "$env:ProgramFiles\Asterly\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
```

It removes the program folder, the `HKCU\...\Run` entry (`installer/Asterly.iss:31`) and the `AsterlyWatchdog`
scheduled task, by running `Asterly.exe --unregister-watchdog` before the files go
(`installer/Asterly.iss:54-58`, `src/Asterly.Desktop/WatchdogTask.cs:16-19`).

An existing per-user install does not convert in place: uninstall it first, then run Setup with `/ALLUSERS`. This
does not delete or move `%LocalAppData%\MAFBot`. Per-machine uninstall requires an elevated process; the app data
remains per-user afterward.

**It leaves all data behind.** `installer/Asterly.iss` has no `[UninstallDelete]` section, so
`%LocalAppData%\MAFBot` — the database with every chat message, the keys folder, the backups folder, logs and wiki —
stays on the machine after a clean uninstall. On a departing employee's laptop that means the history is still there.

To wipe it deliberately (data loss is permanent, and the backups inside it go too):

```powershell
Remove-Item -Recurse -Force "$env:LOCALAPPDATA\MAFBot"
```

Order matters for anything else you want to keep: copy the data first, uninstall last. A silent uninstall also does
not remove a desktop icon or a scheduled task that was created by an older build; check
`Get-ScheduledTask -TaskName AsterlyWatchdog` after uninstalling.

## Moving an installation to another machine

Copy these together, or secrets become unreadable and the app starts empty:

- `%LocalAppData%\MAFBot\mafbot.db` (close the app first, or copy the `.db` plus its `-wal`/`-shm` siblings)
- `%LocalAppData%\MAFBot\mafbot.db.keys`
- `appsettings.user.json` if you have one

On the target machine install Asterly, stop it, place the files in the same paths, start it. Two caveats you cannot
work around by copying:

- The key ring is protected with **Windows DPAPI**, which is tied to the original user account and machine. Secrets
  encrypted on the old machine cannot be decrypted on a new one. The reliable route is **Settings > Export settings**
  (`/api/settings/export`) on the old machine and **Import** on the new one, then re-enter the LLM keys and secret
  plugin settings ([configuration](configuration.md)).
- If you do move the whole `%LocalAppData%\MAFBot` folder to a new path, set `ConnectionStrings:DefaultConnection` in
  the target's `appsettings.user.json` — the keys and backup folders are derived from the database path
  (`src/Asterly.Api/AsterlyHost.cs:459-484`), so a mismatch silently starts a fresh, empty database next to the old one.

## First-run checklist for a managed fleet

1. Install silently with the task set you want.
2. Write `appsettings.user.json` next to the (not yet created) database folder, or let the app create it on first run;
   it is read last (`src/Asterly.Api/AsterlyHost.cs:486-510`).
3. Configure the LLM endpoint under **Settings > LLM Endpoints**, or import a settings bundle.
4. Confirm the doctor is clean: **Settings > Diagnostics** or `GET /api/system/doctor`
   (`src/Asterly.Api/Endpoints/SystemDoctorEndpoints.cs:31-37`).
5. Decide the watchdog: `Resilience:AutoRestart:*` controls the `AsterlyWatchdog` scheduled task that runs
   `Asterly.exe --watch` every minute (`src/Asterly.Desktop/WatchdogTask.cs:16-22`,
   [resilience](resilience.md#unexpected-exits)); `false` removes the task.
6. Set the machine policy if you need to forbid Turbo Mode, require approvals, limit LLM hosts, switch off the update
   check, pin remote access off or require audit forwarding
   ([machine policy values](configuration.md#machine-policy-values)); import the
   [Group Policy templates](#group-policy-templates) first if you use GPO. If you set the LLM host list, check
   **Settings > Diagnostics** afterwards: an endpoint on an unlisted host (including the seeded `localhost` one) is
   reported as not contacted.
7. Leave `Access:AllowRemote` at `false` unless you have read the
   [remote access notes](configuration.md#remote-access) first.

The installer registers no Windows service or all-users Run key. A per-machine install changes the program-file
location only; each user's startup setting, watchdog task and data remain per-user.
