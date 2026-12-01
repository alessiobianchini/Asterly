# Asterly — Multi-Agent Dynamic Chat Platform Design

**Date:** 2026-11-27
**Status:** Draft (pending builder check & user approval)

---

## 1. Intent & Why

Build **Asterly**, a full-stack multi-agent chat platform inspired by **Grok Bot** and powered by **Microsoft Agent Framework (MAF)**. Instead of static, hardcoded bots or single-bot threads, users can create and configure specialized bots at runtime and bring them together into shared chat rooms where they autonomously decide when to speak, collaborate, and ask for human/supervisor approval on critical decisions.

---

## 2. Goals, Non-Goals, and Anti-Goals

### Goals
- **Runtime Bot Creation & Configuration:** Create, edit, enable/disable, and delete bots dynamically while the app is running, persisted locally so configurations survive restarts.
- **Autonomous Multi-Bot Chat:** Bots participate in shared chat rooms/channels and an orchestrator decides which bot speaks next based on conversation context, bot roles, and `@mentions`.
- **Human-in-the-Loop (HITL) Governance:** Critical decisions or sensitive actions pause the agent workflow and require explicit approval from a human/supervisor directly in the chat UI.
- **Local & Generic LLM Support:** Connect out-of-the-box to a local OpenAI-compatible API (`freellmapi`) via a generic OpenAI `IChatClient`, configurable globally or per-bot.
- **Extensible Configuration Studio:** A dedicated configuration page separate from the chat arena, designed to manage bots, LLM endpoints, and future **plugins / MCP servers**.

### Non-Goals (v1)
- Cloud multi-tenancy, user authentication/RBAC, or hosted SaaS billing.
- Full marketplace/runtime installation of arbitrary third-party plugins/MCP servers in v1 (the configuration page and data model must be structured to host them, but v1 focuses on bot + LLM endpoint config and clean extension points).
- Voice/audio/video streaming.

### Anti-Goals
- **Infinite bot loops:** Bots must never talk to each other endlessly without a turn cap and an immediate user Stop/Pause control.
- **Hardcoded agents:** Adding a new bot personality or model must never require recompiling or restarting the .NET backend.
- **Unattended critical actions:** No bot may execute a critical/flagged decision without pausing for human/supervisor approval.

---

## 3. Technical Stack & Constraints

- **Backend:** **.NET 11** (`11.0.100` installed locally), ASP.NET Core.
- **Agent Framework:** **Microsoft Agent Framework** (`Microsoft.Agents.AI`, `Microsoft.Agents.AI.Workflows`, `Microsoft.Agents.AI.Hosting.AGUI.AspNetCore`, `Microsoft.Agents.AI.OpenAI` or `OpenAI` `IChatClient` adapter).
- **Protocol:** **AG-UI** (Agent-User Interaction Protocol over Server-Sent Events) for real-time streaming of agent messages, orchestrator state, and HITL approval requests.
- **Frontend:** **React** managed with **pnpm**.
- **Persistence:** Local **SQLite** database for rooms, bots, messages, LLM endpoint profiles, and plugin/MCP registry entries.
- **LLM Provider:** Generic OpenAI-compatible `IChatClient` (`BaseUrl`, `ApiKey`, `ModelId`), defaulting to local `freellmapi`.

---

## 4. Architecture & Core Flows

### 4.1 Dynamic Bot & Configuration Model (Runtime)
Each bot is a runtime-configured `AIAgent` instantiated on demand from SQLite configuration:
- `Id`, `Name` (unique handle for `@mention`), `RoleDescription` (used by the orchestrator to decide relevance), `SystemPrompt`, `IsEnabled`
- `AvatarIcon` (icon preset or initials) & `AvatarColor` (customizable hex/palette color)
- `LlmEndpointId` (or inline `BaseUrl`, `ApiKey`, `ModelId` overriding default `freellmapi`)
- `ApprovalPolicy` (e.g., `None`, `CriticalOnly`, `Always` — defines when actions/decisions require HITL confirmation)
- `PluginBindings` / `McpServerIds` (extensible JSON/relational references for future tool/MCP attachment)

