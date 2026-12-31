# Threat model

[Architecture and security](architecture-security.md) lists the controls. This page lists the threats: the trust
boundaries, what crosses them, and which control answers which attack. It is written for a security reviewer who has
not read the source.

Asterly is a single-user desktop product. The threat model therefore assumes the operating system account is trusted:
an attacker who already runs code as that user has the user's files, the key ring and the access token, and no control
described below is meant to stop them. Everything else — other accounts, other machines, websites the user visits, and
any text the model reads — is treated as hostile.

## Data-flow diagram

```mermaid
flowchart LR
  MACH[Other machines] -.->|rejected at the socket| WEB
  ACCT[Other OS accounts] -.->|accepted, then 401 without the token| WEB
  WEB[Browser client on loopback] -->|bearer token or session cookie| API[Embedded ASP.NET Core API]
  API -->|prompts and tool results| LLM[Configured LLM provider]
  API -->|approved calls| TOOLS[Terminal, filesystem, SQL, MCP tools]
  API -->|operator endpoints| PLUG[Integration plugins and GitHub]
  API -->|EF Core| DB[(SQLite: chat, memory, approvals, audit)]
  HOST[Desktop tray host] -->|starts and restarts| API
  WEB -->|AG-UI SSE| API
  WEB -->|web content| INET[Internet]
  INET -.->|untrusted text| TOOLS
```

## Boundaries

| # | Boundary | What crosses it | Who is on the other side |
|---|---|---|---|
| B1 | Browser <-> API | token, session cookie, room and chat writes, SSE | any process that can reach loopback |
| B2 | API -> LLM provider | full room context, tool output, memory summaries | the provider's operator |
| B3 | API -> local tools | commands, file paths, SQL, MCP calls | the machine's filesystem and shell |
| B4 | API -> network egress | model-chosen URLs, operator-configured endpoints | arbitrary web hosts |
| B5 | Untrusted content -> model | fetched pages, file contents, tool results, wiki text | whoever wrote that content |
| B6 | Desktop <-> API process | launch, restart, watchdog mutex | other accounts on the machine |
| B7 | Release feed -> updater | installer download | anyone able to answer the GitHub API |
| B8 | Disk <-> whoever holds the machine | `mafbot.db`, keys folder, logs | a thief or a lost laptop |

## STRIDE by boundary

**B1 Browser <-> API** (`src/Asterly.Api/Security/AccessControl.cs`, `src/Asterly.Api/Security/AccessGate.cs`)

| Threat | Mitigation | Evidence |
|---|---|---|
| Spoofing | Random per-install token, or a session id that is random and never derived from the token; the cookie is HTTP-only, same-site strict, and `Secure` whenever the request is HTTPS | `AccessGate.cs`, `AccessControl.cs`, `architecture-security.md` |
| Replay of a stolen session id | Sessions live as long as the cookie that carries them — 30 days (`AccessGate.cs`, `AccessControl.cs`) — so a copied cookie keeps working until it expires or the API restarts; sign-out revokes that browser, and rotating the token revokes every session | `AccessGate.cs`, `AccessControl.cs`, `architecture-security.md` |
| Stolen device or device token | Each device has its own token (256 random bits, only the hash stored); the owner revokes one without signing out the others, which ends its bearer, sessions and open streams at once. A device credential cannot create, list or revoke tokens or rotate the owner token (403 by default deny), so it cannot mint itself a second token. It still has full use of the app, so revoke it promptly; `auth.device_token_rejected` audit entries show a revoked token still in use, and `auth.owner_only_denied` a device that tried to manage access | `DeviceTokenStore.cs`, `AccessControl.cs`, [decision 0024](decisions/0024-per-device-access-tokens.md) |
| Tampering | Origin check on state-changing cookie requests; CSP with `form-action 'self'` and `frame-ancestors 'none'` | `AccessControl.cs` |
| Repudiation | Append-only audit rows recording actor, OS user and client IP, kept without foreign keys so room deletion does not erase them | `src/Asterly.Api/Data/Entities.cs` |
| Elevation of privilege | There are no roles: one token is full access, which is why the boundary is loopback-only by default | `architecture-security.md` |
| DoS | Per-client-IP rate limits; requests that exceed them are refused rather than queued | `AccessControl.cs`, `architecture-security.md` |

