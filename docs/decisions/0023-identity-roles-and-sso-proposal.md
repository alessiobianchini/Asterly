# 0023 Identity, roles and SSO: proposal
Status: proposed
Date: 2026-12-29
Context: issue 1005, part of #582, depends on #113. Decision 0013 stays in force; this note changes nothing until the owner accepts a follow-up that supersedes it.

## Question and recommendation

Should Asterly go beyond "one trusted local user" (0013), and how far? Recommendation, in short:

1. Do not build named local users on a shared host (option B). It adds a password store and roles but keeps the root problem: tools run as one OS account.
2. Ship option A first (per-device tokens with an owner label, then scoped tokens). It is the step 0013 names, it works on today's desktop app, and it gives real attribution and per-device revocation.
3. Treat option C (server edition with OIDC, roles, per-room access and a separate tool runner) as a separate product line. Start it only after #113 is done and the owner has named the target environment (questions 1, 3 and 7 below).

Nothing here is promised in README.md or `enterprise.md`. All effort figures are my estimates, not measurements.

## What the code assumes today

Each line is a place that takes "one user" for granted. File references were opened for this note.

- **One shared secret, no principal.** `AccessGate` holds one token and a dictionary of sessions (`AccessGate.cs:33`, `IsValid` at `:54`). The request middleware accepts the bearer token or a session cookie and lets the request through (`AccessControl.cs:196-238`). It sets no user, no claims and no role. A search of `src/Asterly.Api` found no `AddAuthentication`, `AddAuthorization`, `ClaimsPrincipal` or `RequireAuthorization`. About 83 `Map*` route registrations exist across `Endpoints/`, `Security/`, `Program.cs`, `AsterlyHost.cs` and `Observability.cs`; none carries a permission.
- **Sessions are in memory.** `_sessions` is a `ConcurrentDictionary` (`AccessGate.cs:33`), capped at 1000 (`:30`), valid 30 days (`:24`). A restart signs everyone out. There is no per-person revoke, only `RotateToken` (`AccessGate.cs:123`), which revokes all.
- **Audit has no identity.** `AuditLog.Create` fills `Actor` from the caller (default `null`), `OsUser` from `Environment.UserName` of the server process, and `ClientIp` (`AuditLog.cs:17-38`). `AuditEntry` has no foreign keys by design (`Entities.cs:226-252`).
- **Approvals have no requester or approver.** `PendingApproval` stores bot, title, status, comment, times (`Entities.cs:178-198`). `POST /api/approvals/{id}/resolve` passes only the client IP (`ChatAguiEndpoints.cs:50-66`), and the audit row is written with `clientIp` only (`GroupChatOrchestrator.cs:1450-1451`). Whoever holds the token can approve any room's request, including a request their own message caused. `GET /api/approvals` lists every room (`RoomsEndpoints.cs:812-813`).
- **Messages are anonymous.** User messages are stored with `SenderName = "User"` (`ChatAguiEndpoints.cs:121`). `ChatRoom` has no owner or member list (`Entities.cs:79-125`).
- **Turbo Mode is a per-room switch for anyone.** `PUT /api/rooms/{id}/turbo-mode` (`RoomsEndpoints.cs:83-143`) checks only machine policy, then audits with the client IP.
- **Tools run as the server's OS account.** The terminal starts `Process.Start` with no user switch (`LocalTerminalPluginProvider.cs:228-242`); so does the CLI agent (`CliAgentPluginProvider.cs:428-444`); an MCP stdio server starts as the Asterly user (`architecture-security.md`, "MCP trust model"). `architecture-security.md` ("Local terminal") says plainly this is not an OS sandbox. Whoever can cause an approved call acts as that account, and that account owns the database, the key ring and the token file.
- **DPAPI is bound to one Windows user.** Data Protection keys are stored in a per-install folder and protected with DPAPI (`AsterlyHost.cs:78-84`; `enterprise.md` calls it "DPAPI, current user"). The scope parameter is not set in that call; I did not verify the default for the installed version. The key ring and the secrets cannot be moved to another account or a Linux host without a different key protector.
- **SQLite, one file, one writer.** WAL and `busy_timeout=5000` are set at startup (`AsterlyHost.cs:489`, `:820-822`). SQLite allows many readers and one writer at a time (SQLite property, not measured here). Fine for one person; a team writing chat, audit and approvals through one file needs a measurement before it is assumed fine.
- **Schema upgrades are hand-written.** `EnsureCreatedAsync` plus about 20 `EnsureColumnExistsAsync` calls and manual `CREATE TABLE IF NOT EXISTS` (`AsterlyHost.cs:334-495`). #113 (open) replaces this. Users, roles, memberships and tokens need foreign keys and unique indexes, which `ADD COLUMN` guards cannot add to existing tables.
- **The process is a per-user tray app, not a service.** The tray host starts the API on `http://127.0.0.1:5288` and uses `Local\` mutexes, so one instance per Windows session (`Asterly.Desktop/Program.cs:8-17`). The data folder lives under the user's `%LocalAppData%` (`enterprise.md`). No service, no machine-wide data.
- **Events are process-wide.** `RunNotificationFeed.Published` is one in-process event for every room; the tray subscribes (`RunNotificationFeed.cs:7-9`). `InMemoryRunRegistry` keeps active runs, queued messages and approval waiters in memory, one active run per room (`InMemoryRunRegistry.cs:32-39`). Restart drops them.
- **Other inputs have channel identity only.** The Telegram bridge audits with `actor: "Telegram"` and a chat id (`ChatBridgeAudit.cs:40`), and filters by `AllowedChatIds` (`ChatBridge.cs:9`).
- **The web app only knows "signed in or not".** `AuthGate.tsx` shows a token form on an "auth required" event and posts to `/auth/login`. There is no user object, no role-aware UI.
- **Settings that policy cannot protect.** Only four HKLM values exist (0020). Other settings sit in a file the Asterly account can write (`enterprise.md`, "Machine policy limits"). A role model that stores roles in that account's reach is not a boundary.

## Options

| | A. Device tokens + owner label | B. Named local users, roles, one shared host | C. Server edition: OIDC, roles, room access, isolated tool runner |
|---|---|---|---|
| What the customer gets | One person, several devices. Each device has its own revocable token with a label. Audit shows the label. Later: scoped tokens (read-only audit for a SIEM or auditor). | Several named people on one machine, with passwords or Windows accounts, roles and per-person audit. | Company sign-in, roles, per-room membership, per-person audit, second-person approval, tools that cannot reach the web host's secrets. |
| Does not solve | Roles for people, SSO, shared rooms, any isolation. A label names a device the owner chose, not a verified person. | Tool escalation: every user who reaches a bot with a terminal acts as the host account. DPAPI and one data folder stay per user. A tray app per session conflicts with a shared host. | Offline desktop use; running it needs a server and an operator. Prompt injection stays mitigated, not solved. |
| Security consequence | Small. New secret type stored hashed in the DB. Token still means full access. | New password store, reset and lockout surface. Admin equals OS account. Loopback is reachable by other OS accounts, today answered only by the token (`threat-model.md`). | Largest surface (IdP, sessions, memberships, runner channel) but each piece is standard. The web host stops being the account that runs tools. |
| Schema impact | One table (`AccessTokens`) and two nullable columns (audit actor id, approval resolver). Possible with the current manual pattern. | Users, credentials, roles, memberships, plus audit and approval columns. Needs FKs and indexes. | B's tables plus IdP link, sessions, room membership, per-room grants, runner jobs. Needs real migrations. |
| Depends on #113 | No (helpful, not required). | Yes. | Yes, and it should land first. |
| Operational cost | Near zero. Same install. | Medium. Password reset, user lifecycle on a desktop app nobody administers centrally. | High. Service install, TLS, IdP registration, backup of DB and keys, runner account, updates. |
| Effort (my estimate, one developer who knows the code) | 1-2 weeks for tokens, UI and audit; 2-4 weeks more for scoped tokens, because every one of the ~83 routes needs a permission label. | 6-10 weeks, but the result is not safe to sell without the runner split of C. | 14-26 weeks across phases 3 and 4 below. The spread is the runner: no sandbox exists today, and how a service starts a process as a low-privilege account was not verified. |

The status quo (0013) is a fourth option: one install per person, managed by IT. It stays valid for pilots.

## Recommended target (option C, reached through A)

**Roles.** Four fixed roles, plus a per-room grant.

| Action | admin | builder | member | auditor |
|---|---|---|---|---|
| Chat in a room | room only | room only | room only | no |
| Approve tier 1-2 calls | room only | room only | room only | no |
| Approve tier 3 calls | second person only | second person only | no | no |
| Use Turbo Mode | yes, if policy allows | no | no | no |
| Manage bots, rooms | yes | yes | no | no |
| Manage plugins that start host processes (terminal, CLI, MCP stdio) | yes | no | no | no |
| Manage LLM endpoints and keys | yes | no | no | no |
| Manage users and roles | yes | no | no | no |
| Read and export audit | yes | own rooms | no | yes |
| Break-glass | yes | no | no | no |

"Room only" means the user is a member of that room. Builders choose from plugin instances an admin created; they cannot add a new executable.

**Attribution.** Add `ActorUserId` (no FK, like the rest of `AuditEntry`) and a display-name snapshot to `AuditEntry`; `RequestedByUserId` and `ResolvedByUserId` to `PendingApproval`; `SenderUserId` to `ChatMessage`. `OsUser` stays but is documented as the runner or host account. Old rows keep `Actor = null` and read as "before identity". The existing audit forwarding (`AuditForwarding.cs`, Event Log sink) carries the new fields.

**Sessions and tokens.** Server-side sessions in the database, not memory, so a restart keeps users signed in and an admin can revoke one user. Idle and absolute lifetimes shorter than today's 30 days (values are an owner choice, assumption: hours, not days). Keep the HTTP-only, same-site strict cookie and the origin check (`AccessControl.cs:196-238`). Personal API tokens: hashed, expiring, scoped to a role at most the owner's, one row per token.

**OIDC.** Authorization code flow with PKCE through the standard ASP.NET Core `OpenIdConnect` handler plus the cookie handler. The OIDC handler is, as far as I know, a separate NuGet package, not part of the shared framework, and PKCE is on by default in recent versions: both not verified for .NET 11, and adding the package needs the owner's approval (AGENTS.md). Link users by issuer plus `sub`, never by email. Map IdP groups to roles by an admin-edited table; no automatic admin from a claim. Auto-create users is off by default. No SCIM, no front or back-channel logout in the first release.

**Break-glass.** A local-only admin token file in the restricted keys folder (the mechanism `AccessGate` already has). It works only from loopback on the server, writes an `auth.break_glass` audit entry on every use, rotates after use, and is switched off by a policy value when the customer wants OIDC only. If the IdP is down, this is the only way in; say so in the admin guide.

**Separation of duties.** The approval record stores who asked (the user whose message started the run) and who resolved. For tier 3, the resolver must differ from the requester; an admin override requires break-glass and is audited. Tier 1-2 may be self-approved. The approval prompt shows the requester and the exact arguments, because a prompt-injected message from user A can make a request that user B is asked to approve.

**Privilege escalation through tools.** In the target this is prevented by construction, not by a role check:

- The web host never starts tool processes. A separate runner process, under a dedicated low-privilege account (or container where the platform allows), executes approved calls. Mechanism per platform: not verified.
- The runner has no access to the database, the key ring or token files, and sees only the room's allowed folders (`RoomAllowedFolders.cs` already models them) and the network the plugin needs.
- The host passes the runner a request carrying the room, the approval id and a signature. The runner refuses a call with no matching resolved approval of an allowed tier.
- Only admins create plugin instances that start executables, and the HKLM command allow-list (0020) still applies.
- An admin can still define a plugin that runs any command, so admin means "admin of the runner", not "admin of the machine".

In options A and B this is **not prevented**. In A the owner is the OS account, as 0013 says. In B any user who can talk to a bot with a terminal or MCP stdio plugin acts as the host account, and roles only reduce who gets such a bot.

## Threat model changes

- The sentence "the OS account is trusted" in `threat-model.md` stays true for the runner and the host's operator, but the web host and every signed-in user become untrusted for execution.
- New boundary: browser or API client to IdP, and host to runner. New threats: stolen session, IdP misconfiguration (wrong issuer or audience), role-mapping mistakes, injected request approved by a second user, cross-room leakage through shared bots, room memory and the FTS index (`RoomMemoryIndex.cs`), shared LLM keys and token budgets with no per-user cost view.
- Every endpoint, SSE stream and tray or notification event needs a membership check. `/api/approvals` and `RunNotificationFeed` currently show everything.
- The data-at-rest warning stays: the database is still not encrypted, and now holds several people's content.

## Migration of existing installs

- **A:** the existing token becomes the first row, labelled "owner (legacy)"; the old file keeps working during one release. Audit history is untouched.
- **C:** a new install, not an upgrade. A desktop install is not converted in place. Moving data uses the existing settings transfer (`SettingsTransferEndpoints.cs`); what it covers was not read for this note, so not verified. Secrets must be re-entered because the key ring is bound to the old DPAPI user.
- Decision 0013 is superseded only by a new note, per the decisions README. `enterprise.md` and `architecture-security.md` change in the same PR that ships each phase, never earlier.

## Phases

Each ships value alone. Estimates are mine, for one developer.

1. **Per-device tokens and attribution (A).** 1-2 weeks. Revoke one device, audit shows the label, approvals record the resolver.
2. **Permission seam and scoped tokens.** 2-4 weeks. Every route declares a permission; tokens carry a role. Gives a read-only audit token for a SIEM. Does not need #113 if tables are added by the old pattern, but #113 first is cheaper.
3. **#113, then the tool runner.** #113 as filed; runner 6-12 weeks (the unknown is the low-privilege launch). Value alone: a safer single-user install, because tools stop running as the account that owns the secrets.
4. **Server edition.** 8-14 weeks: service host, OIDC, users, room membership, second-person approval, break-glass, admin UI.
5. **Later, not scoped:** SCIM, SAML, logout channels, PostgreSQL, high availability.

## Tests that would prove isolation

- A route-table test that fails when any route lacks an explicit permission or `AllowAnonymous` marker.
- For each role, a table-driven test of the matrix above against the real endpoints (allowed 2xx, denied 403, never 404 that leaks existence).
- Two users, two rooms: user A cannot read messages, approvals, audit rows, memory search hits or SSE events of room B.
- Requester equals resolver on a tier 3 call returns 403 and writes an audit row.
- Runner tests: a command run through the runner cannot read the database file, the key ring or the token file; a call without a matching resolved approval is refused; a forged signature is refused.
- Session tests: revoking one user ends only that user's sessions; sessions survive a host restart; break-glass writes its audit entry and rotates.
- OIDC tests with a stub IdP: wrong issuer, wrong audience, replayed code, missing `sub`, and an email that changes.

## Decisions for the owner

1. **Scope.** (a) stay on 0013 only; (b) A, then C when a target exists; (c) A and B. Recommend (b): B costs most of C's work and keeps the escalation problem.
2. **Where the server edition lives and on what terms.** Same repository and license, or separate. This is a business-model question outside this note. Recommend same repository with a separate host project, so the engine is shared; the terms are yours.
3. **Server platform.** Windows service only, or also Linux and containers. Recommend Windows service first: the installer, tests (`dotnet test` is Windows only per AGENTS.md) and DPAPI are Windows today. A Linux target needs another key protector.
4. **Roles.** Fixed four, or custom roles. Recommend fixed four; custom roles multiply the test matrix.
5. **Turbo Mode on a server.** Allowed per room, admin only, or removed. Recommend admin only and off unless `TurboMode:Allowed` policy permits, because Turbo removes the approval gate (0008).
6. **Separation of duties default.** None, second person for tier 3, or second person for tier 2 and 3. Recommend tier 3, with break-glass as the only override.
7. **Order and dependencies.** Do #113 first, and approve the OIDC package as the only new dependency (no database provider change until a measurement shows SQLite is not enough). Recommend yes to both; phase 1 can start now.
