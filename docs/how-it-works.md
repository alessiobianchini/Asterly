# How Asterly works

One page, end to end: what happens between sending a message and reading a reply. Definitions are in
[Concepts](concepts.md); install steps are in [Quick start](quick-start.md); enforcement details are in
[Architecture and security](architecture-security.md). This page links instead of repeating them.

## A chat turn

```mermaid
sequenceDiagram
  participant U as User (browser)
  participant O as Orchestrator
  participant S as Speaker selector
  participant B as Bot agent
  participant L as LLM endpoint
  participant T as Tool
  U->>O: POST /api/rooms/{id}/chat (message)
  O->>O: save message to SQLite, emit RunStarted
  O->>S: who speaks next?
  S-->>O: bot name (from @mention or LLM choice) or DONE
  O->>B: build agent: endpoint, plugins, room rules, folders
  B->>L: prompt + tool list
  L-->>B: reply or tool call
  B->>T: tool call (tier-gated)
  T-->>B: result (after approval in normal mode)
  B-->>U: streamed reply, stored in SQLite
```

## Step by step, with sources

1. **The browser opens one SSE stream per turn.** `POST /api/rooms/{roomId:guid}/chat` is the entry point
   (`src/Asterly.Api/Endpoints/ChatAguiEndpoints.cs`); stopping a run is `POST /api/rooms/{roomId:guid}/stop` in the same file.
2. **One run per room.** The orchestrator registers the run before loading anything, so a message you send normally
   while a run is active never cancels it: the message is stored, queued into that run and answered with
   `202 Accepted` (`{ queued, messageId }`), then joined at a turn boundary
   ([decision 0009](decisions/0009-messages-queue-during-a-run.md), `src/Asterly.Api/Endpoints/ChatAguiEndpoints.cs`).
   A request that explicitly sets `replaceActiveRun` instead cancels the active run and starts its own. A `409 Conflict`
   (plain JSON, sent before any SSE header) is the rare leftover: the run ended between the busy check and the
   registration, and a different one started in that gap — possibly in another tab. Stop the run, or send with replace,
   to recover (`src/Asterly.Api/Orchestration/InMemoryRunRegistry.cs`).
3. **Your message is persisted before any model call** — chat history lives in SQLite from the first event, not at the end.
4. **Speaker selection is @mention-first.** An `@Name` in the message routes to that bot (earliest mention wins);
   with no mention, a small LLM prompt is asked for the next speaker or `DONE`
   (`src/Asterly.Api/Orchestration/SpeakerSelector.cs`). A short closure like “Done.” ends the round.
5. **Context is assembled per turn:** uncompacted history (older slices are folded into a summary first), the room's
   rules and project context, the room's allowed folders, and — when the message references `@wiki` — matching pages
   from the in-app Wiki (`GroupChatOrchestrator.cs`, `src/Asterly.Api/Wiki/`).
6. **Tool calls carry a risk tier** (`Tier0`–`Tier3`, `src/Asterly.Api/Orchestration/ApprovalClassificationRegistry.cs`,
   matrix in [`APPROVAL_CLASSIFICATION.md`](../APPROVAL_CLASSIFICATION.md)). In normal mode a gated call pauses the run
   and the browser resolves it through `POST /api/approvals/{approvalId}/resolve`; an unanswered request expires after
   `Approvals:TimeoutMinutes`. Policies and the read-then-exfiltrate taint rule are in
   [Architecture and security](architecture-security.md#human-approval).
7. **Limits stop runaway rounds** — max consecutive turns and a token budget per run; hitting either writes a
   `run.limit_reached` audit entry and ends the run with a visible reason (`GroupChatOrchestrator.cs`).
8. **Replies stream and persist.** Each bot turn emits start/text-end (and tool-call) events over the same SSE stream
   and the final message is stored with the audit trail described in
   [Architecture and security](architecture-security.md).

## Turbo Mode in one paragraph

Turbo Mode is a room flag, but what actually runs is the flag **clamped by** the `TurboMode:Allowed` policy: the
user-writable `appsettings.user.json` cannot lift it, only `appsettings.json` in the install folder or the environment
can, and a value that cannot be read as a boolean forbids Turbo Mode rather than allowing it
(`src/Asterly.Api/Orchestration/TurboModePolicy.cs`, `src/Asterly.Api/AsterlyHost.cs`). "Cannot lift it" is scoped to a
browser session or a leaked access token, not to the Windows account Asterly runs as: the shipped installer is
per-user by default, so that account owns all three channels. The optional `/ALLUSERS` install protects
`appsettings.json` under Program Files, but not user-scope environment variables or `appsettings.user.json`. See
[what configuration can enforce](configuration.md#what-configuration-can-enforce). In Turbo Mode
no tool call is approval-gated; the surviving gates are listed in the
[Turbo Mode in architecture and security](architecture-security.md#turbo-mode-and-audit-log) and [decision 0008](decisions/0008-turbo-mode-full-permissions.md).

## This documentation versus the in-app Wiki

The pages you are reading are files in the repository — the product wiki. The **in-app Wiki** is a different feature:
Markdown pages with YAML front matter that bots and users edit at runtime, stored under the data folder and served by
`GET /api/wiki` (`src/Asterly.Api/Endpoints/WikiEndpoints.cs`, [Concepts](concepts.md#workspace-wiki)).

## Where your data lives

For the installed desktop app everything is under `%LocalAppData%\MAFBot`: `mafbot.db` (rooms, bots, messages,
approvals, audit), a keys folder beside it (Data Protection ring and the access token), `logs\`, and the in-app Wiki
folder (`src/Asterly.Desktop/TrayApplicationContext.cs`, `src/Asterly.Api/AsterlyHost.cs`). Exact paths and backup
notes: [Administrator guide](admin-guide.md#where-data-lives).

Source of truth: `src/Asterly.Api/Orchestration/GroupChatOrchestrator.cs` and
`src/Asterly.Api/Endpoints/ChatAguiEndpoints.cs`.