**B2 API -> LLM provider** and **B5 untrusted content -> model**
(`src/Asterly.Api/Orchestration/UntrustedContent.cs`)

| Threat | Mitigation | Evidence |
|---|---|---|
| Information disclosure | Tool output and file reads reach the provider: a provider is a data-egress decision, not a transport detail. An administrator can pin the allowed provider hosts with `Llm:AllowedEndpointHosts` (machine policy, enforced on save, import, discovery, probes and every call, redirect hops included); it limits where, not what a permitted provider does with the data | `architecture-security.md`, `src/Asterly.Api/Agents/LlmEndpointPolicy.cs` |
| Tampering (prompt injection) | Derived text is wrapped in a per-call random tag so the payload can neither close its own block nor add a section that looks like a rule | `UntrustedContent.cs` |
| Elevation of privilege | Tool exposure and approval tiers are computed by the application, never from room instructions or model output | `architecture-security.md` |

**B3 API -> local tools** (`src/Asterly.Api/Orchestration/ApprovalClassificationRegistry.cs`, `src/Asterly.Api/Plugins/TerminalCommandClassifier.cs`)

| Threat | Mitigation | Evidence |
|---|---|---|
| Elevation of privilege | Default `CriticalOnly` policy routes state-changing tools through a human approval request that expires unanswered after `Approvals:TimeoutMinutes` | `ApprovalClassificationRegistry.cs`, `architecture-security.md` |
| Tampering | Terminal commands are read-only only if every pipeline segment starts with an allowlisted inspection command; redirection, substitution and unknown commands fail closed | `TerminalCommandClassifier.cs`, `ApprovalClassificationRegistry.cs` |
| Elevation of privilege | Optional administrator MCP command policy rejects and audits unlisted stdio executables on save, import and connection; it does not restrict arguments, child processes or administrator configuration | `src/Asterly.Api/Plugins/McpCommandPolicy.cs` |
| Information disclosure | Reads stay inside the room's allowed folders; an outbound `web_fetch`/`web_search` after any other tool call escalates to approval and writes an `approval.taint` audit entry | `architecture-security.md` |
| Repudiation | Secret values are redacted before they are logged or audited | `src/Asterly.Api/Plugins/SecretRedactor.cs` |
| Elevation of privilege (accepted) | Turbo Mode bypasses approval for every tool, `Always` policies included, by explicit decision | [0008](decisions/0008-turbo-mode-full-permissions.md) |

**B4 API -> network egress** (`src/Asterly.Api/Plugins/SafeWebFetch.cs`, `SafeEndpointClient.cs`, `EndpointRedirectPolicy.cs`)

| Threat | Mitigation | Evidence |
|---|---|---|
| SSRF to internal hosts | Host resolution first, then refuse any private, reserved or link-local answer, and connect to that vetted address so DNS rebinding cannot substitute another | `SafeWebFetch.cs` |
| SSRF via proxy | `web_fetch` sets `UseProxy = false` so vetting is never delegated to a proxy the model did not choose | `SafeWebFetch.cs` |
| SSRF via redirect | Redirects are followed manually, at most 5, re-validated per hop, refused across origins and on downgrade to plain HTTP | `SafeWebFetch.cs`, `architecture-security.md` |
| DoS | 2 MiB body cap and a 30-second timeout on model-chosen fetches | `SafeWebFetch.cs` |

**B6 Desktop <-> API process** (`src/Asterly.Desktop/Program.cs`)

