# Security questionnaire

Answers to the questions vendor security reviews usually ask. Each answer is Yes, No, Partly or Not applicable, with
one or two sentences and the evidence. A No is a real answer. "Not established" means the repository does not show
the fact and the project owner has not stated it.

Context that changes many answers: Asterly is a self-hosted, single-user Windows desktop app under the MIT license. The
project runs no hosted service. See the [enterprise evaluation page](enterprise.md) first. This is not a compliance
statement and not legal advice.

## Organisation and assurance

| # | Question | Answer | Detail and evidence |
|---|---|---|---|
| 1 | Do you hold a SOC 2, ISO 27001 or similar certification? | No | None exists. The project is community open source with no audited management system. |
| 2 | Has an independent penetration test been performed? | No | None is known or published. An internal [threat model](threat-model.md) exists. |
| 3 | Do you offer an SLA or contractual security commitments? | No | Support is community and best effort ([enterprise page](enterprise.md#support-model)). |
| 4 | Is there a vulnerability disclosure channel? | Yes | Private vulnerability reporting on GitHub, described in the [security policy](https://github.com/alessiobianchini/Asterly/security/policy). Answers are best effort; there is no committed response time. |
| 5 | Is the source code available for review? | Yes | Public repository, MIT license (`LICENSE`). |

## Hosting and architecture

| # | Question | Answer | Detail and evidence |
|---|---|---|---|
| 6 | Where is the service hosted? | Not applicable | There is no vendor service. The app runs on the user's Windows machine ([architecture](architecture-security.md#architecture)). |
| 7 | Does the vendor process or store customer data? | No | The project receives no chat data. Data stays on the machine except for what you send to endpoints you configure ([data handling](data-handling.md)). |
| 8 | Are sub-processors used? | Not applicable | The project has none. GitHub hosts releases. Your LLM provider and plugin services are your sub-processors, not the project's. |
| 9 | Does the product support multi-tenancy? | No | One trusted local user per install ([decision 0013](decisions/0013-identity-model-single-local-user.md)). |
| 10 | Is the product available for non-Windows systems? | No | The shipped build is `win-x64` ([administrator guide](admin-guide.md#system-requirements)). |

## Identity and access

| # | Question | Answer | Detail and evidence |
|---|---|---|---|
| 11 | Does it support SSO (SAML, OIDC)? | No | Rejected in [decision 0013](decisions/0013-identity-model-single-local-user.md). |
| 12 | Does it support role-based access control? | No | The owner token and every device token give full use of the app; only the owner can manage device tokens (`src/Asterly.Api/Security/AccessControl.cs`). |
| 13 | Does it support MFA? | No | There is no user account. Access is a per-install random token, or a session cookie issued from it. |
| 14 | Can individual users be attributed in logs? | Partly | Not people. Audit entries made with a per-device token carry that device's label, also in the CSV and JSON export and the Windows event forwarding; approval decisions record the device that decided. A label names a device, not a verified person, and work that continues after its request (a run) is not attributed. Entries made with the owner token carry the OS account running the server and the client IP, which do not distinguish people ([decision 0024](decisions/0024-per-device-access-tokens.md), [decision 0013](decisions/0013-identity-model-single-local-user.md)). |
| 15 | Can access be revoked? | Yes, per device | Revoking a device token (Settings > General > Devices) ends its bearer access, its browser sessions and its open streams at once, leaves other devices untouched and is audited; a restart does not bring it back. Tokens can have an expiry. Rotating the owner token (`POST /api/system/rotate-token`) revokes every session, bearer and device token and is audited. A device token cannot create or revoke tokens. A run already in progress continues in the background. Sessions otherwise last up to 30 days. |
| 16 | Are default network exposures minimal? | Yes | Loopback only by default, checked on the socket peer and the `Host` header. `Access:AllowRemote` is off, and a non-loopback binding needs HTTPS or a trusted TLS proxy ([configuration: remote access](configuration.md#remote-access)). |
| 17 | Can an administrator enforce settings a user cannot change? | Partly | Eight values via `HKLM\SOFTWARE\Policies\Asterly`: Turbo Mode allowed, minimum approval policy, MCP command allowlist, the MCP private-address opt-out, the LLM endpoint host allowlist, the update check, remote access (off only) and event log forwarding (on only), with ADMX and ADML templates. Other settings are editable by the account Asterly runs as ([configuration](configuration.md#machine-policy-values)). No live Group Policy deployment was tested. |

## Encryption

| # | Question | Answer | Detail and evidence |
|---|---|---|---|
| 18 | Is data encrypted in transit? | Partly | Browser to API traffic is plain HTTP on loopback by default. TLS to LLM and plugin hosts depends on the URL you configure: `http://` endpoints are accepted (`src/Asterly.Api/Endpoints/LlmEndpointsApi.cs:175`). Remote access requires HTTPS. |
| 19 | Is data encrypted at rest? | No | The SQLite database is plain text: chat, prompts, memory, audit ([threat model: data at rest](threat-model.md#data-at-rest)). Use BitLocker. |
| 20 | Are secrets encrypted at rest? | Yes | LLM keys and secret plugin settings use ASP.NET Core Data Protection with DPAPI, bound to the Windows user (`src/Asterly.Api/Data/SecretProtectionInterceptor.cs`). Any process running as that user can decrypt them. Some plugin endpoints are stored in plain text ([architecture](architecture-security.md#security-model)). |
| 21 | Is certificate pinning used for outbound connections? | No | The system trust store applies. The updater pins the release signer's public key and subject ([administrator guide](admin-guide.md#upgrades)). |
| 22 | Does it support customer-managed keys? | No | Not offered. |

## Logging and monitoring

| # | Question | Answer | Detail and evidence |
|---|---|---|---|
| 23 | Is there an audit log of security-relevant actions? | Yes | Append-only table covering approvals, tool calls, Turbo changes and configuration changes. No API edits or deletes entries. A local user can still edit the SQLite file ([architecture](architecture-security.md#turbo-mode-and-audit-log)). |
| 24 | Can logs be exported or sent to a SIEM? | Partly | `GET /api/audit/export` (CSV or JSON). Optional best-effort forwarding of restricted metadata to the Windows Application event log, off by default and enforceable on by machine policy; not a tamper-proof pipeline ([configuration](configuration.md#windows-audit-forwarding)). |
| 25 | What is the log retention? | Yes | Audit 180 days by default, configurable, `0` keeps all (`Audit:RetentionDays`). Application logs are capped files (`desktop.log` 1 MiB plus one archive). |
| 26 | Are secrets kept out of logs? | Partly | Known secret patterns and values are redacted. The redactor cannot identify every secret, and approval comments are not necessarily redacted ([configuration](configuration.md#windows-audit-forwarding), [architecture](architecture-security.md#turbo-mode-and-audit-log)). |

## Development and supply chain

| # | Question | Answer | Detail and evidence |
|---|---|---|---|
| 27 | Is there a secure development process? | Partly | Pull requests, CI with build, tests, coverage floor and lint, pinned actions and a documented [threat model](threat-model.md). Much of the code is written by AI agents and merged by the repository owner on a mechanical CI gate; human line-by-line review of every change is not required ([decisions 0005 and 0021](decisions/0021-supervisor-merges-every-pr.md)). |
| 28 | Is static analysis performed? | Partly | CodeQL for C# and JS/TS runs on pull requests and weekly, report-only: it cannot block a merge (`.github/workflows/codeql.yml`). |
| 29 | Are dependencies scanned for vulnerabilities? | Yes | CI fails on High or Critical NuGet and npm advisories; Dependabot proposes weekly updates; NuGet lock files are enforced (`.github/workflows/ci.yml`, `.github/dependabot.yml`). GitHub secret scanning with push protection and Dependabot security updates are on (repository settings, switched on 2026-12-29). |
| 30 | Is a software bill of materials provided? | Yes | New releases carry a CycloneDX SBOM. Older releases do not ([administrator guide](admin-guide.md#release-integrity-and-provenance)). |
| 31 | Are releases signed and verifiable? | Partly | Authenticode-signed with a self-signed certificate, SHA-256 checksums and GitHub build provenance for new releases. The certificate is not publicly trusted, so Windows warns ([issue 589](https://github.com/alessiobianchini/Asterly/issues/589)). |
| 32 | Are third-party licenses documented? | Yes | `THIRD-PARTY-NOTICES.txt` ships with the installer and the release. Items marked `NEEDS REVIEW` are unresolved. |

## Incident, backup and continuity

| # | Question | Answer | Detail and evidence |
|---|---|---|---|
| 33 | Is there an incident response process? | No | No documented process, contacts or notification timelines. Not established. |
| 34 | Are data backups available? | Yes | On-demand and scheduled online backups; scheduled backups are off by default ([architecture](architecture-security.md#backup-and-restore)). Backups hold unencrypted chat data, so protect them like the database. |
| 35 | Is there protection against database corruption? | Partly | Startup `quick_check` and recovery mode; restores are manual, never automatic. |
| 36 | Can customer data be deleted on request? | Yes | Delete a room or clear history; set `Chat:RetentionDays`; `Remove-Item` the data folder. Earlier backups keep copies unless removed ([administrator guide](admin-guide.md#deleting-chat-content-and-what-survives-it)). Uninstall leaves the data folder. |
| 37 | Is there a patch process and an update channel? | Partly | Releases on GitHub; per-user installs check every 6 hours and install only after a person confirms; per-machine installs are updated by IT. No patch timeline or supported-version policy is stated. |

## AI specifics

| # | Question | Answer | Detail and evidence |
|---|---|---|---|
| 38 | Is customer data used to train models? | No | The project trains no models and receives no data. Whether your LLM provider trains on prompts is set by your contract with that provider, not by Asterly ([data handling](data-handling.md)). |
| 39 | Which models and providers are used? | Not applicable | None is bundled. You configure OpenAI-compatible, Azure OpenAI, Anthropic, Google Gemini or Ollama endpoints, including local ones ([README](../README.md)). |
| 40 | Is there protection against prompt injection? | Partly | Untrusted content is wrapped in random tags, tool exposure and approval tiers are computed by the application, and outbound `web_fetch` or `web_search` after any other tool call needs approval. This reduces risk and does not eliminate it ([threat model](threat-model.md), [room rules](room-rules.md#prompt-injection)). |
| 41 | Is there human oversight of AI actions? | Yes | Tool calls above Tier 0 need approval in normal mode, with `Always` and an administrator floor available. Turbo Mode disables approvals, and an administrator can forbid it by policy ([approval classification](../APPROVAL_CLASSIFICATION.md)). |
| 42 | Can the model take harmful actions on the machine? | Partly | An approved terminal or MCP command runs with the user's permissions. There is no operating-system sandbox ([architecture](architecture-security.md#local-terminal)). |
| 43 | Are AI usage limits enforced? | Yes | Per-run turn and token limits, per-IP rate limits. The token budget is a soft guard and a run can overshoot ([decision 0011](decisions/0011-token-budget-is-a-soft-guard.md)). |
| 44 | Is telemetry collected by the vendor? | No | No telemetry upload. OpenTelemetry export happens only if you set `OTEL_EXPORTER_OTLP_ENDPOINT` (`src/Asterly.ServiceDefaults/Extensions.cs:86`). The update check contacts GitHub ([data handling](data-handling.md#telemetry-and-update-checks)). |