### 4.2 Multi-Bot Orchestration (`Microsoft.Agents.AI.Workflows`)
- Each chat room maintains a shared message history and an assigned roster of enabled bots.
- **[Our call] Room Management:** Users can create, rename, and delete rooms from the chat sidebar and toggle which enabled bots participate in each room (`RoomBots` join table).
- When a user sends a message:
  1. If the message contains `@botname`, that bot is prioritized for the next turn.
  2. Otherwise, a Group Chat Orchestrator (`Microsoft.Agents.AI.Workflows`) evaluates the recent conversation + each active bot's `RoleDescription` and selects the next speaker (or concludes the round if no further bot input is needed).
  3. After a bot responds (streamed via AG-UI with bot identity metadata), the orchestrator decides whether another bot should follow up.
- **Safety Controls:**
  - Configurable `MaxConsecutiveTurns` per user prompt (default: 6).
  - User can click **Stop / Pause** in the UI at any time to abort the current orchestration run.

### 4.3 Human-in-the-Loop (HITL) / Supervisor Approval
- **[Our call] v1 HITL Trigger:** V1 ships a built-in `propose_critical_decision` tool (wired via MAF `ApprovalRequiredAIFunction`) that bots invoke when proposing critical decisions, alongside per-bot `ApprovalPolicy` (`None`, `CriticalOnly`, `Always`).
- When a bot or the orchestrator proposes a critical decision, MAF emits an interruption/approval request over AG-UI.
- **[Our call] State Persistence:** The paused workflow state lives in memory for immediate resumption across browser refreshes/reconnects, while chat messages and pending approval cards are persisted in SQLite.
- The React chat renders an inline **Approval Card** showing the requesting bot, the proposed decision/action, and **Approve** / **Reject** (with optional comment) buttons.
- Resuming via AG-UI sends the human/supervisor decision back to the paused workflow, which either continues or aborts/re-routes accordingly.

### 4.4 Generic OpenAI Client (`freellmapi`)
- **[Our call] Connection & Fallback:** The Settings page stores an editable `BaseUrl` (defaulting to a local placeholder such as `http://localhost:8000/v1`, configurable for `freellmapi`), `ApiKey`, and `ModelId` (with optional `/v1/models` discovery). If the configured local model does not support native OpenAI tool calling, the orchestrator falls back to prompt-based structured selection.

### 4.5 UI Structure (Normal Chat + Settings Section)
1. **Chat (Main View):**
   - **Left Sidebar:** Chat rooms/channels list (create/rename/delete) + active bots in the current room.
   - **Center:** Normal, clean multi-bot streaming chat with distinct bot avatars/badges, `@mention` support, live turn/thinking indicator with a **Stop** button, and inline HITL Approval Cards.
2. **Settings (Separate Section/Route, e.g. `/settings`):**
   - **Bots:** Create, edit, enable/disable, and delete bots at runtime.
   - **LLM Endpoints:** Configure `freellmapi` and any other OpenAI-compatible endpoints (`BaseUrl`, `ApiKey`, `ModelId`).
   - **Plugins & MCP:** Dedicated section to register/toggle future MCP servers or plugins and bind them to bots (scaffolded cleanly for future expansion).

---

## 5. Left to the Builder

The following implementation details are left to the builder's discretion:
- Exact NuGet package versions (including `--prerelease` flags if required for `Microsoft.Agents.AI.*` on .NET 11) and exact React AG-UI client library (`@ag-ui/client` vs `@copilotkit/react-core`) depending on best compatibility with multi-bot room streaming.
- SQLite access layer (EF Core vs Dapper) and migration/initialization strategy.
- React project scaffolding (Vite + TypeScript + Tailwind or similar UI library).
- Exact system prompt template used by the Group Chat Orchestrator to pick the next speaker.
- Repository setup (`.gitignore` including `.superpowers/`, `node_modules/`, `bin/`, `obj/`, local `.db` files).
