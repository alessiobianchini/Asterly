# Changelog

All notable user-visible changes to Asterly are listed here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

The 1.17.x line is summarized as one group below. For exact contents and assets of any release, including versions
before 1.17.0, see [GitHub Releases](https://github.com/alessiobianchini/Asterly/releases).

## [Unreleased]

### Fixed

- A bot reply that asks for you with `NEEDS-USER:` now shows a Windows notification. Before, the room's automation
  paused without one, and Telegram was told only when the reply started with the marker.
- A run that stops on an error also shows a Windows notification, with the reason.

## [1.18.6] - 2027-01-02

### Fixed

- Text pasted into the room rules, project context, automation or skill boxes is no longer cut at 4,000 characters
  without a word. The form keeps it whole, shows the count and cannot be saved until it fits.
- A bot whose skill instructions are each within their limit can always be saved and imported. An instruction that is
  too long is named in the error.

## [1.18.5] - 2026-12-31

### Fixed

- The warning about a backup copy that could not be deleted no longer stays on screen after another action, and it is
  not lost when the confirmation is closed early.
- A run that stops because the network drops in the middle of an answer resumes by itself once the LLM endpoint is back.

### Removed

- Support for upgrading in place from versions older than 1.17.28, the last ones named MAFBot. From such a version,
  install 1.18.4 first. The data folder keeps its name.
- Releases no longer include `MAFBot-Setup.exe`, a copy of `Asterly-Setup.exe` under the old name.

## [1.18.4] - 2026-12-31

### Fixed

- A database error while Asterly checks whether an unreachable LLM endpoint is back no longer stops the backend.
- When automatic recovery from an LLM outage gives up, the room says so, why, and how to continue.
- Deleting a room or its history now warns when a backup copy could not be deleted and the text is still readable in it.
- The heartbeat also starts in a room that has no messages yet.
- A bot that says it filed issues ("both issues filed", "created #12") without a tool call that can do it gets the
  "not verified" notice.

### Security

- Exporting the settings writes an audit entry (`settings.exported`) that says whether the secrets were included.
- A device token refused by an endpoint reserved to the owner is audited as `auth.owner_only_denied`.

### Changed

- The `room.backups.deleted` audit entry has the outcome `all_deleted`, `some_kept` or `none_found`; `succeeded` is no
  longer used.

## [1.18.3] - 2026-12-30

### Fixed

- If the chat fails to show one event of a run, the run still ends on screen, and the browser console names the event type.
- A silent install no longer fails because the watchdog starts the old build while Setup is replacing it. The keeper skips
  its turn while Setup publishes its mutex, and restarts on the next tick.
- Windows and inventory tools show the installed version. Every release was listed as 1.8.0.

## [1.18.2] - 2026-12-29

### Fixed

- After an install or update, bot terminals can follow linked folders again (for example pnpm's default layout). Before, it
  took a new Windows sign-in.
- When two tabs save a room's automation at the same moment, one is refused instead of silently overwriting the other.

### Security

- A linked skills folder no longer loads skills from outside a room's allowed folders.

## [1.18.1] - 2026-12-29

### Fixed

- The code index of a room no longer fails as a whole when one folder cannot be read: it skips the folder and says so.
- The code index of a room is limited to 64 MB of source, so a folder with many checkouts cannot fill the memory.
- Saving a room's automation from a tab opened before a configuration change is refused instead of restoring the old values.

### Security

- The code index no longer follows a link that leads outside a room's allowed folders. The file tools already refused it.

## [1.18.0] - 2026-12-29

### Added

- Per-device access tokens. In **Settings > General > Devices** the owner creates a labelled token for each phone, laptop
  or browser, with an optional expiry, and revokes one without signing out the others. A token is shown once and only its
  hash is stored. Audit entries and approval decisions made with a device token show its label, also in the CSV and JSON
  export. A label names a device, not a verified person, and a device token still gives full use of the app. Only the
  owner token can create, list or revoke device tokens or rotate the owner token; rotating it revokes every device token.
  See [decision 0024](docs/decisions/0024-per-device-access-tokens.md).
- Machine policy for LLM endpoint hosts (`Llm:AllowedEndpointHosts`): an administrator decides which hosts may be used
  as LLM endpoints. It applies when saving and importing endpoints and bot base URLs, to model discovery and health
  checks, and to every model call. Refusals are audited as `llm.endpoint_policy_denied`.
- Machine policy to turn off the update check (`Updates:Enabled` = 0), pin remote access off (`Access:AllowRemote` = 0)
  and require Windows event log forwarding (`Audit:EventLog:Enabled` = 1). Each is shown under
  **Administrator-managed settings**.
- Group Policy templates (`installer/policy/Asterly.admx` and `en-US/Asterly.adml`) for every machine policy value.
  They have not been tested on a live Group Policy deployment.

## [1.17.55] - 2026-12-29

### Changed

- The chat header shows run status as a sentence, without the internal status code.
- The README now describes the product for first-time visitors. Developer and release notes moved to
  [Development](docs/development.md) and [Releasing](docs/releasing.md).

### Added

- An About card in **Settings > Diagnostics** with the running version, commit and license.
- A setup checklist in an empty chat until an LLM endpoint, a bot and a room are in place.
- Evaluation pages for reviewers: evaluating Asterly, security questionnaire and data handling.
- `SECURITY.md`, `CONTRIBUTING.md`, `SUPPORT.md`, issue forms and a pull request template.

### Security

- All bundled bots now ask for approval in a new installation. UxUiDesigner, QAEngineer and Tester used to start with
  approvals off. Existing installations keep their settings: look for the "No approval" badge in **Settings > Bots**.
- Links in chat messages use the validated URL, and links with control characters or embedded credentials stay plain text.

## [1.17.x] - 2026-12-06 to 2026-12-28

Releases 1.17.0 to 1.17.54. Some version numbers in the range were never tagged. Derived from the commit history
between the `v1.16.0` and `v1.17.54` tags.

### Added

- **Approvals and policy:** an administrator can set a minimum approval policy, forbid Turbo Mode and restrict MCP
  endpoints through machine policy under `HKLM\SOFTWARE\Policies\Asterly`. Locked settings show in the UI.
- **Audit:** per-plugin and per-bot tool usage reports, audit forwarding to the Windows Application Event Log, and
  configuration changes recorded with the keys that changed.
- **Installer:** optional per-machine install mode (`/ALLUSERS`) for managed fleets.
- **Telegram chat bridge:** outbound-only, with pairing and an allowlist of private chats.
- **Data lifecycle:** scheduled online backups, chat retention (`Chat:RetentionDays`), and secure removal of deleted
  chat content with an audited backup removal.
- **Network:** support for authenticated corporate proxies.
- **Skills:** Agent Skills loaded from folders and assigned to individual bots, plus a read-only Skills tab in Settings.
- **Chat:** send messages while a run is active (delivered at the next turn), edit or delete a queued message, a
  failed-run entry with Retry, tool-call arguments and duration in a collapsed view, and a keyboard shortcuts dialog.
- **Rooms:** per-room automation overrides, a live automation indicator, a Turbo Mode banner, and a per-room option to
  hide the banner.
- **Limits:** a configurable token budget per LLM endpoint, with a room override.
- **Agents and plugins:** a read-only research helper tool, native GitHub pull request, checks and comment tools, and
  a type-first new-plugin dialog.
- **Reliability:** a per-user watchdog that restarts Asterly after a crash, and a confirmation before Exit or an
  update cancels active bot runs.
- **Observability:** a latency percentile trend in the Settings dashboard.
- **Supply chain:** new releases include a CycloneDX SBOM, build-provenance attestations, a `SHA256SUMS` that covers
  them, and `THIRD-PARTY-NOTICES.txt`.

### Changed

- The in-app updater pins the release signer's public key, and a `v*` release build fails without signing secrets.
- Remote access requires HTTPS or a trusted TLS proxy.
- Browser sign-in uses a revocable session instead of a copy of the access token.
- Settings editors and confirmations use accessible in-app dialogs instead of browser dialogs.
- Long chats load faster: history is paged, markdown rendering is memoized and the mounted transcript is bounded.
- Superseded installers are cleaned up after a completed update.

### Fixed

- More secret formats are masked in tool output, plugin responses, audit lists and exports (AWS keys, JWTs, private
  keys, webhook URLs, SQL connection strings). The notifier webhook URL and SQL connection string are encrypted at rest.
- Origin-changing redirects from plugin endpoints are refused, and MCP endpoint rules cover more loopback and private
  address spellings.
- Approval-bypass flags in the terminal and CLI agent plugins are refused, including under the approval floor.
- Approval decisions are recorded only by the caller that wins the decision.
- Replace-import of settings keeps stored credentials and never stores the redaction placeholder.
- The web UI recovers from render crashes, announces finished replies and new approvals to screen readers, and gives
  approval buttons unique names.
- Telegram: editing the chat-ID list now reports a conflict instead of overwriting a pairing.

[Unreleased]: https://github.com/alessiobianchini/Asterly/compare/v1.18.6...HEAD
[1.18.6]: https://github.com/alessiobianchini/Asterly/compare/v1.18.5...v1.18.6
[1.18.5]: https://github.com/alessiobianchini/Asterly/compare/v1.18.4...v1.18.5
[1.18.4]: https://github.com/alessiobianchini/Asterly/compare/v1.18.3...v1.18.4
[1.18.3]: https://github.com/alessiobianchini/Asterly/compare/v1.18.2...v1.18.3
[1.18.2]: https://github.com/alessiobianchini/Asterly/compare/v1.18.1...v1.18.2
[1.18.1]: https://github.com/alessiobianchini/Asterly/compare/v1.18.0...v1.18.1
[1.18.0]: https://github.com/alessiobianchini/Asterly/compare/v1.17.55...v1.18.0
[1.17.55]: https://github.com/alessiobianchini/Asterly/compare/v1.17.54...v1.17.55
[1.17.x]: https://github.com/alessiobianchini/Asterly/releases