| Threat | Mitigation | Evidence |
|---|---|---|
| DoS (fork-bomb of watchers) | Named `Local\` mutexes, separate for the app and the watchdog, so a second launch exits instead of stacking supervisors | `Program.cs` |
| Tampering | A keeper that reaches the app mutex would make every launch look like a duplicate, so the watchdog deliberately never takes it | `Program.cs` |

**B7 Release feed -> updater** (`src/Asterly.Desktop/UpdateVerifier.cs`)

| Threat | Mitigation | Evidence |
|---|---|---|
| Tampering (malicious installer) | The published SHA-256 is mandatory: no checksum means the update is refused, and a mismatch throws before any install | `UpdateVerifier.cs` |
| Spoofing (signed-by-wrong-party) | Authenticode subject verification runs **only** when a signer subject is configured; with none pinned, `Verify` returns after the checksum. A `v*` tag release can no longer reach that state — it fails before publishing when the signing secrets or the pin are missing (only a manual `workflow_dispatch` build is unsigned, and is not published) | `UpdateVerifier.cs`, `.github/scripts/Assert-ReleaseSigningSecrets.ps1`, `.github/scripts/Assert-ReleaseSignerPinned.ps1` |

## Data at rest

**Chat history, room memory, prompts, room rules and audit entries are not encrypted at rest.** They are plain-text
columns in the SQLite database: message bodies (which include tool output, `src/Asterly.Api/Data/Entities.cs`),
compacted memory, room rules and project context, bot system prompts, and audit
details. Only secret values are encrypted: LLM keys and their overrides, secret-valued plugin settings and
the endpoints of plugin kinds that carry a credential, handled by `src/Asterly.Api/Data/SecretProtectionInterceptor.cs`
through ASP.NET Core Data Protection, with the key ring stored in a user-restricted folder and, on Windows, itself
protected by DPAPI (`src/Asterly.Api/AsterlyHost.cs`, `architecture-security.md`).

The consequence is that confidentiality of the database depends on the operating system's full-disk encryption.
**Enable BitLocker (or device encryption) on every machine that stores an Asterly data folder.** Without it, a lost
laptop, a disk imaged for forensic collection, a backup copy or a cloud snapshot exposes every conversation and every
approval decision, even though the stored LLM keys are unreadable. Backups inherit the same property: the keys folder
must travel with the database (`architecture-security.md`), and both should be encrypted where they land.

## Residual risks

| Risk | Why it is accepted | Tracked in |
|---|---|---|
| One token, no roles or per-room authorization | Single-user product, and the identity model is decided: one trusted local user, no identity provider, no RBAC | `architecture-security.md`, [decision 0013](decisions/0013-identity-model-single-local-user.md) |
| A device token gives full use of the app | It is not isolation: bots with a terminal run as the owner's Windows account and can read the owner token file, and a label names a device, not a verified person. The benefit is revoking and attributing one device, not limiting it | [decision 0024](decisions/0024-per-device-access-tokens.md) |
| Turbo Mode bypasses all approvals | Accepted after an audit removed the tiered supervisor that was never called | `docs/decisions/0008-turbo-mode-full-permissions.md` |
| Token budget is a soft guard, so a run can overshoot | Check-then-act by design; the guarantee is about starting work, not stopping mid-stream | `docs/decisions/0011-token-budget-is-a-soft-guard.md` |
| Room content is sent to a third-party LLM | The provider is chosen by the user. A local server (for example Ollama) keeps content on the machine, but local-only use is not a setting: an administrator can pin the allowed hosts with the `Llm:AllowedEndpointHosts` machine policy, and listing only loopback hosts has that effect | `configuration.md` |
| Data at rest relies on BitLocker | No database encryption layer; SQLCipher is out of scope here and needs its own decision | this page |
| Remote access disables the loopback checks | Opt-in, and HTTPS is enforced by refusing a plain-HTTP non-loopback binding | `AccessControl.cs` |
