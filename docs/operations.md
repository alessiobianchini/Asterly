# Operations

This page is a link map for day-to-day operation. It points to authoritative pages instead of copying changing
settings or procedures.

## Check health

Open **Settings > Diagnostics** or call `GET /api/system/doctor`. The doctor checks readiness and reports
configuration, endpoint, backup and memory problems
(`src/Asterly.Api/Endpoints/SystemDoctorEndpoints.cs`,
[project README: Observability and Health](../README.md#observability-and-health)).

Use `/api/health` for liveness and `/api/health/ready` for dependency readiness. Readiness checks SQLite, the data
protection key ring and the configured default endpoint
(`src/Asterly.Api/Observability.cs`, [the project README](../README.md#observability-and-health)).

## Check the version

**Settings > Diagnostics > About Asterly** shows the version, short commit and license, with a **Copy version info**
button and links to the documentation, release notes, issue tracker and security policy. The same facts, and nothing
about the machine or its settings, are returned by `GET /api/system/about`
(`src/Asterly.Api/Endpoints/SystemAboutEndpoints.cs`).

## Diagnose a run

Open **Settings > Observability** for the local dashboard: run totals, traces and the redacted tail of `api.log`.
Logs are local; Asterly does not send them to a remote analytics service by default
(`src/Asterly.Api/Observability.cs`, [the project README](../README.md#observability-and-health)).

For support, open **Settings > Diagnostics > Download support bundle** or call
`GET /api/system/support-bundle`. The bundle includes environment and doctor data plus redacted log tails; it does
not include the database or key ring
(`src/Asterly.Api/Endpoints/SupportBundleEndpoints.cs`).

## Back up and restore

Download or create a manual backup with `POST /api/system/backup`, or enable the scheduled backup settings in
[Configuration](configuration.md#scheduled-backups). Backups are in `<database>.backups` beside the SQLite database.
Restore stops Asterly, removes live `-wal` and `-shm` files, replaces the database with a backup, and starts Asterly
again ([Architecture and security: Backup and restore](architecture-security.md#backup-and-restore)).

## Upgrade

Use the tray update prompt or run `Asterly-Setup.exe` manually. A downloaded installer is accepted only after SHA-256
and, on signed releases, certificate checks
([Administrator guide: Upgrades](admin-guide.md#upgrades),
[Release signing and update verification](../README.md#release-signing-and-update-verification)).

Keep `appsettings.user.json` beside the database. The packaged `appsettings.json` is replaced during upgrades
([Administrator guide: Where settings live](admin-guide.md#where-settings-live)).

## Troubleshoot

Start with [Troubleshooting](troubleshooting.md). It lists the real application, endpoint and terminal failures
and names the source of each error. For crash recovery and retries, see [Resilience](resilience.md).
